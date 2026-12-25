using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using VersoPdf.Facts;
using Xunit;

namespace VersoPdf.E2E;

// F29: the ribbon, the only bar. Test-mode contract: state.ribbon = {tab, tabs: [id], oneLine, groupsShown, height, status: {pageCount, message, zoomPercent}, items: [{id, text, enabled, on, dimmed,
// shown, x, y, width, height, window}]} of the tab shown, bounds in the client area of `window`; commands ribbon {id | "tab:<id>"}, ribbonOption {id, value},
// ribbonSize {size}. Clicks are mouse messages posted to the ribbon's own window, as Windows sends them.
internal sealed class RibbonEnv : IAsyncDisposable
{
    public required AppHost App { get; init; }
    public required IPage Page { get; init; }
    public required TempFiles Files { get; init; }
    public required string Root { get; init; }
    public required string Doc { get; init; }

    public static async Task<RibbonEnv> OpenAsync(string fixture = "simple-text.pdf", JsonObject? settings = null, byte[]? document = null, params string[] more)
    {
        var files = new TempFiles();
        var root = S9.NewRoot();
        AppHost? app = null;
        try
        {
            var doc = files.Pdf("a.pdf", fixture);
            if (document is not null) File.WriteAllBytes(doc, document);
            string[] paths = [doc, .. more.Select((m, i) => files.Pdf($"more{i}.pdf", m))];
            app = await AppHost.LaunchAsync(paths, dataRoot: root, prepareDataRoot: r =>
            {
                S9.WriteSettings(r, new JsonObject { ["restoreSession"] = false });
                if (settings is not null) S9.WriteSettings(r, settings);
            });
            await app.WaitForTabAsync("Ready", paths.Length);
            await app.CommandAsync("activateTab", new { index = 0 });
            var page = await app.GetPageByOriginAsync(S9.Tab(await app.GetStateAsync()).GetProperty("origin").GetString()!);
            await AppHost.WaitFirstCanvasAsync(page);
            var env = new RibbonEnv { App = app, Page = page, Files = files, Root = root, Doc = doc };
            await Edit.WaitPageFreeAsync(app, page);
            await env.WaitAsync("highlight", i => i.Enabled && !i.Dimmed);
            return env;
        }
        catch
        {
            if (app is not null) await app.DisposeAsync();
            files.Dispose();
            S9.DeleteRoot(root);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Files.Dispose();
        S9.DeleteRoot(Root);
    }

    public readonly record struct Item(string Id, bool Enabled, bool On, bool Dimmed, bool Shown, int X, int Y, int Width, int Height, long Window);

    public static JsonElement Ribbon(JsonElement state) => state.GetProperty("ribbon");

    public static Item? Find(JsonElement state, string id) => Ribbon(state).GetProperty("items").EnumerateArray().Where(i => i.GetProperty("id").GetString() == id)
        .Select(i => (Item?)new Item(id, i.GetProperty("enabled").GetBoolean(), i.GetProperty("on").GetBoolean(), i.GetProperty("dimmed").GetBoolean(), i.GetProperty("shown").GetBoolean(),
            i.GetProperty("x").GetInt32(), i.GetProperty("y").GetInt32(), i.GetProperty("width").GetInt32(), i.GetProperty("height").GetInt32(), i.GetProperty("window").GetInt64())).LastOrDefault();

    public async Task<Item> WaitAsync(string id, Func<Item, bool> predicate) =>
        Find(await App.WaitForStateAsync(s => Find(s, id) is { } i && predicate(i), $"ribbon item {id}"), id)!.Value;

    public Task TabAsync(string tab) => App.CommandAsync("ribbon", new { id = "tab:" + tab });

    public async Task ClickAsync(string id, string? tab = null)
    {
        if (tab is not null) await TabAsync(tab);
        var item = await WaitAsync(id, i => i.Enabled && i.Shown);
        Native.Click((nint)item.Window, item.X + item.Width / 2, item.Y + item.Height / 2);
    }

    // A real drag over part of the first line of the page.
    public async Task<string> SelectAsync(double from = 0, double to = 1)
    {
        var line = Page.Locator("#viewer .page[data-page-number='1'] .textLayer span").First;
        await line.WaitForAsync(); // drawn again after a change of zoom
        var b = (await line.BoundingBoxAsync())!;
        var y = b.Y + b.Height / 2;
        await Page.Mouse.MoveAsync((float)(b.X + 1 + (b.Width - 2) * from), y);
        await Page.Mouse.DownAsync();
        await Page.Mouse.MoveAsync((float)(b.X + 1 + (b.Width - 2) * (from + to) / 2), y, new() { Steps = 4 });
        await Page.Mouse.MoveAsync((float)(b.X + 1 + (b.Width - 2) * to), y, new() { Steps = 4 });
        await Page.Mouse.UpAsync();
        return await Page.EvaluateAsync<string>("() => document.getSelection().toString()"); // empty when a tool took it at once
    }

    public Task<int> CountAsync(string selector) => Page.Locator(selector).CountAsync();

    public async Task SaveAsync()
    {
        await App.WaitForStateAsync(s => S9.Tab(s).GetProperty("dirty").GetBoolean(), "modified");
        await ClickAsync("save", "home");
        await Edit.WaitSavedAsync(App);
    }

    static class Native
    {
        [DllImport("user32.dll")]
        static extern bool PostMessageW(nint h, uint message, nint w, nint l);

        public static void Click(nint window, int x, int y)
        {
            Assert.NotEqual(0, window);
            nint point = (y << 16) | (x & 0xffff);
            PostMessageW(window, 0x0200, 0, point); // WM_MOUSEMOVE
            PostMessageW(window, 0x0201, 1, point); // WM_LBUTTONDOWN
            PostMessageW(window, 0x0202, 0, point); // WM_LBUTTONUP
        }
    }
}

public class RibbonTests
{
    const string Comment = "Is this still right?";
    static readonly double[] s_red = [0xc6 / 255.0, 0x28 / 255.0, 0x28 / 255.0];

    // Null until the page has said it.
    static int? LastPage(JsonElement state) => S9.Tab(state).GetProperty("lastPage") is { ValueKind: JsonValueKind.Number } page ? page.GetInt32() : null;

