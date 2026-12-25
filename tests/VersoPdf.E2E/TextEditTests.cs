using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Playwright;
using VersoPdf.Facts;
using VersoPdf.Testing;
using Xunit;

namespace VersoPdf.E2E;

// F24: editing a paragraph of existing text. Contract: command editText (the mode), state.tabs[i].textMode / textEditing / textChanged /
// textNotice (the last refusal), banner textMode, workingCopy once an edit is applied. Results are read from the saved file with mutool.
static class TextPdf
{
    // One page, 612 x 792. Helvetica, not embedded: drawn with this PC's Arial, as the new text is.
    public const string Content = """
        0.9 0.95 1 rg 60 560 400 60 re f
        0.2 0.4 0.6 RG 1 w 60 500 480 20 re S
        BT /F1 18 Tf 0 0 0 rg 0 0 0 RG 0.4 w 2 Tr 1 0 0 1 72 740 Tm (Monthly note) Tj ET
        BT 0 Tr /F1 12 Tf 0.1 0.1 0.1 rg 1 0 0 1 72 700 Tm (The sample fund returned 4.2% in ) Tj (November, ahead of its index. The) Tj
        0 -14.4 Td [(largest contr) 20 (ibution came from industrial companies.)] TJ ET
        BT /F1 12 Tf 0 0 0.5 rg 14 TL 72 600 Td (The fee is 1.20% per year.) Tj T* (Paid every quarter.) ' ET
        BT /F1 10 Tf 0 g 1 0 0 1 64 506 Tm (November) Tj 1 0 0 1 300 506 Tm (4.2%) Tj ET
        BT /F1 12 Tf 0 1 -1 0 560 300 Tm (Rotated words) Tj ET
        BT /F1 12 Tf 3 Tr 1 0 0 1 72 400 Tm (Scanned words) Tj ET
        q 1 0 0 1 72 350 cm /Fx1 Do Q
        BT 0 Tr /F1 12 Tf 0 g 1 0 0 1 72 250 Tm (Last line of the page.) Tj ET
        """;

    public static byte[] Build(string content = Content, string pageExtra = "")
    {
        const string second = "BT /F1 12 Tf 0 g 72 700 Td (The second page) Tj ET";
        const string form = "BT /F1 12 Tf 0 g 1 0 0 1 0 0 Tm (Inside a form) Tj ET";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 7 0 R] /Count 2 /Resources << /Font << /F1 5 0 R >> /XObject << /Fx1 6 0 R >> >> /MediaBox [0 0 612 792] >>",
            $"<< /Type /Page /Parent 2 0 R /Contents 4 0 R {pageExtra} >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Type /XObject /Subtype /Form /BBox [0 -5 200 20] /Resources << /Font << /F1 5 0 R >> >> /Length {form.Length} >>\nstream\n{form}\nendstream",
            "<< /Type /Page /Parent 2 0 R /Contents 8 0 R >>",
            $"<< /Length {second.Length} >>\nstream\n{second}\nendstream",
        ];
        return Assemble(objects);
    }

    // A landscape page, then portrait ones, each saying its number.
    public static byte[] MixedSizes(int pages)
    {
        var kids = string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{4 + 2 * i} 0 R"));
        List<string> objects = ["<< /Type /Catalog /Pages 2 0 R >>", $"<< /Type /Pages /Kids [{kids}] /Count {pages} /Resources << /Font << /F1 3 0 R >> >> >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"];
        for (var i = 1; i <= pages; i++)
        {
            var content = $"BT /F1 12 Tf 0 g 72 300 Td (Text of page {i}.) Tj ET";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {(i == 1 ? "842 595" : "595 842")}] /Contents {objects.Count + 2} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        return Assemble([.. objects]);
    }

    static byte[] Assemble(string[] objects)
    {
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append(o.ToString("D10")).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    public static string Mutool(params string[] args)
    {
        var psi = new ProcessStartInfo(Repo.MutoolExe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error.Result);
        return output;
    }

    public static string Text(string pdf, int page = 1) => Mutool("draw", "-q", "-F", "txt", pdf, page.ToString());

    // The lines of a page with the start of their baseline, in points from the top left corner.
    public static List<(string Text, double X, double Y)> Lines(string pdf, int page = 1)
    {
        var xml = XDocument.Parse(Mutool("draw", "-q", "-F", "stext", pdf, page.ToString()));
        return [.. xml.Descendants("line").Select(l => l.Descendants("char").ToList()).Where(c => c.Count > 0)
            .Select(c => (string.Concat(c.Select(x => (string)x.Attribute("c")!)), (double)c[0].Attribute("x")!, (double)c[0].Attribute("y")!))];
    }

    // The page as grey levels, 100 dpi: (width, height, bytes).
    public static (int Width, int Height, byte[] Pixels) Grey(string pdf, int page = 1)
    {
        var file = pdf + "." + Guid.NewGuid().ToString("N") + ".pgm";
        Mutool("draw", "-q", "-r", "100", "-c", "gray", "-o", file, pdf, page.ToString());
        var bytes = File.ReadAllBytes(file);
        File.Delete(file);
        var head = new List<string>();
        var at = 0;
        while (head.Count < 4)
        {
            var start = at;
            while (bytes[at] > 32) at++;
            head.Add(Encoding.ASCII.GetString(bytes, start, at - start));
            at++;
        }
        return (int.Parse(head[1]), int.Parse(head[2]), bytes[at..]);
    }

    // The rows (in points from the top) where two renderings of a page differ.
    public static (double First, double Last)? DifferentRows(string before, string after, int page = 1)
    {
        var (a, b) = (Grey(before, page), Grey(after, page));
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        var rows = Enumerable.Range(0, a.Height).Where(y => !a.Pixels.AsSpan(y * a.Width, a.Width).SequenceEqual(b.Pixels.AsSpan(y * a.Width, a.Width))).ToList();
        return rows.Count == 0 ? null : (rows[0] * 0.72, rows[^1] * 0.72);
    }

    public static async Task<(AppHost App, IPage Page, string Path)> OpenAsync(TempFiles files, byte[]? pdf = null)
    {
        var path = Path.Combine(files.Dir, "note.pdf");
        File.WriteAllBytes(path, pdf ?? Build());
        var app = await AppHost.LaunchAsync([path]);
        await app.WaitForTabAsync("Ready");
        await app.WaitForStateAsync(s => Tab(s).GetProperty("pagesTools").ValueKind == JsonValueKind.Object && Tab(s).GetProperty("pagesTools").GetProperty("reason").GetString() != "checking", "page tools");
        var page = await app.GetPageAsync();
        await AppHost.WaitFirstCanvasAsync(page);
        return (app, page, path);
    }

    public static JsonElement Tab(JsonElement state) => state.GetProperty("tabs")[0];

    public static async Task ModeAsync(AppHost app, bool on = true, bool command = true)
    {
        if (command) await app.CommandAsync("editText");
        await app.WaitForStateAsync(s => Tab(s).GetProperty("textMode").GetBoolean() == on, "text mode " + on);
    }

    public static async Task ClickTextAsync(IPage page, string text)
    {
        var span = page.Locator("#viewer .textLayer span:not(.markedContent)", new() { HasText = text }).First;
        await span.WaitForAsync();
        await span.ScrollIntoViewIfNeededAsync();
        var b = (await span.BoundingBoxAsync())!;
        await page.Mouse.ClickAsync(b.X + b.Width / 2, b.Y + b.Height / 2);
    }

    // Opens the editor on the paragraph holding `text` and replaces what it says.
    public static async Task<string> TypeOverAsync(AppHost app, IPage page, string text, Func<string, string> change)
    {
        await ClickTextAsync(page, text);
        await app.WaitForStateAsync(s => Tab(s).GetProperty("textEditing").GetBoolean(), "editor open");
        var old = await page.Locator(".versoTextEditor").InnerTextAsync();
        await page.Keyboard.PressAsync("Control+A");
        await page.Keyboard.InsertTextAsync(change(old));
        await app.WaitForStateAsync(s => Tab(s).GetProperty("textChanged").GetBoolean(), "change reported");
        return old;
    }

    public static async Task AppliedAsync(AppHost app, int reloads) =>
        await app.WaitForStateAsync(s => Tab(s).GetProperty("reloads").GetInt32() >= reloads && Tab(s).GetProperty("state").GetString() == "Ready" && Tab(s).GetProperty("workingCopy").GetBoolean(), "edit applied");
}

