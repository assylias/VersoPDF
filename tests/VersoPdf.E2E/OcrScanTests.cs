using System.Text.Json;
using Microsoft.Playwright;
using VersoPdf.Facts;
using VersoPdf.Testing;
using Xunit;

namespace VersoPdf.E2E;

// F27: "Recognise text (OCR)" in pdf.js's "»" menu, with the text recognition of Windows itself (skipped where it has no English).
// Test-mode contract: prompt kinds ocrNothing, ocrNoWords, ocrStop (Yes stops), ocrRefused with its code; banner "ocr" while it runs.
public class OcrScanTests
{
    static readonly string[] s_first = ["The annual report of the fund", "was sent to the clients in March"];
    static readonly string[] s_second = ["Minutes of the board meeting", "held in Geneva on the first of June"];

    static async Task AskAsync(AppHost app)
    {
        Assert.SkipUnless(HasEnglish(), "Windows has no English text recognition on this PC");
        await Ribbon.PressAsync(app, "ocr");
    }

    static bool HasEnglish()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "OCR");
        return Directory.Exists(installed) && Directory.EnumerateDirectories(installed, "en-*").Any();
    }

    static async Task<(AppHost App, IPage Page)> OpenAsync(params string[] paths)
    {
        var app = await AppHost.LaunchAsync(paths);
        await app.WaitForTabAsync("Ready", paths.Length);
        return (app, await TabAsync(app, 0));
    }

    static async Task<IPage> TabAsync(AppHost app, int index)
    {
        await app.CommandAsync("activateTab", new { index });
        var page = await app.GetPageByOriginAsync(S9.Tab(await app.GetStateAsync(), index).GetProperty("origin").GetString()!);
        await AppHost.WaitFirstCanvasAsync(page);
        return page;
    }

    static async Task<string> TextAsync(IPage page, int number) =>
        await page.EvaluateAsync<string>("async n => (await (await PDFViewerApplication.pdfDocument.getPage(n)).getTextContent()).items.map(i => i.str + (i.hasEOL ? '\\n' : '')).join('')", number);

    static Task<JsonElement> WaitRecognisedAsync(AppHost app, int tab = 0) =>
        app.WaitForStateAsync(x => S9.Tab(x, tab).GetProperty("workingCopy").GetBoolean() && S9.TabState(x, tab) == "Ready" && S9.Banner(x, tab) == "pagesUnsaved", "text recognised", 90_000);

    static (string Scan, string Digital) Make(TempFiles files, string name, params ScanPage[] pages)
    {
        var (scan, digital) = Scans.Make(files.Dir, pages);
        var paths = (Path.Combine(files.Dir, name), Path.Combine(files.Dir, "digital-" + name));
        File.WriteAllBytes(paths.Item1, scan);
        File.WriteAllBytes(paths.Item2, digital);
        return paths;
    }

    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-01: only the scans are read; the words are found and selected where they are printed; nothing is written before the save
    public async Task E_F27_01_a_scan_can_be_searched_copied_and_saved()
    {
        using var files = new TempFiles();
        var (path, digital) = Make(files, "scan.pdf", new ScanPage("An ordinary page") { Text = true }, new ScanPage(s_first) { Tilt = 2 }, new ScanPage(s_second) { Rotate = 90, Left = 40 });
        var sha = Qpdf.Sha(path);
        var (app, page) = await OpenAsync(path);
        await using var _a = app;
        Assert.Equal("", (await TextAsync(page, 2)).Trim());
        await page.EvaluateAsync("PDFViewerApplication.page = 2");
        await AskAsync(app);
        var s = await WaitRecognisedAsync(app);
        Assert.StartsWith("Text recognised on 2 pages", S9.Tab(s).GetProperty("bannerText").GetString(), StringComparison.Ordinal);
        Assert.True(S9.Tab(s).GetProperty("dirty").GetBoolean());
        Assert.Equal(sha, Qpdf.Sha(path));
        Assert.Equal("An ordinary page", (await TextAsync(page, 1)).Trim());
        Assert.Equal(string.Join("\n", s_first), (await TextAsync(page, 2)).Trim());
        Assert.Equal(string.Join("\n", s_second), (await TextAsync(page, 3)).Trim());
        Assert.Equal(2, await page.EvaluateAsync<int>("PDFViewerApplication.page"));

        // Each word of the page shown can be selected where it is printed.
        await page.Locator(".page[data-page-number='2'] .textLayer span[role=presentation]").First.WaitForAsync();
        var placed = await page.EvaluateAsync<JsonElement>("""
            () => {
              const p = document.querySelector(".page[data-page-number='2']"), box = p.querySelector("canvas").getBoundingClientRect(), view = PDFViewerApplication.pdfViewer.getPageView(1);
              const k = view.viewport.width / box.width / view.viewport.scale;
              return [...p.querySelectorAll(".textLayer span[role=presentation]")].flatMap(e => [...e.textContent.matchAll(/\S+/g)].map(word => {
                const range = document.createRange();
                range.setStart(e.firstChild, word.index);
                range.setEnd(e.firstChild, word.index + word[0].length);
                const r = range.getBoundingClientRect();
                return { text: word[0], x: (r.left + r.width / 2 - box.left) * k, y: (r.top + r.height / 2 - box.top) * k };
              }));
            }
            """);
        var printed = Scans.Words(digital, 2);
        Assert.Equal(printed.Count, placed.GetArrayLength());
        foreach (var (word, shown) in printed.Zip(placed.EnumerateArray()))
        {
            Assert.Equal(word.Text, shown.GetProperty("text").GetString());
            Assert.Equal((word.X + word.EndX) / 2, shown.GetProperty("x").GetDouble(), 4.0);
            Assert.InRange(shown.GetProperty("y").GetDouble(), (word.Y + word.EndY) / 2 - 9, (word.Y + word.EndY) / 2 + 2); // the baseline is below the middle
        }

        await page.Keyboard.PressAsync("Control+f");
        await page.Locator("#findInput").FillAsync("board meeting");
        await page.WaitForFunctionAsync("() => document.getElementById('findResultsCount').textContent.includes('1')");
        await page.WaitForFunctionAsync("() => PDFViewerApplication.page === 3");

        await app.CommandAsync("save");
        await Edit.WaitSavedAsync(app);
        await app.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean(), "saved");
        Assert.NotEqual(sha, Qpdf.Sha(path));
        Assert.Equal(["Minutes", "of", "the", "board", "meeting"], Scans.Words(path, 3).Take(5).Select(w => w.Text));
        Assert.Equal(0, PdfFacts.Of(path).CheckExitCode);

        await AskAsync(app); // every page has text now: never a second layer
        await app.WaitForStateAsync(x => S9.Prompts(x, "ocrNothing") == 1, "nothing left to read");
        Assert.False(S9.Tab(await app.GetStateAsync()).GetProperty("dirty").GetBoolean());
    }

    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-02: undone as a whole; a page without words is said
    public async Task E_F27_02_the_recognised_text_can_be_removed()
    {
        using var files = new TempFiles();
        var (path, _) = Make(files, "scan.pdf", new ScanPage(s_first));
        var (blank, _) = Make(files, "blank.pdf", new ScanPage());
        var sha = Qpdf.Sha(path);
        var (app, page) = await OpenAsync(path, blank);
        await using var _a = app;
        await AskAsync(app);
        var s = await WaitRecognisedAsync(app);
        Assert.StartsWith("Text recognised on 1 page:", S9.Tab(s).GetProperty("bannerText").GetString(), StringComparison.Ordinal);
        await app.CommandAsync("bannerAction", new { index = 0, action = "removeOcr" });
        await app.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.TabState(x) == "Ready" && S9.Banner(x) == "none", "undone");
        Assert.Equal("", (await TextAsync(page, 1)).Trim());
        Assert.False(S9.Tab(await app.GetStateAsync()).GetProperty("dirty").GetBoolean());
        Assert.Equal(sha, Qpdf.Sha(path));

        await TabAsync(app, 1); // the ribbon acts on the tab shown
        await AskAsync(app);
        s = await app.WaitForStateAsync(x => S9.Prompts(x, "ocrNoWords") == 1, "no words");
        Assert.False(S9.Tab(s, 1).GetProperty("workingCopy").GetBoolean());
        await app.WaitForStateAsync(x => S9.Banner(x, 1) == "none", "banner gone");
    }

    static ScanPage[] Long(int pages) => [.. Enumerable.Range(1, pages).Select(i => new ScanPage([.. s_first, .. s_second, "Page number " + i]))];

    [Trait("Req", "F27")]
    [Fact(Timeout = 300_000)] // E-F27-03: progress, Cancel gives the document back as it was, with its tools; another run works
    public async Task E_F27_03_a_long_run_can_be_cancelled()
    {
        using var files = new TempFiles();
        var (path, _) = Make(files, "long.pdf", Long(12));
        var (app, page) = await OpenAsync(path);
        await using var _a = app;
        await AskAsync(app);
        var s = await app.WaitForStateAsync(x => S9.Banner(x) == "ocr" && S9.Tab(x).GetProperty("bannerText").GetString() == "Recognising text: page 3 of 12", "progress", 60_000);
        Assert.Equal(["ocrCancel"], S9.Tab(s).GetProperty("bannerButtons").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal("true", await page.EvaluateAsync<string>("document.documentElement.dataset.versoBusy"));
        await app.CommandAsync("bannerAction", new { index = 0, action = "ocrCancel" });
        await app.WaitForStateAsync(x => S9.Banner(x) == "none", "cancelled", 5_000);
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.versoBusy !== 'true'");
        s = await app.GetStateAsync();
        Assert.False(S9.Tab(s).GetProperty("workingCopy").GetBoolean());
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());
        Assert.Equal(0, S9.Prompts(s, "ocrRefused"));
        Assert.Equal("", (await TextAsync(page, 1)).Trim());

        await AskAsync(app);
        await WaitRecognisedAsync(app);
        Assert.EndsWith("Page number 12", (await TextAsync(page, 12)).Trim(), StringComparison.Ordinal);
    }

    [Trait("Req", "F5")]
    [Trait("Req", "F27")]
    [Fact(Timeout = 300_000)] // E-F27-04: closing asks rather than waits: No goes on to the end, in a hidden tab too; Yes closes at once
    public async Task E_F27_04_closing_while_it_runs_asks()
    {
        using var files = new TempFiles();
        var (path, _) = Make(files, "long.pdf", Long(12));
        var sha = Qpdf.Sha(path);
        var (app, page) = await OpenAsync(path, files.Pdf("other.pdf"));
        await using var _a = app;
        await AskAsync(app);
        await app.WaitForStateAsync(x => S9.Banner(x) == "ocr", "running", 60_000);
        await page.EvaluateAsync("window.requestAnimationFrame = () => 0"); // what a hidden tab gets
        await app.AnswerNextPromptAsync("No");
        await app.CommandAsync("closeTab", new { index = 0 });
        var s = await app.WaitForStateAsync(x => S9.Prompts(x, "ocrStop") == 1, "asked");
        Assert.Contains("long", S9.LastPrompt(s, "ocrStop").GetProperty("text").GetString(), StringComparison.Ordinal);
        await app.CommandAsync("activateTab", new { index = 1 });
        s = await WaitRecognisedAsync(app);
        Assert.Equal(2, S9.TabCount(s));
        page = await TabAsync(app, 0);
        await app.CommandAsync("bannerAction", new { index = 0, action = "removeOcr" });
        await app.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.TabState(x) == "Ready", "undone");

        await AskAsync(app);
        await app.WaitForStateAsync(x => S9.Banner(x) == "ocr", "running again", 60_000);
        await app.AnswerNextPromptAsync("Yes");
        await app.CommandAsync("closeTab", new { index = 0 });
        s = await app.WaitForStateAsync(x => S9.TabCount(x) == 1, "closed at once", 5_000);
        Assert.Equal(2, S9.Prompts(s, "ocrStop"));
        Assert.Equal(0, S9.Prompts(s, "confirmClose"));
        Assert.Equal(sha, Qpdf.Sha(path));
    }

    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-13: unsaved changes: Save and continue saves them, then the recognition runs (every page has text here)
    public async Task E_F27_13_save_and_continue_saves_then_recognises()
    {
        Assert.SkipUnless(HasEnglish(), "Windows has no English text recognition on this PC");
        using var files = new TempFiles();
        var form = files.Pdf("form.pdf", "pages-plain.pdf");
        var (app, page) = await OpenAsync(form);
        await using var _a = app;
        await new Panel(page).FocusFieldAndTypeAsync("Bob");
        await Edit.WaitDirtyAsync(app, true);
        await app.AnswerNextPromptAsync("Continue");
        await AskAsync(app);
        await app.WaitForStateAsync(x => S9.Prompts(x, "saveFirstOcr") == 1, "asked");
        var s = await app.WaitForStateAsync(x => S9.Prompts(x, "ocrNothing") == 1, "recognised after the save", 90_000);
        Assert.Equal(0, S9.Prompts(s, "ocrRefused"));
        Assert.Contains(PdfFacts.Of(form).Fields, f => f is { Name: "name", Value: "Bob" });
    }

    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-05: unsaved changes first ask to be saved (Cancel), a signature asks, a password is refused: nothing changes
    public async Task E_F27_05_refusals_change_nothing()
    {
        Assert.SkipUnless(HasEnglish(), "Windows has no English text recognition on this PC");
        using var files = new TempFiles();
        var form = files.Pdf("form.pdf", "pages-plain.pdf");
        var signed = files.Pdf("signed.pdf", "signed-fake.pdf");
        var locked = Path.Combine(files.Dir, "locked.pdf");
        PagesEnv.MakeVariant("--encrypt", "pw", "pw", "256", "--", Paths.Fixture("three-pages.pdf"), locked);
        var before = new[] { form, signed, locked }.Select(Qpdf.Sha).ToArray();
        var (app, page) = await OpenAsync(form, signed);
        await using var _a = app;
        await new Panel(page).FocusFieldAndTypeAsync("Bob");
        await Edit.WaitDirtyAsync(app, true);
        await AskAsync(app);
        var s = await app.WaitForStateAsync(x => S9.Prompts(x, "saveFirstOcr") == 1, "unsaved value"); // no answer: Cancel
        Assert.Equal(0, S9.Prompts(s, "ocrRefused"));
        Assert.Equal("Bob", await new Panel(page).FieldValueAsync());

        await app.AnswerNextPromptAsync("No");
        await TabAsync(app, 1); // the ribbon acts on the tab shown
        await AskAsync(app);
        await app.WaitForStateAsync(x => S9.Prompts(x, "signedPages") == 1, "signature");
        await page.WaitForTimeoutAsync(500);
        Assert.False(S9.Tab(await app.GetStateAsync(), 1).GetProperty("signedPagesAcknowledged").GetBoolean());

        await app.AnswerNextPromptAsync(locked);
        await app.CommandAsync("open");
        await app.WaitForStateAsync(x => S9.TabCount(x) == 3, "third tab");
        page = await app.GetPageByOriginAsync(S9.Tab(await app.GetStateAsync(), 2).GetProperty("origin").GetString()!);
        await page.Locator("#passwordDialog #password").WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 30_000 });
        await page.Locator("#passwordDialog #password").FillAsync("pw");
        await page.Keyboard.PressAsync("Enter");
        await app.WaitForTabAsync("Ready", 3);
        await S9.WaitToolsAsync(app, "none", "password", 2);
        await AskAsync(app);
        s = await app.WaitForStateAsync(x => S9.Prompts(x, "ocrRefused") == 1, "password");
        Assert.Equal("password", S9.LastPrompt(s, "ocrRefused").GetProperty("code").GetString());
        Assert.Equal(before, new[] { form, signed, locked }.Select(Qpdf.Sha).ToArray());
    }

    [Trait("Req", "F21")]
    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-06: over an insertion not saved, the inserted scan included: both are kept, and undone together, which the button says
    public async Task E_F27_06_text_is_recognised_over_unsaved_pages()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        var sha = Qpdf.Sha(env.DocPath);
        var (scan, _) = Make(env.Files, "scan.pdf", new ScanPage(s_first));
        await env.App.AnswerNextPromptAsync(scan);
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 2");
        await env.Page.Locator("#viewsManagerAddFileButton").ClickAsync(new() { Force = true });
        await env.App.WaitForStateAsync(x => S9.NumPages(x) == 6 && S9.TabState(x) == "Ready" && S9.Banner(x) == "pagesUnsaved", "inserted");
        await AppHost.WaitFirstCanvasAsync(env.Page);
        Assert.Equal("", (await TextAsync(env.Page, 3)).Trim());
        await AskAsync(env.App);
        var s = await env.App.WaitForStateAsync(x => S9.Banner(x) == "pagesUnsaved" && S9.TabState(x) == "Ready" && S9.Tab(x).GetProperty("bannerText").GetString()!.StartsWith("Text recognised on 1 page:", StringComparison.Ordinal), "recognised", 60_000);
        Assert.Equal(["save", "undoPages"], S9.Tab(s).GetProperty("bannerButtons").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal(6, S9.NumPages(s));
        Assert.Equal(string.Join("\n", s_first), (await TextAsync(env.Page, 3)).Trim());
        await env.App.CommandAsync("bannerAction", new { index = 0, action = "undoPages" });
        await env.App.WaitForStateAsync(x => S9.NumPages(x) == 5 && S9.TabState(x) == "Ready" && S9.Banner(x) == "none", "undone together");
        Assert.Equal(sha, Qpdf.Sha(env.DocPath));
    }

    [Trait("Req", "F5")]
    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-07: what is written starts from the saved version, so no field can be filled while it runs; after Cancel it can
    public async Task E_F27_07_no_value_can_be_typed_and_lost_while_it_runs()
    {
        Assert.SkipUnless(HasEnglish(), "Windows has no English text recognition on this PC");
        using var files = new TempFiles();
        var (scans, _) = Make(files, "scans.pdf", Long(20));
        var path = Path.Combine(files.Dir, "form and scans.pdf");
        PagesEnv.MakeVariant(Paths.Fixture("pages-plain.pdf"), "--pages", ".", scans, "--", path);
        var (app, page) = await OpenAsync(path);
        await using var _a = app;
        await page.EvaluateAsync("PDFViewerApplication.page = 2");
        await page.Locator(".page[data-page-number='2'] .annotationLayer input").First.WaitForAsync();
        await AskAsync(app);
        await app.WaitForStateAsync(x => S9.Banner(x) == "ocr" && S9.Tab(x).GetProperty("bannerText").GetString()!.StartsWith("Recognising text: page 7 ", StringComparison.Ordinal), "running", 60_000);
        await new Panel(page).FocusFieldAndTypeAsync("Bob");
        Assert.Equal("ocr", S9.Banner(await app.GetStateAsync())); // still running
        Assert.Equal("Alice", await new Panel(page).FieldValueAsync());
        await app.CommandAsync("bannerAction", new { index = 0, action = "ocrCancel" });
        await app.WaitForStateAsync(x => S9.Banner(x) == "none", "cancelled", 5_000);
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.versoBusy !== 'true'");
        await new Panel(page).FocusFieldAndTypeAsync("Bob");
        await Edit.WaitDirtyAsync(app, true);
        Assert.Equal("Bob", await new Panel(page).FieldValueAsync());
    }

    [Trait("Req", "F21")]
    [Trait("Req", "F27")]
    [Fact(Timeout = 240_000)] // E-F27-08: once saved, the recognised text is no longer what is unsaved: the next change of pages has its own notice and its own way back
    public async Task E_F27_08_after_the_save_the_notice_is_about_the_next_change()
    {
        await using var env = await PagesEnv.OpenAsync(transformDoc: path => File.WriteAllBytes(path, Scans.Make(Path.GetDirectoryName(path)!, new ScanPage(s_first), new ScanPage(s_second)).Scan));
        await S9.WaitToolsAsync(env.App, "full", "none");
        await AskAsync(env.App);
        await WaitRecognisedAsync(env.App);
        await env.App.CommandAsync("save");
        await Edit.WaitSavedAsync(env.App);
        await env.App.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.Banner(x) == "none", "saved");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DeletePageAsync(1);
        var s = await env.App.WaitForStateAsync(x => S9.Banner(x) == "pagesUnsaved", "page deleted");
        Assert.StartsWith("Pages changed", S9.Tab(s).GetProperty("bannerText").GetString(), StringComparison.Ordinal);
        Assert.Equal(["save", "undoPages"], S9.Tab(s).GetProperty("bannerButtons").EnumerateArray().Select(b => b.GetString()));
    }

    [Trait("Req", "S6")]
    [Fact(Timeout = 180_000)] // E-PJ-23: usage no. 30, our item in the "»" menu (hidden by the ribbon, F29), and the print intent, which draws without animation frames
    public async Task E_PJ_23_the_secondary_menu_holds_the_ocr_item_and_pages_draw_without_frames()
    {
        using var files = new TempFiles();
        var (app, page) = await OpenAsync(files.Pdf("a.pdf", "three-pages.pdf"));
        await using var _a = app;
        Assert.Equal("Recognise text (OCR)", await page.Locator("#versoOcr").TextContentAsync());
        await page.EvaluateAsync("() => document.getElementById('versoOcr').click()");
        Assert.False(await page.Locator("#secondaryToolbar").IsVisibleAsync());
        Assert.True(await page.EvaluateAsync<bool>("""
            async () => {
              const frame = window.requestAnimationFrame;
              window.requestAnimationFrame = () => 0;
              try {
                const p = await PDFViewerApplication.pdfDocument.getPage(3), canvas = document.createElement("canvas"), viewport = p.getViewport({ scale: 1 });
                canvas.width = viewport.width;
                canvas.height = viewport.height;
                const done = p.render({ canvas, canvasContext: canvas.getContext("2d"), viewport, intent: "print", annotationMode: 0 }).promise.then(() => true);
                return await Promise.race([done, new Promise(r => setTimeout(() => r(false), 10000))]);
              } finally {
                window.requestAnimationFrame = frame;
              }
            }
            """));
    }
}