    static double[] Numbers(JsonElement annotation, string key) => [.. annotation.GetProperty(key).EnumerateArray().Select(n => n.GetDouble())];

    static void AssertColor(double[] expected, double[] actual) => Assert.All(expected.Zip(actual), p => Assert.Equal(p.First, p.Second, 0.01));

    static string Tool(JsonElement state) => string.Join(',', new[] { "select", "hand", "highlight", "comment", "text", "draw", "image", "edit" }.Where(t => RibbonEnv.Find(state, t) is { On: true }));

    static async Task TypeCommentAsync(RibbonEnv env)
    {
        var box = env.Page.Locator("#commentManagerTextInput");
        await box.WaitForAsync(new() { State = WaitForSelectorState.Visible });
        Assert.Equal("rgb(43, 45, 49)", await env.Page.EvaluateAsync<string>("() => getComputedStyle(document.getElementById('commentManagerDialog')).backgroundColor")); // the menus' colour (F18)
        await box.ClickAsync();
        await env.Page.Keyboard.TypeAsync(Comment);
        await env.Page.Locator("#commentManagerSaveButton").ClickAsync();
        await box.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-01: one bar, not two: the old bar is not shown, and the page starts at the top of its view
    public async Task E_F29_01_the_ribbon_replaces_the_classic_bar_and_the_one_of_the_page()
    {
        await using var env = await RibbonEnv.OpenAsync();
        var s = await env.App.GetStateAsync();
        Assert.Equal(["home", "comment", "edit", "pages", "protect", "view"], RibbonEnv.Ribbon(s).GetProperty("tabs").EnumerateArray().Select(t => t.GetString()!).ToArray());
        Assert.Equal("home", RibbonEnv.Ribbon(s).GetProperty("tab").GetString());
        Assert.Equal("select", Tool(s));
        Assert.False(await env.Page.Locator("#editorHighlightButton").IsVisibleAsync());
        Assert.False(await env.Page.Locator("#secondaryToolbarToggleButton").IsVisibleAsync());
        Assert.Equal("hidden", await env.Page.EvaluateAsync<string>("() => getComputedStyle(document.getElementById('printButton')).visibility")); // nor reached with Tab
        // Sized for the screen it is on: 38 and 96 logical pixels, or 48 on one line (a quick button is 30 wide).
        var logical = RibbonEnv.Find(s, "undo")!.Value.Width / 30.0;
        Assert.Equal((RibbonEnv.Ribbon(s).GetProperty("oneLine").GetBoolean() ? 86 : 134) * logical, RibbonEnv.Ribbon(s).GetProperty("height").GetInt32(), 3.0);
        Assert.Equal(0, await env.Page.EvaluateAsync<double>("() => document.getElementById('viewerContainer').getBoundingClientRect().top"));
        Assert.Equal(0, S9.Tab(s).GetProperty("rejectedMessages").GetInt32());
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-02: the text stays selected under the click, the highlight has the colour of the ribbon, the tool stays on
    public async Task E_F29_02_highlight_marks_the_text_selected_before_the_click()
    {
        await using var env = await RibbonEnv.OpenAsync(settings: new JsonObject { ["preferences"] = new JsonObject { ["highlightColor"] = "#80ebff" } });
        Assert.NotEmpty(await env.SelectAsync(0, 0.5));
        await env.ClickAsync("highlight");
        await env.Page.Locator(".highlightEditor").WaitForAsync();
        Assert.Equal("highlight", Tool(await env.App.WaitForStateAsync(s => Tool(s) == "highlight", "tool on")));
        await env.SaveAsync();
        var highlight = Assert.Single(Qpdf.Annotations(env.Doc, "Highlight"));
        AssertColor([0x80 / 255.0, 0xeb / 255.0, 1], Numbers(highlight, "/C"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-03: without a selection the tool waits for one; a second click turns it off
    public async Task E_F29_03_highlight_waits_for_the_next_selection_and_turns_off()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("highlight");
        await env.WaitAsync("highlight", i => i.On);
        Assert.Equal(0, await env.CountAsync(".highlightEditor"));
        await env.SelectAsync();
        await env.Page.Locator(".highlightEditor").WaitForAsync();
        await env.ClickAsync("highlight");
        await env.WaitAsync("select", i => i.On);
        Assert.Equal(1, await env.CountAsync(".highlightEditor"));
    }

    [Trait("Req", "F29")]
    [Theory(Timeout = 180_000)] // E-F29-04: Comment on the text selected before the click, or after it
    [InlineData(true)]
    [InlineData(false)]
    public async Task E_F29_04_comment_asks_for_the_text_of_the_comment(bool selectedFirst)
    {
        await using var env = await RibbonEnv.OpenAsync();
        if (selectedFirst) await env.SelectAsync();
        await env.ClickAsync("comment");
        if (!selectedFirst)
        {
            await env.WaitAsync("comment", i => i.On);
            await env.SelectAsync();
        }
        await TypeCommentAsync(env);
        Assert.Equal(1, await env.CountAsync(".highlightEditor"));
        await env.SaveAsync();
        var highlight = Assert.Single(Qpdf.Annotations(env.Doc, "Highlight"));
        Assert.Equal(Comment, Qpdf.Text(highlight, "/Contents"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-05: the options of a tool: chosen in the ribbon, used by the next text, kept as its defaults (F11)
    public async Task E_F29_05_the_colour_and_size_of_the_ribbon_are_those_of_the_text()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("text");
        await env.WaitAsync("colour2", i => i.Shown);
        await env.ClickAsync("colour2");
        await env.App.CommandAsync("ribbonOption", new { id = "textSize", value = "20" });
        await env.WaitAsync("colour2", i => i.On);
        await env.Page.WaitForFunctionAsync("() => !!document.querySelector('#viewer .page[data-page-number=\"1\"] .annotationEditorLayer:not(.disabled)')");
        var b = (await env.Page.Locator("#viewer .page[data-page-number='1']").BoundingBoxAsync())!;
        await env.Page.Mouse.ClickAsync(b.X + 150, b.Y + 300);
        await env.Page.WaitForFunctionAsync("() => document.activeElement?.isContentEditable === true");
        await env.Page.EvaluateAsync("() => new Promise(r => setTimeout(() => setTimeout(r, 0), 0))");
        await env.Page.Keyboard.TypeAsync("Seen");
        await env.SaveAsync();
        var text = Assert.Single(Qpdf.Annotations(env.Doc, "FreeText"));
        Assert.Equal("Seen", Qpdf.Text(text, "/Contents"));
        var appearance = Qpdf.Text(text, "/DA")!.Split(' ');
        Assert.Equal("20", appearance[Array.IndexOf(appearance, "Tf") - 1]);
        var rgb = Array.IndexOf(appearance, "rg");
        AssertColor(s_red, [.. appearance[(rgb - 3)..rgb].Select(n => double.Parse(n, CultureInfo.InvariantCulture))]);
        await env.App.CommandAsync("closeWindow");
        Assert.True(env.App.Process.WaitForExit(20_000));
        var preferences = S9.Settings(env.Root)!["preferences"]!;
        Assert.Equal(("#c62828", 20), ((string?)preferences["freeTextColor"], (int)preferences["freeTextSize"]!));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-06
    public async Task E_F29_06_the_pen_draws_with_the_colour_thickness_and_opacity_of_the_ribbon()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("draw", "comment");
        await env.WaitAsync("colour2", i => i.Shown);
        await env.ClickAsync("colour2");
        await env.App.CommandAsync("ribbonOption", new { id = "inkThickness", value = "6" });
        await env.App.CommandAsync("ribbonOption", new { id = "inkOpacity", value = "50" });
        await env.Page.WaitForFunctionAsync("() => !!document.querySelector('#viewer .page[data-page-number=\"1\"] .annotationEditorLayer.inkEditing')");
        var b = (await env.Page.Locator("#viewer .page[data-page-number='1']").BoundingBoxAsync())!;
        await env.Page.Mouse.MoveAsync(b.X + 100, b.Y + 300);
        await env.Page.Mouse.DownAsync();
        await env.Page.Mouse.MoveAsync(b.X + 220, b.Y + 340, new() { Steps = 8 });
        await env.Page.Mouse.UpAsync();
        await env.ClickAsync("select", "home");
        await env.SaveAsync();
        var ink = Assert.Single(Qpdf.Annotations(env.Doc, "Ink"));
        AssertColor(s_red, Numbers(ink, "/C"));
        Assert.Equal(6, ink.GetProperty("/BS").GetProperty("/W").GetDouble(), 0.1);
        Assert.Equal(0.5, ink.GetProperty("/CA").GetDouble(), 0.02);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-07: the browser lets a page open a file picker only after a click of the user: the ribbon's counts as one
    public async Task E_F29_07_image_opens_the_picker_and_puts_the_picture_on_the_page()
    {
        await using var env = await RibbonEnv.OpenAsync();
        var png = Path.Combine(env.Files.Dir, "stamp.png");
        using (var picture = new System.Drawing.Bitmap(40, 20)) picture.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        await ForgetClicksAsync();
        var chooser = await env.Page.RunAndWaitForFileChooserAsync(() => env.ClickAsync("image"), new() { Timeout = 15_000 });
        await chooser.SetFilesAsync(png);
        await env.Page.Locator(".stampEditor canvas").WaitForAsync();
        await env.SaveAsync();
        Assert.Single(Qpdf.Annotations(env.Doc, "Stamp"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-08: a text being typed is neither closed nor lost by a click on the ribbon (F4, F5)
    public async Task E_F29_08_a_text_being_typed_survives_the_ribbon_and_is_saved()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await Edit.FreeTextAsync(env.Page, "Half a sen", commit: false);
        foreach (var tab in new[] { "comment", "view", "home" }) await env.TabAsync(tab);
        await env.Page.Keyboard.TypeAsync("tence");
        await env.SaveAsync();
        Assert.Equal("Half a sentence", Qpdf.Text(Assert.Single(Qpdf.Annotations(env.Doc, "FreeText")), "/Contents"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-09
    public async Task E_F29_09_undo_and_redo_follow_what_can_be_undone()
    {
        await using var env = await RibbonEnv.OpenAsync();
        Assert.False((await env.WaitAsync("undo", _ => true)).Enabled);
        await env.SelectAsync();
        await env.ClickAsync("highlight");
        await env.Page.Locator(".highlightEditor").WaitForAsync();
        await env.ClickAsync("undo");
        await env.Page.Locator(".highlightEditor").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await env.ClickAsync("redo");
        await env.Page.Locator(".highlightEditor").WaitForAsync();
    }

    // Chromium takes each evaluation by Playwright for a click of the user, good for 5 s: without this wait, a command would be allowed whatever it does.
    static Task ForgetClicksAsync() => Task.Delay(5500, TestContext.Current.CancellationToken);

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-28: the colour chosen in one document is the one of the next document too, loaded before the choice
    public async Task E_F29_28_the_options_of_a_tool_are_those_of_every_tab()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf", more: "simple-text.pdf");
        await env.App.CommandAsync("activateTab", new { index = 1 });
        await env.WaitAsync("highlight", i => i.Enabled);
        await env.App.CommandAsync("activateTab", new { index = 0 });
        await env.ClickAsync("highlight");
        await env.WaitAsync("colour3", i => i.Shown);
        await env.ClickAsync("colour3");
        await env.WaitAsync("colour3", i => i.On);
        await env.App.CommandAsync("activateTab", new { index = 1 });
        await env.WaitAsync("highlight", i => i is { Enabled: true, On: false });
        await env.ClickAsync("highlight");
        await env.WaitAsync("colour3", i => i.On);
        var second = await env.App.GetPageByOriginAsync(S9.Tab(await env.App.GetStateAsync(), 1).GetProperty("origin").GetString()!);
        await second.WaitForFunctionAsync("() => document.getElementById('editorHighlightButton').classList.contains('toggled')");
        var b = (await second.Locator("#viewer .textLayer span").First.BoundingBoxAsync())!;
        await second.Mouse.MoveAsync(b.X + 2, b.Y + b.Height / 2);
        await second.Mouse.DownAsync();
        await second.Mouse.MoveAsync(b.X + b.Width - 2, b.Y + b.Height / 2, new() { Steps = 6 });
        await second.Mouse.UpAsync();
        await second.Locator(".highlightEditor").WaitForAsync();
        Assert.Equal("#80ebff", (await second.EvaluateAsync<string>("() => [...PDFViewerApplication.pdfDocument.annotationStorage].map(([, e]) => e.color).find(c => c)")).ToLowerInvariant());
    }

    // ---- Pages ----

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-29: the page shown is copied although nothing stays ticked, and pasted after another one
    public async Task E_F29_29_copy_and_paste_a_page()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 2");
        await env.App.WaitForStateAsync(s => LastPage(s) == 2, "page 2");
        await env.ClickAsync("copy", "pages");
        await env.WaitAsync("paste", i => i.Enabled);
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 3");
        await env.ClickAsync("paste");
        await env.WaitAsync("paste", i => !i.Enabled);
        var order = await env.Page.EvaluateAsync<int[]>("() => Array.from(PDFViewerApplication.pdfDocument.pagesMapper.getMapping())");
        Assert.Equal([1, 2, 3, 2], order);
        Assert.Equal(0, await env.CountAsync("#thumbnailsView input:checked"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 240_000)] // E-F29-30: each feature of the window starts from its button, and asks what it always asks
    public async Task E_F29_30_the_features_of_the_window_start_from_the_ribbon()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        foreach (var (id, tab, prompt) in new[] { ("combine", "pages", "combineFiles"), ("password", "protect", "password"), ("flatten", "protect", "saveFile"), ("insert", "pages", "openFile") })
        {
            await env.ClickAsync(id, tab);
            await env.App.WaitForStateAsync(s => S9.Prompts(s, prompt) == 1, $"{id} asks ({prompt})");
            await env.App.WaitForStateAsync(s => !S9.Tab(s).GetProperty("pagesBusy").GetBoolean(), "free again");
        }
        await env.ClickAsync("ocr", "edit");
        // Pages that have a text: it says so; a PC without the text recognition of Windows says that instead.
        await env.App.WaitForStateAsync(s => s.GetProperty("prompts").EnumerateArray().Any(p => p.GetProperty("kind").GetString()!.StartsWith("ocr", StringComparison.Ordinal)), "the text recognition answers");
        await env.App.AnswerNextPromptAsync("Cancel");
        await env.App.CommandAsync("ribbon", new { id = "open" });
        await env.App.WaitForStateAsync(s => S9.Prompts(s, "openFile") == 2, "open asks");
    }

    static async Task<PdfFactsPages> SavePagesAsync(RibbonEnv env)
    {
        await env.App.WaitForStateAsync(s => S9.Tab(s).GetProperty("dirty").GetBoolean(), "modified");
        await env.App.CommandAsync("save");
        await Edit.WaitSavedAsync(env.App);
        await env.App.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.Tab(x).GetProperty("state").GetString() == "Ready", "saved and loaded");
        var after = PagesFacts(env.Doc);
        return after;
    }

    sealed record PdfFactsPages(string[] Markers, int[] Rotate);

    static PdfFactsPages PagesFacts(string path)
    {
        var facts = VersoPdf.Facts.PdfFacts.Of(path);
        return new PdfFactsPages(PagesAssert.Markers(facts), [.. facts.Rotate]);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-10: opening Pages shows the panel; with nothing ticked the page shown is meant, and said
    public async Task E_F29_10_the_page_commands_act_on_the_page_shown_when_none_is_ticked()
    {
        await using var env = await RibbonEnv.OpenAsync("pages-plain.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.TabAsync("pages");
        await env.Page.Locator("#thumbnailsView").WaitForAsync(new() { State = WaitForSelectorState.Visible });
        // The panel has finished sliding: at the end of the slide pdf.js zooms to the new width and goes back to the page it last recorded.
        await env.Page.Locator("#outerContainer.viewsManagerOpen:not(.viewsManagerMoving)").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 3");
        await env.App.WaitForStateAsync(s => Text(s, "pages").Contains("Page 3", StringComparison.Ordinal), "acts on page 3");
        await env.ClickAsync("turnRight");
        await env.App.WaitForStateAsync(s => S9.Tab(s).GetProperty("workingCopy").GetBoolean() && S9.Tab(s).GetProperty("state").GetString() == "Ready", "turned");
        var rotate = (await SavePagesAsync(env)).Rotate;
        Assert.Equal([0, 90, 90, 0, 0], rotate);
    }

    static string Text(JsonElement state, string id) =>
        RibbonEnv.Ribbon(state).GetProperty("items").EnumerateArray().FirstOrDefault(i => i.GetProperty("id").GetString() == id) is { ValueKind: JsonValueKind.Object } i ? i.GetProperty("text").GetString()! : "";

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-11: the pages ticked in the panel, and none left ticked by a command on the page shown
    public async Task E_F29_11_the_page_commands_act_on_the_pages_ticked()
    {
        await using var env = await RibbonEnv.OpenAsync("pages-plain.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.TabAsync("pages");
        await env.Page.Locator("#thumbnailsView").WaitForAsync(new() { State = WaitForSelectorState.Visible });
        foreach (var n in new[] { 2, 4 })
            await env.Page.EvaluateAsync("n => document.querySelector(`#thumbnailsView .thumbnail[page-number=\"${n}\"] > input`).click()", n);
        await env.App.WaitForStateAsync(s => Text(s, "pages").Contains("2 ticked pages", StringComparison.Ordinal), "acts on two pages");
        await env.ClickAsync("delete");
        await env.App.WaitForStateAsync(s => S9.Tab(s).GetProperty("pagesAltered").GetBoolean(), "deleted");
        // Nothing is ticked any more: the page shown, the first one. Cut, and pasted after the last one.
        await env.App.WaitForStateAsync(s => Text(s, "pages").Contains("Page 1", StringComparison.Ordinal), "acts on page 1");
        await env.ClickAsync("cut");
        await env.WaitAsync("paste", i => i.Enabled);
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 2");
        await env.ClickAsync("paste");
        await env.WaitAsync("paste", i => !i.Enabled);
        Assert.Equal(0, await env.CountAsync("#thumbnailsView input:checked"));
        var markers = (await SavePagesAsync(env)).Markers;
        Assert.Equal(["MARKER-P3", "MARKER-P5", "MARKER-P1"], markers);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-12: extract the page shown: a new file, this document unchanged and nothing ticked
    public async Task E_F29_12_extract_saves_the_page_shown_as_a_new_file()
    {
        await using var env = await RibbonEnv.OpenAsync("pages-plain.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 4");
        var target = Path.Combine(env.Files.Dir, "one.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.ClickAsync("extract", "pages");
        await env.App.WaitForStateAsync(_ => File.Exists(target), "extracted");
        await env.App.WaitForStateAsync(s => !S9.Tab(s).GetProperty("pagesBusy").GetBoolean(), "free");
        Assert.Equal(["MARKER-P4"], PagesFacts(target).Markers);
        Assert.Equal(0, await env.CountAsync("#thumbnailsView input:checked"));
        Assert.False(S9.Tab(await env.App.GetStateAsync()).GetProperty("dirty").GetBoolean());
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-13: refused now (a highlight not saved): dimmed, and the click says why, as in the panel (F21)
    public async Task E_F29_13_a_command_refused_is_dimmed_and_says_why()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf");
        Assert.NotEmpty(await env.SelectAsync());
        await env.ClickAsync("highlight");
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        await env.TabAsync("pages");
        Assert.True((await env.WaitAsync("delete", i => i.Dimmed)).Enabled);
        await env.ClickAsync("delete");
        await env.App.WaitForStateAsync(s => S9.Banner(s) == "pagesLocked", "the reason");
        Assert.False(S9.Tab(await env.App.GetStateAsync()).GetProperty("pagesAltered").GetBoolean());
        Assert.Equal(0, await env.CountAsync("#thumbnailsView input:checked"));
    }

    // ---- Edit text, sign, redact ----

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-14: the mode of F24 is shown; another tool applies the text being edited first. The annotation tools wait for the save
    public async Task E_F29_14_edit_text_is_shown_and_another_tool_applies_it()
    {
        await using var env = await RibbonEnv.OpenAsync(document: TextPdf.Build());
        await env.ClickAsync("edit");
        await env.WaitAsync("edit", i => i.On);
        Assert.Equal("edit", Tool(await env.App.GetStateAsync()));
        await env.Page.Locator("#viewer .page[data-page-number='1'] .textLayer span", new() { HasText = "The fee is" }).First.ClickAsync(new() { Force = true });
        await env.App.WaitForStateAsync(s => S9.Tab(s).GetProperty("textEditing").GetBoolean(), "editing");
        await env.Page.Keyboard.PressAsync("Control+End");
        await env.Page.Keyboard.TypeAsync(" Always");
        await env.ClickAsync("hand");
        await env.WaitAsync("hand", i => i.On);
        Assert.Equal("hand", Tool(await env.App.GetStateAsync()));
        Assert.False(S9.Tab(await env.App.GetStateAsync()).GetProperty("textMode").GetBoolean());
        await env.WaitAsync("highlight", i => i.Dimmed);
        await env.SaveAsync();
        await env.WaitAsync("highlight", i => i is { Dimmed: false, Enabled: true });
        Assert.Contains("Always", TextPdf.Text(env.Doc), StringComparison.Ordinal);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-34: Edit text turns the annotation tool off: it alone is shown on, and the tool is still off after it (F24)
    public async Task E_F29_34_edit_text_turns_the_annotation_tool_off()
    {
        await using var env = await RibbonEnv.OpenAsync(document: TextPdf.Build());
        await env.ClickAsync("text");
        await env.WaitAsync("text", i => i.On);
        await env.ClickAsync("edit");
        await env.WaitAsync("edit", i => i.On);
        await env.WaitAsync("text", i => !i.On);
        Assert.Equal("edit", Tool(await env.App.GetStateAsync()));
        await env.ClickAsync("edit");
        await env.WaitAsync("edit", i => !i.On);
        await env.WaitAsync("select", i => i.On);
        Assert.Equal("select", Tool(await env.App.GetStateAsync()));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-15
    public async Task E_F29_15_sign_puts_the_signature_on_the_page()
    {
        await using var env = await RibbonEnv.OpenAsync();
        var png = Path.Combine(env.Files.Dir, "signature.png");
        using (var picture = new System.Drawing.Bitmap(120, 40)) picture.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        await env.App.AnswerNextPromptAsync(png);
        await env.App.CommandAsync("addSignature");
        await env.App.WaitForStateAsync(s => s.GetProperty("signatures").GetArrayLength() == 1, "signature listed");
        await env.ClickAsync("sign", "protect");
        await env.Page.Locator(".stampEditor canvas").WaitForAsync();
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 240_000)] // E-F29-16: its tab comes with the marking and goes with it; no banner says it twice
    public async Task E_F29_16_redact_has_its_tab_while_areas_are_marked()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("redact", "protect");
        var s = await env.App.WaitForStateAsync(x => RibbonEnv.Ribbon(x).GetProperty("tab").GetString() == "redact", "the tab of the marking");
        Assert.True(S9.Tab(s).GetProperty("redactMode").GetBoolean());
        Assert.Equal(0, S9.Tab(s).GetProperty("bannerButtons").GetArrayLength());
        Assert.False((await env.WaitAsync("redactSave", _ => true)).Enabled);
        Assert.Contains("Drag over what must go", Text(s, "redact"), StringComparison.Ordinal);
        Assert.Contains("redact", RibbonEnv.Ribbon(s).GetProperty("tabs").EnumerateArray().Select(t => t.GetString()));
        await RedactionTests.DragAsync(env.Page, 1, 60, 60, 400, 140);
        await env.App.WaitForStateAsync(x => Text(x, "redact").Contains("1 area marked", StringComparison.Ordinal), "one area");

        var target = Path.Combine(env.Files.Dir, "a (redacted).pdf");
        await env.App.AnswerNextPromptAsync("SaveCopy");
        await env.App.AnswerNextPromptAsync(target);
        await env.ClickAsync("redactSave");
        s = await env.App.WaitForStateAsync(x => S9.TabCount(x) == 2 && S9.TabState(x, 1) == "Ready", "the copy", 60_000);
        Assert.Equal("protect", RibbonEnv.Ribbon(s).GetProperty("tab").GetString());
        Assert.DoesNotContain("redact", RibbonEnv.Ribbon(s).GetProperty("tabs").EnumerateArray().Select(t => t.GetString()));
        Assert.DoesNotContain("fixture", TextPdf.Text(target), StringComparison.Ordinal);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-17
    public async Task E_F29_17_stop_leaves_the_marking_and_the_tools_come_back()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("redact", "protect");
        await env.WaitAsync("redactStop", i => i.Shown);
        await env.TabAsync("home");
        Assert.False((await env.WaitAsync("highlight", _ => true)).Enabled); // it would not work while marking
        await env.ClickAsync("redactStop", "redact");
        await env.App.WaitForStateAsync(s => !S9.Tab(s).GetProperty("redactMode").GetBoolean() && RibbonEnv.Ribbon(s).GetProperty("tabs").GetArrayLength() == 6, "stopped");
        await env.TabAsync("home");
        await env.WaitAsync("highlight", i => i.Enabled);
    }

    // ---- View, page, zoom ----

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-18: the view chosen in the ribbon is a preference like one chosen in pdf.js (F11)
    public async Task E_F29_18_the_view_is_shown_changed_and_remembered()
    {
        await using var env = await RibbonEnv.OpenAsync("pages-plain.pdf");
        await env.ClickAsync("single", "view");
        await env.WaitAsync("single", i => i.On);
        Assert.False((await env.WaitAsync("continuous", _ => true)).On);
        await env.ClickAsync("twoPages");
        await env.WaitAsync("twoPages", i => i.On);
        await env.ClickAsync("fitPage");
        await env.WaitAsync("fitPage", i => i.On);
        await env.ClickAsync("pages");
        await env.WaitAsync("pages", i => i.On);
        Assert.Equal((3, 1), await Modes(env));
        await env.App.CommandAsync("closeWindow");
        Assert.True(env.App.Process.WaitForExit(20_000));
        var preferences = S9.Settings(env.Root)!["preferences"]!;
        Assert.Equal((3, 1, 1, "page-fit"), ((int)preferences["scrollMode"]!, (int)preferences["spreadMode"]!, (int)preferences["sidebarView"]!, (string?)preferences["defaultZoom"]));
    }

    static async Task<(int, int)> Modes(RibbonEnv env)
    {
        var m = await env.Page.EvaluateAsync<int[]>("() => [PDFViewerApplication.pdfViewer.scrollMode, PDFViewerApplication.pdfViewer.spreadMode]");
        return (m[0], m[1]);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-19
    public async Task E_F29_19_the_bottom_bar_follows_the_page_the_zoom_and_the_changes()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf");
        JsonElement Status(JsonElement s) => RibbonEnv.Ribbon(s).GetProperty("status");
        Assert.Equal("of 3", Status(await env.App.GetStateAsync()).GetProperty("pageCount").GetString());
        await env.App.CommandAsync("ribbon", new { id = "lastPage" });
        await env.App.WaitForStateAsync(s => LastPage(s) == 3, "last page");
        await env.WaitAsync("nextPage", i => !i.Enabled);
        await env.ClickAsync("previousPage");
        await env.App.WaitForStateAsync(s => LastPage(s) == 2, "page before");
        await env.Page.EvaluateAsync("PDFViewerApplication.pdfViewer.currentScaleValue = '0.5'");
        await env.App.WaitForStateAsync(s => Status(s).GetProperty("zoomPercent").GetString() == "50 %", "50 %");
        await env.App.CommandAsync("ribbon", new { id = "zoomIn" });
        await env.App.WaitForStateAsync(s => Status(s).GetProperty("zoomPercent").GetString() is "55 %" or "60 %", "larger");
        Assert.Equal("", Status(await env.App.GetStateAsync()).GetProperty("message").GetString());
        await env.App.CommandAsync("ribbon", new { id = "firstPage" });
        await env.SelectAsync();
        await env.ClickAsync("highlight");
        await env.App.WaitForStateAsync(s => Status(s).GetProperty("message").GetString() == "Not saved yet", "not saved");
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-20: the ribbon shows the document in front
    public async Task E_F29_20_the_ribbon_follows_the_tab_shown()
    {
        await using var env = await RibbonEnv.OpenAsync("simple-text.pdf", more: "pages-plain.pdf");
        await env.ClickAsync("draw");
        await env.WaitAsync("draw", i => i.On);
        await env.App.CommandAsync("activateTab", new { index = 1 });
        await env.WaitAsync("draw", i => i is { On: false, Enabled: true });
        await env.App.WaitForStateAsync(s => RibbonEnv.Ribbon(s).GetProperty("status").GetProperty("pageCount").GetString() == "of 5", "five pages");
        await env.App.CommandAsync("activateTab", new { index = 0 });
        await env.WaitAsync("draw", i => i.On);
        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(s => S9.TabCount(s) == 1, "the first closed"); // a second close while the first one waits for the page is ignored (F5)
        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(s => S9.TabCount(s) == 0, "closed");
        Assert.True((await env.WaitAsync("open", _ => true)).Enabled);
        Assert.False((await env.WaitAsync("draw", _ => true)).Enabled);
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-21: pdf.js's windows that the ribbon opens, where they can be seen
    public async Task E_F29_21_find_and_properties_open_in_the_page()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await env.ClickAsync("find");
        var bar = env.Page.Locator("#findInput");
        await bar.WaitForAsync(new() { State = WaitForSelectorState.Visible });
        await env.Page.WaitForFunctionAsync("() => document.activeElement?.id === 'findInput'");
        var inside = await env.Page.EvaluateAsync<bool>("() => { const b = document.getElementById('findbar').getBoundingClientRect(); return b.top >= 0 && b.right <= innerWidth && b.height >= 30 && document.elementFromPoint(b.left + 20, b.top + 20)?.closest('#findbar') !== null; }");
        Assert.True(inside);
        await env.Page.Keyboard.TypeAsync("fixture");
        await env.Page.Locator(".textLayer .highlight").First.WaitForAsync();
        await env.App.CommandAsync("ribbon", new { id = "properties" });
        await env.Page.Locator("#documentPropertiesDialog").WaitForAsync(new() { State = WaitForSelectorState.Visible });
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-22: full, one line, tabs only; every command stays within reach, and the choice is remembered
    public async Task E_F29_22_the_size_of_the_ribbon()
    {
        await using var env = await RibbonEnv.OpenAsync();
        var heights = new List<int>();
        foreach (var size in new[] { "Full", "Line", "Tabs" })
        {
            await env.App.CommandAsync("ribbonSize", new { size });
            var s = await env.App.GetStateAsync();
            heights.Add(RibbonEnv.Ribbon(s).GetProperty("height").GetInt32());
            Assert.Equal(size != "Tabs", RibbonEnv.Ribbon(s).GetProperty("groupsShown").GetBoolean());
            if (size == "Tabs") continue;
            Assert.Equal(size == "Line", RibbonEnv.Ribbon(s).GetProperty("oneLine").GetBoolean());
            Assert.All(new[] { "open", "highlight", "edit", "sign" }, id => Assert.True(RibbonEnv.Find(s, id)!.Value.Shown));
        }
        Assert.True(heights[0] > heights[1] && heights[1] > heights[2], string.Join(' ', heights));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-23: the ribbon is the only bar: no command leads to another one, and Ctrl+F1 is its size, whatever the settings held
    public async Task E_F29_23_no_command_leads_to_another_bar()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => env.App.CommandAsync("ribbon", new { id = "classic" }));
        await env.App.CommandAsync("shortcut", new { keys = "Control, F1" });
        var s = await env.App.GetStateAsync();
        Assert.NotEqual(JsonValueKind.Null, RibbonEnv.Ribbon(s).ValueKind);
        Assert.Equal(0, S9.Prompts(s, "barChosen"));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-24: keys: the size, a tab
    public async Task E_F29_24_the_keys_of_the_ribbon()
    {
        await using var env = await RibbonEnv.OpenAsync();
        var line = RibbonEnv.Ribbon(await env.App.GetStateAsync()).GetProperty("oneLine").GetBoolean();
        await env.App.CommandAsync("shortcut", new { keys = "Control, F1" });
        await env.App.WaitForStateAsync(s => RibbonEnv.Ribbon(s).GetProperty("oneLine").GetBoolean() != line, "size changed");
        await env.App.CommandAsync("shortcut", new { keys = "Alt, P" });
        await env.App.WaitForStateAsync(s => RibbonEnv.Ribbon(s).GetProperty("tab").GetString() == "pages", "tab shown");
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-33: the recent files are cleared from the File menu, and the tool search finds it; nothing to clear: it cannot be chosen
    public async Task E_F29_33_the_list_of_recent_files_can_be_cleared()
    {
        await using var env = await RibbonEnv.OpenAsync();
        Assert.Equal(1, (await env.App.GetStateAsync()).GetProperty("recentFiles").GetArrayLength());
        await env.App.CommandAsync("ribbon", new { id = "clearRecent" });
        await env.App.WaitForStateAsync(s => s.GetProperty("recentFiles").GetArrayLength() == 0, "cleared");
        await Assert.ThrowsAnyAsync<Exception>(() => env.App.CommandAsync("ribbon", new { id = "clearRecent" }));
        Assert.True(File.Exists(env.Doc));
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 120_000, DisableParallelization = true)] // E-F29-32: the same with real keys and the focus in the page: needs the foreground, so only with VERSOPDF_E2E_VISIBLE=1
    public async Task E_F29_32_real_keys_reach_the_ribbon_from_the_page()
    {
        if (!AppHost.Visible) Assert.Skip("set VERSOPDF_E2E_VISIBLE=1: real keys need a foreground window");
        await using var env = await RibbonEnv.OpenAsync();
        if (!NativeInput.Focus(env.App.Process)) Assert.Skip("cannot take the foreground");
        await env.Page.Locator(".page").First.ClickAsync();
        var line = RibbonEnv.Ribbon(await env.App.GetStateAsync()).GetProperty("oneLine").GetBoolean();
        Assert.True(NativeInput.Key(env.App.Process, 0x70, ctrl: true)); // Ctrl+F1
        await env.App.WaitForStateAsync(s => RibbonEnv.Ribbon(s).GetProperty("oneLine").GetBoolean() != line, "size changed");
        Assert.True(NativeInput.Key(env.App.Process, 0x70, ctrl: true));
        await env.App.WaitForStateAsync(s => RibbonEnv.Ribbon(s).GetProperty("oneLine").GetBoolean() == line, "size back");
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-26: the page asks for full screen with a click of the user behind it (else it is refused), and the window gives it its bars
    public async Task E_F29_26_present_asks_for_the_whole_screen_and_the_bars_make_way()
    {
        await using var env = await RibbonEnv.OpenAsync("three-pages.pdf");
        await env.Page.EvaluateAsync("() => { Element.prototype.requestFullscreen = function () { window.asked = this.id + ' ' + navigator.userActivation.isActive; return Promise.reject(new TypeError('test')); }; }");
        await ForgetClicksAsync();
        await env.ClickAsync("present", "view");
        await env.Page.WaitForFunctionAsync("() => window.asked");
        Assert.Equal("viewerContainer true", await env.Page.EvaluateAsync<string>("() => window.asked"));
        var before = RibbonEnv.Ribbon(await env.App.GetStateAsync());
        await env.App.CommandAsync("fullScreen", new { on = true });
        var height = await env.Page.EvaluateAsync<int>("() => innerHeight");
        Assert.True(RibbonEnv.Ribbon(await env.App.GetStateAsync()).GetProperty("fullScreen").GetBoolean());
        await env.App.CommandAsync("fullScreen", new { on = false });
        await env.Page.WaitForFunctionAsync("h => innerHeight < h", height);
        var after = RibbonEnv.Ribbon(await env.App.GetStateAsync());
        Assert.False(after.GetProperty("fullScreen").GetBoolean());
        Assert.Equal(before.GetProperty("height").GetInt32(), after.GetProperty("height").GetInt32());
    }

    [Trait("Req", "F29")]
    [Theory(Timeout = 180_000)] // E-F29-31: whatever ends the presentation, the window gets its bars back
    [InlineData("close")]
    [InlineData("switch")]
    [InlineData("reload")]
    [InlineData("crash")]
    public async Task E_F29_31_the_bars_never_stay_away_without_a_presentation(string end)
    {
        await using var env = await RibbonEnv.OpenAsync("pages-plain.pdf", more: "simple-text.pdf");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.App.CommandAsync("fullScreen", new { on = true });
        Assert.True(RibbonEnv.Ribbon(await env.App.GetStateAsync()).GetProperty("fullScreen").GetBoolean());
        switch (end)
        {
            case "close":
                await env.App.CommandAsync("closeTab");
                break;
            case "switch":
                await env.App.CommandAsync("shortcut", new { keys = "Control, PageDown" });
                break;
            case "reload":
                await env.App.CommandAsync("ribbon", new { id = "turnRight" });
                break;
            default:
                await CrashAsync(env.Page);
                break;
        }
        await env.App.WaitForStateAsync(s => !RibbonEnv.Ribbon(s).GetProperty("fullScreen").GetBoolean() && RibbonEnv.Ribbon(s).GetProperty("groupsShown").GetBoolean(), "the bars are back");
    }

    static async Task CrashAsync(IPage page)
    {
        var cdp = await page.Context.NewCDPSessionAsync(page);
        try
        {
            await cdp.SendAsync("Page.crash").WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException)
        {
            // The page is gone: that is the point.
        }
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 180_000)] // E-F29-27: the menus open in full, with what can be done now
    public async Task E_F29_27_the_menus_of_the_ribbon()
    {
        await using var env = await RibbonEnv.OpenAsync();
        async Task<List<(string Id, bool Enabled)>> MenuAsync(string id)
        {
            var menu = (await env.App.CallAsync(JsonSerializer.Serialize(new { v = 1, cmd = "inspectRibbonMenu", id }))).GetProperty("menu");
            Assert.True(menu.GetProperty("visible").GetBoolean());
            Assert.InRange(menu.GetProperty("emptyBelow").GetInt32(), 0, 12); // on a screen with another scaling than the first one too
            Assert.All(menu.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("inside").GetBoolean(), i.ToString()));
            return [.. menu.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("id").GetString() ?? "", i.GetProperty("enabled").GetBoolean()))];
        }
        var file = await MenuAsync("file");
        Assert.Equal(["open", "reload", "save", "saveAs", "flatten", "print", "properties", "closeTab", "restoreSession", "register", "unregister", "about", "exit", "recent:0", "clearRecent"], file.Select(i => i.Id));
        Assert.False(file.Single(i => i.Id == "save").Enabled); // nothing to save
        Assert.All(file.Where(i => i.Id != "save"), i => Assert.True(i.Enabled, i.Id));
        Assert.Equal(["create", "add", "manage"], (await MenuAsync("sign")).Select(i => i.Id));
    }

    [Trait("Req", "F29")]
    [Trait("Req", "F2")]
    [Fact(Timeout = 180_000)] // E-F29-25: what the ribbon does for a command that needs a click of the user does not stop Chromium from reporting a hung page (F2)
    public async Task E_F29_25_a_page_that_hangs_after_the_picker_is_still_reported()
    {
        await using var env = await RibbonEnv.OpenAsync();
        await ForgetClicksAsync();
        _ = await env.Page.RunAndWaitForFileChooserAsync(() => env.ClickAsync("image"), new() { Timeout = 15_000 });
        await env.ClickAsync("select");
        await HungPage.HangAsync(env.App, env.Page);
        await HungPage.PokeUntilAsync(env.App, s => S9.Banner(s) == "unresponsive", "the banner of a hung page");
    }

    [Trait("Req", "F29")]
    [Fact(Timeout = 240_000)] // E-PJ-25: usage no. 32: what ribbon.js needs of pdf.js
    public async Task E_PJ_25_the_parts_of_pdfjs_that_the_ribbon_uses()
    {
        await using var env = await RibbonEnv.OpenAsync("outlines.pdf");
        var missing = await env.Page.EvaluateAsync<string[]>("""
            () => {
              const app = PDFViewerApplication, missing = [];
              for (const id of ["toolbarContainer", "secondaryToolbar", "findbar", "editorHighlightButton", "editorFreeTextButton", "editorInkButton", "editorStampButton", "printButton",
                "documentProperties", "viewsManagerAddFileButton", "viewsManagerStatusActionDelete", "viewsManagerStatusActionCut", "viewsManagerStatusActionCopy", "viewsManagerStatusActionExport",
                "viewsManagerStatusUndo", "viewsManagerStatusUndoButton", "outlinesViewMenu", "attachmentsViewMenu", "layersViewMenu"])
                if (!document.getElementById(id)) missing.push("#" + id);
              for (const [name, value] of Object.entries({
                "viewsManager.switchView": app.viewsManager?.switchView, "viewsManager.close": app.viewsManager?.close, "findBar.open": app.findBar?.open }))
                if (typeof value !== "function") missing.push(name);
              if (typeof app.viewsManager?.isOpen !== "boolean") missing.push("viewsManager.isOpen");
              if (app.pdfCursorTools?.activeTool !== 0) missing.push("pdfCursorTools.activeTool");
              if (typeof app.pdfViewer.currentScale !== "number" || typeof app.pdfViewer.currentScaleValue !== "string") missing.push("pdfViewer.currentScale");
              if (document.querySelectorAll(".editorParamsToolbar").length < 4) missing.push(".editorParamsToolbar");
              if (typeof window.versoRibbon !== "function") missing.push("versoRibbon");
              return missing;
            }
            """);
        Assert.Empty(missing);
        // The outline exists in this document, attachments do not.
        await env.TabAsync("view");
        Assert.True((await env.WaitAsync("outline", i => i.Enabled)).Enabled);
        Assert.False((await env.WaitAsync("attachments", _ => true)).Enabled);
        await env.ClickAsync("outline");
        await env.Page.Locator("#outlinesView").WaitForAsync(new() { State = WaitForSelectorState.Visible });
        await env.ClickAsync("hand", "home");
        await env.WaitAsync("hand", i => i.On);
        Assert.Equal(1, await env.Page.EvaluateAsync<int>("() => PDFViewerApplication.pdfCursorTools.activeTool"));
        await env.ClickAsync("viewRight", "view");
        await env.Page.WaitForFunctionAsync("() => PDFViewerApplication.pdfViewer.pagesRotation === 90");
    }
}