public class TextEditTests
{
    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-01
    public async Task E_F24_01_a_paragraph_is_changed_and_nothing_else_on_the_page()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        var original = Path.Combine(files.Dir, "original.pdf");
        File.Copy(path, original);

        await TextPdf.ModeAsync(app);
        var old = await TextPdf.TypeOverAsync(app, page, "largest contr", t => t.Replace("4.2%", "5.1%").Replace("industrial", "technology"));
        Assert.Equal("The sample fund returned 4.2% in November, ahead of its index. The largest contribution came from industrial companies.", old);
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        Assert.Equal(await File.ReadAllBytesAsync(original, TestContext.Current.CancellationToken), await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)); // nothing written before Save

        await app.CommandAsync("save");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("dirty").GetBoolean() && s.GetProperty("pendingSaves").GetInt32() == 0, "saved");
        Qpdf.Check(path);
        var text = TextPdf.Text(path);
        Assert.Contains("returned 5.1% in", text);
        Assert.Contains("technology companies.", text);
        Assert.DoesNotContain("returned 4.2%", text);
        Assert.DoesNotContain("industrial", text);
        foreach (var kept in new[] { "Monthly note", "The fee is 1.20% per year.", "Paid every quarter.", "November", "4.2%", "Inside a form", "Last line of the page." }) Assert.Contains(kept, text);
        // The two lines of the paragraph: baselines at 92 and 106.4 pt from the top.
        var rows = TextPdf.DifferentRows(original, path);
        Assert.NotNull(rows);
        Assert.InRange(rows.Value.First, 80, 93);
        Assert.InRange(rows.Value.Last, 92, 111);
        Assert.Null(TextPdf.DifferentRows(original, path, page: 2));
    }

    static async Task SaveAsync(AppHost app)
    {
        await app.CommandAsync("save");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("dirty").GetBoolean() && s.GetProperty("pendingSaves").GetInt32() == 0 && TextPdf.Tab(s).GetProperty("state").GetString() == "Ready", "saved");
    }

    static Task NoticeAsync(AppHost app, string reason) =>
        app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("textNotice").GetString() == reason, "refusal " + reason);

    [Trait("Req", "F24")]
    [Theory(Timeout = 180_000)] // E-F24-02: what cannot be edited is refused, with its reason, and nothing changes
    [InlineData("Rotated words", "rotated")]
    [InlineData("Scanned words", "scanned")]
    [InlineData("Inside a form", "content")]
    public async Task E_F24_02_text_that_cannot_be_edited_is_refused_with_a_reason(string text, string reason)
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        var before = File.ReadAllBytes(path);
        await TextPdf.ModeAsync(app);
        await TextPdf.ClickTextAsync(page, text);
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("textNotice").GetString() is { } n && (n == reason || reason == "content" && n == "notFound"), "refusal " + reason);
        var tab = TextPdf.Tab(await app.GetStateAsync());
        Assert.False(tab.GetProperty("textEditing").GetBoolean());
        Assert.False(tab.GetProperty("dirty").GetBoolean());
        Assert.Equal("textMode", tab.GetProperty("banner").GetString());
        Assert.Equal(0, await page.Locator(".versoTextEditor").CountAsync());
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-03: text that would run over something else is not applied; the editor stays, Esc gives up
    public async Task E_F24_03_a_text_too_long_for_its_place_is_refused_and_can_be_cancelled()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "The fee is", _ => string.Join(' ', Enumerable.Repeat("a much longer text", 40)));
        await page.Keyboard.PressAsync("Control+Enter");
        await NoticeAsync(app, "space");
        Assert.Equal(1, await page.Locator(".versoTextEditor").CountAsync());
        Assert.True(TextPdf.Tab(await app.GetStateAsync()).GetProperty("dirty").GetBoolean());
        await page.Keyboard.PressAsync("Escape");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("textEditing").GetBoolean(), "editor closed");
        var tab = TextPdf.Tab(await app.GetStateAsync());
        Assert.False(tab.GetProperty("dirty").GetBoolean());
        Assert.False(tab.GetProperty("workingCopy").GetBoolean());
    }

    [Trait("Req", "F24")]
    [Trait("Req", "F5")]
    [Fact(Timeout = 180_000)] // E-F24-04: what is on the screen is what is saved
    public async Task E_F24_04_save_applies_the_text_being_typed()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "Typed and saved at once.");
        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("Typed and saved at once.", text);
        Assert.DoesNotContain("Last line of the page.", text);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-24: the ribbon's "Edit text": on, then off; the page's own button follows (F29)
    public async Task E_F24_24_the_toolbar_button_turns_the_mode_on_and_off()
    {
        using var files = new TempFiles();
        var (app, page, _) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await Ribbon.PressAsync(app, "edit");
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("textMode").GetBoolean(), "mode on");
        await page.WaitForFunctionAsync("() => document.getElementById('versoEditText').getAttribute('aria-pressed') === 'true'");
        await Ribbon.PressAsync(app, "edit");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("textMode").GetBoolean(), "mode off");
        await page.WaitForFunctionAsync("() => document.getElementById('versoEditText').getAttribute('aria-pressed') === 'false'");
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-27: the text of a link is edited, the link is not followed, and nothing but the editor takes the keyboard
    public async Task E_F24_27_a_click_on_the_text_of_a_link_edits_it_and_does_not_follow_it()
    {
        await using var env = await PagesEnv.OpenAsync(); // "Page one" is a link to page 5
        await S9.WaitToolsAsync(env.App, "full", "none");
        await TextPdf.ModeAsync(env.App);
        await env.Page.WaitForSelectorAsync(".page[data-page-number='1'] .linkAnnotation", new() { State = WaitForSelectorState.Attached });
        await env.Page.EvaluateAsync("() => { document.activeElement?.blur(); window.__focused = []; document.addEventListener('focusin', e => __focused.push(e.target.className), true); }");
        await TextPdf.TypeOverAsync(env.App, env.Page, "Page one", _ => "Typed.");
        await env.Page.WaitForTimeoutAsync(1000); // time for a page followed by mistake to be drawn
        Assert.Equal(["versoTextEditor"], await env.Page.EvaluateAsync<string[]>("() => __focused"));
        Assert.Equal(1, await env.Page.EvaluateAsync<int>("() => PDFViewerApplication.page"));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-23: a title that is the widest text of its page may grow into the free space on its right, on one line
    public async Task E_F24_23_a_title_alone_on_its_page_grows_on_one_line()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build("BT /F1 24 Tf 0 g 1 0 0 1 72 700 Tm (Board report) Tj /F1 10 Tf 0 -30 Td (Draft) Tj ET"));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Board report", _ => "Board report of the third quarter");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        Assert.Equal(["Board report of the third quarter", "Draft"], TextPdf.Lines(path).OrderBy(l => l.Y).Select(l => l.Text.Trim()));
    }

    [Trait("Req", "F24")]
    [Trait("Req", "F6")]
    [Fact(Timeout = 180_000)] // E-F24-21: likewise for a copy: the flattened file has the text typed and not applied
    public async Task E_F24_21_a_flattened_copy_has_the_text_being_typed()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        var sha = Qpdf.Sha(path);
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "Typed, then flattened.");
        var target = Path.Combine(files.Dir, "flat.pdf");
        await app.AnswerNextPromptAsync(target);
        await app.CommandAsync("flatten");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(100, TestContext.Current.CancellationToken);
        await app.WaitForStateAsync(s => s.GetProperty("pendingSaves").GetInt32() == 0, "written");
        Assert.Contains("Typed, then flattened.", TextPdf.Text(target));
        Assert.Equal(sha, Qpdf.Sha(path));
    }

    [Trait("Req", "F24")]
    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F24-22: a click in the pages panel applies the text, as a click elsewhere on the page, and selects nothing yet
    public async Task E_F24_22_a_click_in_the_pages_panel_applies_the_text_first()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await TextPdf.ModeAsync(env.App);
        await TextPdf.TypeOverAsync(env.App, env.Page, "Page one", _ => "Edited one MARKER-P1");
        await env.Panel.CheckAsync(4);
        await TextPdf.AppliedAsync(env.App, 1);
        var panel = await Panel.OfAsync(env.App, 0);
        await S9.WaitPolicyAppliedAsync(env.App);
        Assert.Empty(await panel.CheckedPositionsAsync());
        await S9.WaitToolsAsync(env.App, "full", "none");
        await panel.DeletePageAsync(4);
        await panel.WaitMappingAsync([1, 2, 3, 5]);
        await SaveAsync(env.App);
        await env.App.WaitForStateAsync(s => S9.TabState(s) == "Ready" && S9.NumPages(s) == 4, "pages saved");
        var after = VersoPdf.Facts.PdfFacts.Of(env.DocPath);
        Assert.Equal("Edited one MARKER-P1", string.Join(' ', after.PageTexts[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal(["MARKER-P2", "MARKER-P3", "MARKER-P5"], PagesAssert.Markers(after).Skip(1));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-05: two edits add up; undo gives the saved version back
    public async Task E_F24_05_edits_add_up_and_undo_returns_to_the_saved_version()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "First change.");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await AppHost.WaitFirstCanvasAsync(page);
        await TextPdf.ModeAsync(app, true, command: false);
        await TextPdf.TypeOverAsync(app, page, "Monthly note", _ => "Second change");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 2);
        await AppHost.WaitFirstCanvasAsync(page);
        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("First change.", text);
        Assert.Contains("Second change", text);

        // A paragraph edited before is edited again: its first new version goes.
        await TextPdf.TypeOverAsync(app, page, "Second change", t => t + " again");
        await page.Keyboard.PressAsync("Control+Enter");
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("workingCopy").GetBoolean() && TextPdf.Tab(s).GetProperty("state").GetString() == "Ready", "edited again");
        await AppHost.WaitFirstCanvasAsync(page);
        await SaveAsync(app);
        Assert.Single(TextPdf.Lines(path), l => l.Text.StartsWith("Second change", StringComparison.Ordinal));
        Assert.Contains("Second change again", TextPdf.Text(path));

        await TextPdf.TypeOverAsync(app, page, "First change", _ => "Third change.");
        await page.Keyboard.PressAsync("Control+Enter");
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("workingCopy").GetBoolean() && TextPdf.Tab(s).GetProperty("state").GetString() == "Ready", "third edit applied");
        await app.CommandAsync("bannerAction", new { index = 0, action = "undoPages" });
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("workingCopy").GetBoolean() && !TextPdf.Tab(s).GetProperty("dirty").GetBoolean() && TextPdf.Tab(s).GetProperty("state").GetString() == "Ready", "undone");
        await page.Locator("#viewer .textLayer span:not(.markedContent)", new() { HasText = "First change." }).First.WaitForAsync();
        Assert.DoesNotContain("Third change.", TextPdf.Text(path));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-12: the reload after an edit shows the same place at the same zoom
    public async Task E_F24_12_the_view_stays_where_it_was_after_an_edit()
    {
        using var files = new TempFiles();
        var (app, page, _) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await page.EvaluateAsync("() => { PDFViewerApplication.pdfViewer.currentScaleValue = '1.3'; }");
        await AppHost.WaitFirstCanvasAsync(page);
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "The last line, changed.");
        var before = await page.EvaluateAsync<double[]>("() => [PDFViewerApplication.pdfViewer.currentScale, PDFViewerApplication.pdfViewer.container.scrollTop]");
        Assert.True(before[1] > 100);
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.versoText === 'on'");
        await page.Locator("#viewer .textLayer span:not(.markedContent)", new() { HasText = "The last line, changed." }).First.WaitForAsync();
        var after = await page.EvaluateAsync<double[]>("() => [PDFViewerApplication.pdfViewer.currentScale, PDFViewerApplication.pdfViewer.container.scrollTop]");
        Assert.Equal(before[0], after[0], 3);
        Assert.InRange(after[1] - before[1], -3, 3);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-17: likewise when the other pages are taller than the first, whose size pdf.js gives them all at first
    public async Task E_F24_17_the_view_stays_on_the_edited_page_among_pages_of_other_sizes()
    {
        using var files = new TempFiles();
        const int edited = 195;
        var (app, page, _) = await TextPdf.OpenAsync(files, TextPdf.MixedSizes(200));
        await using var _a = app;
        // Shown before the mode: its banner resizes the view, and pdf.js then returns to the last place it has drawn.
        await page.EvaluateAsync("async n => { await PDFViewerApplication.pdfViewer.pagesPromise; PDFViewerApplication.page = n; }", edited);
        await page.Locator("#viewer .textLayer span:not(.markedContent)", new() { HasText = $"Text of page {edited}." }).First.WaitForAsync();
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, $"Text of page {edited}.", t => t + " Changed.");
        const string where = "n => PDFViewerApplication.pdfViewer.getPageView(n - 1).div.getBoundingClientRect().top";
        var before = await page.EvaluateAsync<double>(where, edited);
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.versoText === 'on'");
        // Two frames after every size is known: pdf.js and the edit have placed the page.
        await page.EvaluateAsync("async () => { await PDFViewerApplication.pdfViewer.pagesPromise; for (let i = 0; i < 2; i++) await new Promise(requestAnimationFrame); }");
        Assert.InRange(await page.EvaluateAsync<double>(where, edited) - before, -3, 3);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-19: likewise when pdf.js sets its own initial view after the mode is back (it waits for a first frame)
    public async Task E_F24_19_the_view_stays_when_the_initial_view_of_pdfjs_comes_late()
    {
        using var files = new TempFiles();
        var (app, page, _) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await page.EvaluateAsync("() => { PDFViewerApplication.pdfViewer.currentScaleValue = '1.3'; }");
        await AppHost.WaitFirstCanvasAsync(page);
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "The last line, changed.");
        const string view = "() => [PDFViewerApplication.pdfViewer.currentScale, PDFViewerApplication.pdfViewer.container.scrollTop]";
        var before = await page.EvaluateAsync<double[]>(view);
        Assert.True(before[1] > 100);
        await page.AddInitScriptAsync("{ const frame = window.requestAnimationFrame.bind(window), start = performance.now(); window.requestAnimationFrame = f => performance.now() - start < 1000 ? setTimeout(() => frame(f), 1000) : frame(f); }");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.versoText === 'on' && PDFViewerApplication.isInitialViewSet");
        await page.EvaluateAsync("async () => { for (let i = 0; i < 2; i++) await new Promise(requestAnimationFrame); }");
        var after = await page.EvaluateAsync<double[]>(view);
        Assert.Equal(before[0], after[0], 3);
        Assert.InRange(after[1] - before[1], -3, 3);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-20: the place is right as soon as the mode is back, before pdf.js has read every page: no jump is seen
    public async Task E_F24_20_the_view_is_back_at_once_after_an_edit()
    {
        using var files = new TempFiles();
        var (app, page, _) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await page.EvaluateAsync("() => { PDFViewerApplication.pdfViewer.currentScaleValue = '1.3'; }");
        await AppHost.WaitFirstCanvasAsync(page);
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "The last line, changed.");
        var before = await page.EvaluateAsync<double>("() => PDFViewerApplication.pdfViewer.container.scrollTop");
        Assert.True(before > 100);
        await page.AddInitScriptAsync("new MutationObserver((_, o) => { if (document.documentElement.dataset.versoText !== 'on') return; o.disconnect(); window.__topWhenOn = PDFViewerApplication.pdfViewer.container.scrollTop; })"
            + ".observe(document, { subtree: true, attributes: true, attributeFilter: ['data-verso-text'] });");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await page.WaitForFunctionAsync("() => window.__topWhenOn !== undefined");
        Assert.InRange(await page.EvaluateAsync<double>("() => window.__topWhenOn") - before, -3, 3);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-06
    public async Task E_F24_06_a_paragraph_can_be_removed()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => " ");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        Assert.DoesNotContain("Last line", TextPdf.Text(path));
        Assert.Contains("Monthly note", TextPdf.Text(path));
    }

    [Trait("Req", "F24")]
    [Theory(Timeout = 180_000)] // E-F24-07: the new text lands on the old baseline whatever the page's boxes
    [InlineData("/CropBox [36 36 576 770]")]
    [InlineData("/MediaBox [-50 -20 612 792]")]
    public async Task E_F24_07_the_new_text_is_placed_exactly_on_a_cropped_or_shifted_page(string extra)
    {
        using var files = new TempFiles();
        var pdf = TextPdf.Build(pageExtra: extra);
        var (app, page, path) = await TextPdf.OpenAsync(files, pdf);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        // The same words, one letter more: the line must keep its place to a fraction of a point.
        await TextPdf.TypeOverAsync(app, page, "The fee is", t => t + "!");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        var lines = TextPdf.Lines(path);
        var edited = Assert.Single(lines, l => l.Text.StartsWith("The fee is", StringComparison.Ordinal));
        var original = Path.Combine(files.Dir, "original.pdf");
        File.WriteAllBytes(original, pdf);
        var old = Assert.Single(TextPdf.Lines(original), l => l.Text.StartsWith("The fee is", StringComparison.Ordinal));
        Assert.EndsWith("!", edited.Text);
        Assert.InRange(edited.X - old.X, -0.15, 0.15);
        Assert.InRange(edited.Y - old.Y, -0.15, 0.15);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-08: an owner password stays, as for page changes
    public async Task E_F24_08_an_owner_password_only_document_stays_encrypted()
    {
        using var files = new TempFiles();
        var plain = Path.Combine(files.Dir, "plain.pdf");
        var locked = Path.Combine(files.Dir, "locked.pdf");
        File.WriteAllBytes(plain, TextPdf.Build());
        Assert.Equal(0, PdfFacts.Run(Path.Combine(Paths.AppDir, "qpdf", "qpdf.exe"), "--encrypt", "", "owner", "256", "--", plain, locked).Code);
        var (app, page, path) = await TextPdf.OpenAsync(files, File.ReadAllBytes(locked));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "Edited and still protected.");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        Assert.Equal(3, PdfFacts.Run(Path.Combine(Paths.AppDir, "qpdf", "qpdf.exe"), "--requires-password", path).Code); // encrypted, no password to open
        Assert.Contains("Edited and still protected.", TextPdf.Text(path));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-31: an annotation not saved: the refusal offers to save it ("Save"); after the save, a click edits the text
    public async Task E_F24_31_the_refusal_for_an_unsaved_annotation_offers_to_save_it()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await Edit.FreeTextAsync(page, "A note");
        await Edit.WaitDirtyAsync(app, true);
        await TextPdf.ModeAsync(app);
        await app.AnswerNextPromptAsync("Continue");
        await TextPdf.ClickTextAsync(page, "Last line");
        await app.WaitForStateAsync(s => S9.Prompts(s, "saveFirstText") == 1, "asked");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("dirty").GetBoolean() && s.GetProperty("pendingSaves").GetInt32() == 0, "saved");
        Assert.Single(Qpdf.Annotations(path, "FreeText"));
        await TextPdf.ClickTextAsync(page, "Last line");
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("textEditing").GetBoolean(), "editing");
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-09: an annotation not saved would be lost by the reload: the edit waits for a save
    public async Task E_F24_09_an_unsaved_annotation_comes_first()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await Edit.FreeTextAsync(page, "A note");
        await Edit.WaitDirtyAsync(app, true);
        await TextPdf.ModeAsync(app);
        await TextPdf.ClickTextAsync(page, "Last line");
        await NoticeAsync(app, "unsaved");
        await SaveAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "After the note.");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        Assert.Single(Qpdf.Annotations(path, "FreeText"));
        Assert.Contains("After the note.", TextPdf.Text(path));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-10: a signed document asks first, as for page changes
    public async Task E_F24_10_a_signed_document_asks_before_its_text_can_be_edited()
    {
        using var files = new TempFiles();
        await using var app = await AppHost.LaunchAsync([files.Pdf("signed.pdf", "signed-fake.pdf")]);
        await app.WaitForTabAsync("Ready");
        await app.AnswerNextPromptAsync("No");
        await app.CommandAsync("editText");
        await S7.WaitPromptsAsync(app, "signedPages", 1);
        Assert.False(TextPdf.Tab(await app.GetStateAsync()).GetProperty("textMode").GetBoolean());
        await app.AnswerNextPromptAsync("Yes");
        await app.CommandAsync("editText");
        await app.WaitForStateAsync(s => TextPdf.Tab(s).GetProperty("signedPagesAcknowledged").GetBoolean(), "acknowledged");
        await TextPdf.ModeAsync(app);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-13: a text a little too long is drawn a little smaller, never over its neighbour
    public async Task E_F24_13_a_text_slightly_too_long_is_made_smaller()
    {
        using var files = new TempFiles();
        // Two cells on one line: the first has room for a few letters more, not for a second line (the rule below).
        const string cells = "0 G 1 w 60 498 480 22 re S BT /F1 10 Tf 0 g 1 0 0 1 64 506 Tm (Administrative expenses) Tj 1 0 0 1 182 506 Tm (4.2%) Tj ET";
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(cells));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Administrative", t => t + "!!");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        var lines = TextPdf.Lines(path);
        Assert.Single(lines, l => l.Text.Contains("Administrative expenses!!", StringComparison.Ordinal));
        var sizes = XDocument.Parse(TextPdf.Mutool("draw", "-q", "-F", "stext", path, "1")).Descendants("font").Where(f => f.Value is not null && f.Elements("char").Any(c => (string)c.Attribute("c")! == "!")).Select(f => (double)f.Attribute("size")!).ToList();
        Assert.All(sizes, s => Assert.InRange(s, 8.9, 10.01));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-14: a line drawn by one command from blanks on; two texts drawn by one command are not parted
    public async Task E_F24_14_a_command_that_also_draws_something_else_is_left_alone()
    {
        using var files = new TempFiles();
        const string content = "BT /F1 12 Tf 0 g 1 0 0 1 40 700 Tm (          ) Tj (After some blanks) Tj ET BT /F1 12 Tf 1 0 0 1 72 600 Tm [(Left text) -9000 (Right text)] TJ ET";
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(content));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.ClickTextAsync(page, "Left text");
        await NoticeAsync(app, "content");
        await TextPdf.TypeOverAsync(app, page, "After some", t => t + ", changed");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("After some blanks, changed", text);
        Assert.Contains("Left text", text);
        Assert.Contains("Right text", text);
    }

    // Pages drawn with one pixel more, far from any text: every page of the open document, or of the n-th document loaded from now on.
    const string Stain = """
        ([what, nth]) => {
          const stained = page => new Proxy(page, { get(target, name) {
            const value = target[name];
            if (name !== "render") return typeof value === "function" ? value.bind(target) : value;
            return options => {
              const task = target.render(options);
              return { promise: task.promise.then(() => { options.canvasContext.resetTransform(); options.canvasContext.fillStyle = "#ff0000"; options.canvasContext.fillRect(5, 5, 1, 1); }) };
            };
          } });
          const stainedDocument = doc => new Proxy(doc, { get(target, name) {
            const value = target[name];
            if (name === "getPage") return async n => stained(await target.getPage(n));
            return typeof value === "function" ? value.bind(target) : value;
          } });
          if (what === "viewer") {
            const doc = PDFViewerApplication.pdfDocument, getPage = doc.getPage.bind(doc);
            doc.getPage = async n => stained(await getPage(n));
            return;
          }
          const load = pdfjsLib.getDocument;
          let count = 0;
          pdfjsLib.getDocument = options => {
            const task = load(options);
            return ++count === nth ? { promise: task.promise.then(stainedDocument), destroy: () => task.destroy() } : task;
          };
        }
        """;

    [Trait("Req", "F24")]
    [Trait("Req", "F5")]
    [Fact(Timeout = 180_000)] // E-F24-15: the guard: one pixel changed elsewhere on the page, and the edit is not kept
    public async Task E_F24_15_an_edit_that_changes_anything_else_is_refused()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "Never kept.");
        await page.EvaluateAsync(Stain, new object[] { "loaded", 1 });
        await page.Keyboard.PressAsync("Control+Enter");
        await NoticeAsync(app, "guard");
        var tab = TextPdf.Tab(await app.GetStateAsync());
        Assert.False(tab.GetProperty("workingCopy").GetBoolean());
        Assert.Equal(0, tab.GetProperty("reloads").GetInt32());
        // The editor is still there with the text, and takes the keyboard: Esc gives up.
        Assert.Equal("Never kept.", await page.Locator(".versoTextEditor").InnerTextAsync());
        await page.Keyboard.PressAsync("Escape");
        await app.WaitForStateAsync(s => !TextPdf.Tab(s).GetProperty("textEditing").GetBoolean() && !TextPdf.Tab(s).GetProperty("dirty").GetBoolean(), "editor closed");
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-16: the open copy drawn otherwise than a fresh one: like is compared with like
    public async Task E_F24_16_a_difference_between_two_copies_of_the_document_is_not_a_change()
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await page.EvaluateAsync(Stain, new object[] { "viewer", 0 });
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Last line", _ => "Kept.");
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        Assert.Contains("Kept.", TextPdf.Text(path));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-18: justified words far apart are one line when one command draws them; a rule still parts cells
    public async Task E_F24_18_justified_text_in_a_narrow_column_is_one_paragraph()
    {
        using var files = new TempFiles();
        const string content = "0 G 1 w 60 560 m 60 620 l S 200 560 m 200 620 l S BT /F1 10 Tf 0 g 1 0 0 1 64 606 Tm [(GHG) -1500 (intensity) -1500 (of)] TJ 0 -12 Td [(investee) -2400 (companies)] TJ "
            + "1 0 0 1 204 606 Tm (Next cell) Tj ET";
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(content));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        Assert.Equal("GHG intensity of investee companies", await TextPdf.TypeOverAsync(app, page, "companies", t => t.Replace("GHG", "Carbon")));
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);
        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("Carbon intensity of", text);
        Assert.DoesNotContain("GHG", text);
        Assert.Contains("Next cell", text);
    }

    // ---- The content scanner, on its own ----

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-11: only the chosen commands go; every other byte stays
    public async Task E_F24_11_the_scanner_finds_each_text_command_and_removes_nothing_else()
    {
        using var files = new TempFiles();
        var (app, page, _) = await TextPdf.OpenAsync(files);
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        const string Scan = """
            content => {
              const bytes = Uint8Array.from(content, c => c.charCodeAt(0));
              const shows = window.versoTextEdit.scan(bytes);
              if (!shows) return null;
              return {
                at: shows.map(s => [s.operator, Math.round(s.x * 100) / 100, Math.round(s.y * 100) / 100, s.chain === shows[0].chain ? 1 : 0, s.size].join(" ")),
                without: String.fromCharCode(...window.versoTextEdit.withoutShows(bytes, shows.slice(0, 1))),
              };
            }
            """;
        async Task<(string[] At, string Without)?> Run(string content)
        {
            var r = await page.EvaluateAsync<JsonElement?>(Scan, content);
            return r is not { ValueKind: JsonValueKind.Object } v ? null
                : (v.GetProperty("at").EnumerateArray().Select(a => a.GetString()!).ToArray(), v.GetProperty("without").GetString()!);
        }

        // Strings with escapes and nested parentheses, a comment that looks like text, a hexadecimal string.
        var r = await Run("BT /F1 12 Tf 10 20 Td (a\\)b(c)ET) Tj % (no) Tj\n<41 42> Tj ET");
        Assert.Equal(["Tj 10 20 1 12", "Tj 10 20 1 12"], r!.Value.At);
        Assert.Equal("BT /F1 12 Tf 10 20 Td   % (no) Tj\n<41 42> Tj ET", r.Value.Without);

        // Moves: Td from the line start, TD sets the leading, T*, ' and "; what ' and " do besides showing text is kept.
        r = await Run("BT /F1 10 Tf 1 0 0 1 100 700 Tm 0 -12 TD [(x) -500 (y)] TJ T* (z) Tj ET");
        Assert.Equal(["TJ 100 688 1 10", "Tj 100 676 0 10"], r!.Value.At);
        r = await Run("BT /F1 10 Tf 14 TL 50 500 Td (one) ' 1 2 (two) \" ET");
        Assert.Equal(["' 50 486 1 10", "\" 50 472 0 10"], r!.Value.At);
        Assert.Equal("BT /F1 10 Tf 14 TL 50 500 Td T*  1 2 (two) \" ET", r.Value.Without);
        r = await Run("BT /F1 10 Tf 14 TL 50 500 Td 1 2 (two) \" ET");
        Assert.Equal("BT /F1 10 Tf 14 TL 50 500 Td 1 Tw 2 Tc T*  ET", r!.Value.Without);

        // The page matrix and the saved states; a text matrix is not kept from one text to the next.
        r = await Run("q 2 0 0 2 10 10 cm BT /F1 5 Tf 1 1 Td (a) Tj ET Q BT /F1 7 Tf (b) Tj ET");
        Assert.Equal(["Tj 12 12 1 5", "Tj 0 0 0 7"], r!.Value.At);

        // An inline image whose bytes hold an operator and an EI of its own.
        r = await Run("q BI /W 4 /H 1 /BPC 8 /CS /G ID \u0001 EI\u0002(Tj EI Q BT /F1 9 Tf 3 4 Td (after) Tj ET");
        Assert.Equal(["Tj 3 4 1 9"], r!.Value.At);

        // Not understood: nothing is offered.
        Assert.Null(await Run("BT /F1 12 Tf (never closed Tj ET"));
        Assert.Null(await Run("(outside) Tj"));
        Assert.Null(await Run("BT /F1 12 Tf 1 0 0 Tm (short matrix) Tj ET"));
    }

    // A slide: a large title in its own column, beside bullet items in small text whose baselines fall between the title's.
    const string Slide = """
        BT /F1 24 Tf 0 g 1 0 0 1 72 600 Tm (First) Tj ET
        BT /F1 24 Tf 0 g 1 0 0 1 60 571.2 Tm (report) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 162 604.6 Tm (\225) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 176 604.6 Tm (Only a general description of the incident and contact information ) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 176 592.6 Tm (required) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 162 577.6 Tm (\225) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 176 577.6 Tm (Other fields are optional, to allow flexibility to add further information if ) Tj ET
        BT /F1 10 Tf 0 g 1 0 0 1 176 565.6 Tm (already available) Tj ET
        """;

    [Trait("Req", "F24")]
    [Theory(Timeout = 180_000)] // E-F24-28: a larger title beside a column of small lines is not part of their lines: one bullet item is edited, in its own size
    [InlineData(24)]
    [InlineData(12)]
    public async Task E_F24_28_a_large_title_beside_small_lines_is_not_their_row(int titleSize)
    {
        using var files = new TempFiles();
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(Slide.Replace("/F1 24 Tf", $"/F1 {titleSize} Tf", StringComparison.Ordinal)));
        await using var _a = app;

        await TextPdf.ModeAsync(app);
        var old = await TextPdf.TypeOverAsync(app, page, "Only a general", t => t.Replace("required", "needed"));
        Assert.Equal("Only a general description of the incident and contact information required", old);
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);

        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("needed", text);
        Assert.DoesNotContain("required", text);
        foreach (var kept in new[] { "First", "report", "Other fields are optional, to allow flexibility to add further information if", "already available" }) Assert.Contains(kept, text);
        Assert.Equal(2, text.Count(c => c == '\u2022'));
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-29: a smooth gradient is empty background: a line may grow over it (a slide's box), and nothing else changes
    public async Task E_F24_29_a_line_may_grow_over_a_smooth_gradient()
    {
        using var files = new TempFiles();
        // A box shaded from top to bottom in thin bands, a step of less than one level each, with white text on it.
        var bands = string.Concat(Enumerable.Range(0, 60).Select(i => FormattableString.Invariant($"0 {0.30 + i * 0.0025:F4} {0.50 + i * 0.0025:F4} rg 60 {560 + i} 480 1.05 re f\n")));
        var content = bands + "BT /F1 10 Tf 1 g 1 0 0 1 72 604 Tm (Only a general description of the incident) Tj ET\nBT /F1 10 Tf 1 g 1 0 0 1 72 592 Tm (required) Tj ET";
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(content));
        await using var _a = app;
        var original = Path.Combine(files.Dir, "original.pdf");
        File.Copy(path, original);

        await TextPdf.ModeAsync(app);
        var old = await TextPdf.TypeOverAsync(app, page, "Only a general", t => t.Replace("required", "required, if known"));
        Assert.Equal("Only a general description of the incident required", old);
        await page.Keyboard.PressAsync("Control+Enter");
        await TextPdf.AppliedAsync(app, 1);

        await SaveAsync(app);
        var text = TextPdf.Text(path);
        Assert.Contains("required, if known", text);
        Assert.Contains("Only a general description of the incident", text);
        // Only the rows of the two lines changed: baselines at 188 and 200 pt from the top.
        var rows = TextPdf.DifferentRows(original, path);
        Assert.NotNull(rows);
        Assert.InRange(rows.Value.First, 176, 202);
        Assert.InRange(rows.Value.Last, 188, 204);
    }

    [Trait("Req", "F24")]
    [Fact(Timeout = 180_000)] // E-F24-30: on a gradient, a faint rule close to its colour is still something: a line that would grow over it is refused
    public async Task E_F24_30_a_faint_rule_on_a_gradient_is_not_empty_background()
    {
        using var files = new TempFiles();
        var bands = string.Concat(Enumerable.Range(0, 60).Select(i => FormattableString.Invariant($"0 {0.30 + i * 0.0025:F4} {0.50 + i * 0.0025:F4} rg 60 {560 + i} 480 1.05 re f\n")));
        // A vertical rule a few levels off the gradient, where the second line would grow even at the smallest size tried (90 %).
        var content = bands + "0 0.37 0.62 RG 0.6 w 125 585 m 125 600 l S\n"
            + "BT /F1 10 Tf 1 g 1 0 0 1 72 604 Tm (Only a general description of the incident) Tj ET\nBT /F1 10 Tf 1 g 1 0 0 1 72 592 Tm (required) Tj ET";
        var (app, page, path) = await TextPdf.OpenAsync(files, TextPdf.Build(content));
        await using var _a = app;
        await TextPdf.ModeAsync(app);
        await TextPdf.TypeOverAsync(app, page, "Only a general", t => t.Replace("required", "required, if known"));
        await page.Keyboard.PressAsync("Control+Enter");
        await NoticeAsync(app, "space");
        Assert.False(TextPdf.Tab(await app.GetStateAsync()).GetProperty("workingCopy").GetBoolean());
    }
}
