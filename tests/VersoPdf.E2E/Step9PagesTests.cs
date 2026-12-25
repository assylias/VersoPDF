using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using VersoPdf.Facts;
using Xunit;

namespace VersoPdf.E2E;

// F21: organise pages in the thumbnail panel (E-F21-01..18). Test-mode contract: see Step9Helpers.cs.
// Rules under test (F21): FULL (move, delete, cut, paste, insert, select, export): no markup annotation and nothing unsaved; SELECT (select and
// export only): annotated document with nothing unsaved; NONE: analysis running or anything unsaved. While page changes are unsaved, the annotation tools,
// the form fields and the Sign button are unavailable. Saving, inserting and extracting are done by qpdf on the saved version of the document.
// The selection of an export is the checked pages in the displayed order (F21); these tests check pages in that order.
internal static class PagesAssert
{
    public static readonly string[] MarkupSubtypes =
    [
        "Text", "FreeText", "Line", "Square", "Circle", "Polygon", "PolyLine", "Highlight", "Underline", "Squiggly", "StrikeOut", "Caret", "Ink",
        "Stamp", "FileAttachment", "Sound", "Redact", "Projection",
    ];

    public static string[] Markers(PdfFacts f) => [.. f.PageTexts.Select(t => Regex.Match(t, @"MARKER-[PO]\d").Value)];

    // What the file must say after the gestures of scenario S1 (source pages 5,1,2,4,4) on pages-plain.pdf (E-F21-02, E-F21-10).
    public static void ScenarioS1Fidelity(PdfFacts after)
    {
        Assert.Equal(5, after.Pages);
        Assert.Equal(["MARKER-P5", "MARKER-P1", "MARKER-P2", "MARKER-P4", "MARKER-P4"], Markers(after));
        Assert.Contains(after.Fields, f => f is { Name: "name", Value: "Alice", Page: 3 });
        Assert.Contains(after.Fields, f => f is { Name: "agree", Page: 4 });
        Assert.Contains(after.Fields, f => f is { Name: "agree+1", Page: 5 });
        Assert.Equal(["A-3", "i", "ii", "A-2", "A-2"], after.Labels);
        Assert.Equal([0, 0, 90, 0, 0], after.Rotate);
        foreach (var key in new[] { "/OCProperties", "/Metadata", "/Lang" }) Assert.Contains(key, after.CatalogKeys);
        Assert.DoesNotContain("SECRET LAYER", after.PageTexts[1]);
        Assert.Equal(PdfFacts.Of(Paths.Fixture("pages-plain.pdf")).Id0, after.Id0);
        Assert.False(after.BytesContain("MARKER-P3"));
        Assert.Equal(0, after.CheckExitCode);
    }
}

public class PagesInterfaceE2ETests
{
    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F21-01
    public async Task E_F21_01_the_pdfjs_page_tools_are_active_themed_and_available_at_once_on_a_plain_document()
    {
        await using var env = await PagesEnv.OpenAsync();
        var page = env.Page;
        await page.EvaluateAsync("() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective)); }");
        Assert.Equal(new[] { true, true, false }, await page.EvaluateAsync<bool[]>(
            "() => ['enableSplitMerge', 'enableMerge', 'enableNewBadge'].map(o => PDFViewerApplicationOptions.get(o))"));
        Assert.Equal(5, await page.Locator("#thumbnailsView .thumbnail > input[type=checkbox]").CountAsync());
        Assert.True(await page.Locator("#viewsManagerAddFileButton").IsVisibleAsync());
        await S9.WaitToolsAsync(env.App, "full", "none", timeoutMs: 2000);                        // within 2 s of loaded

        await env.Panel.CheckAsync(2);
        Assert.Equal("rgb(224, 168, 92)", await env.Panel.ColorAsync("#thumbnailsView .thumbnail > input[type=checkbox]:checked", "accentColor"));   // Accent
        await env.Panel.CheckAsync(2);                                                           // unchecked again
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        Assert.Equal("rgb(43, 45, 49)", await env.Panel.ColorAsync("#viewsManagerStatusUndo", "backgroundColor"));        // MenuSurface, not the cyan tint
        Assert.Empty(await page.EvaluateAsync<string[]>("() => window.__csp"));
    }
}

public class PagesOrderE2ETests
{
    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-02
    public async Task E_F21_02_deleting_moving_and_copying_pages_marks_the_tab_modified_and_save_writes_the_order_with_qpdf()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DoScenarioS1Async();
        await Edit.WaitDirtyAsync(env.App, true);
        Assert.Equal("pagesUnsaved", S9.Banner(await env.App.GetStateAsync()));
        Assert.Equal(5, await env.Panel.ThumbCountAsync());
        await env.Page.WaitForFunctionAsync("() => PDFViewerApplication.page === 5", null, new() { Timeout = 10_000 });   // pdf.js goes to the pasted page by itself, a little later
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 2");
        var reloads = await env.ReloadsAsync();

        await env.App.CommandAsync("save");
        await Edit.WaitSavedAsync(env.App);
        await env.Panel.WaitReloadedAsync(env.App, 0, reloads);
        PagesAssert.ScenarioS1Fidelity(PdfFacts.Of(env.DocPath));
        var s = await env.App.GetStateAsync();
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());
        Assert.Equal("none", S9.Banner(s));
        Assert.Equal(5, await env.Panel.ThumbCountAsync());
        Assert.Null(await env.Panel.MappingAsync());                                             // the new file is the reference
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var current = 0;
        while (sw.Elapsed < TimeSpan.FromSeconds(10) && current != 2)
        {
            current = await env.Page.EvaluateAsync<int>("PDFViewerApplication.pdfViewer.currentPageNumber");
            if (current != 2) await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, current);                                                                // the current page is kept
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-10
    public async Task E_F21_10_an_owner_password_only_document_stays_encrypted_after_a_reorder()
    {
        await using var env = await PagesEnv.OpenAsync(transformDoc: doc =>
        {
            var plain = doc + ".plain";
            File.Move(doc, plain);
            PagesEnv.MakeVariant("--encrypt", "", "ownerpw", "256", "--modify=none", "--", plain, doc);
        });
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DoScenarioS1Async();
        await Edit.SaveCleanAsync(env.App);
        var after = PdfFacts.Of(env.DocPath);
        PagesAssert.ScenarioS1Fidelity(after);
        Assert.Contains("R = 6", after.Encryption);
        Assert.Equal(3, PdfFacts.Run(PdfFacts.QpdfExe, "--requires-password", env.DocPath).Code);   // restrictions only, no open password
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-14
    public async Task E_F21_14_flatten_with_changed_pages_writes_the_displayed_order_and_leaves_the_tab_modified()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        await Edit.WaitDirtyAsync(env.App, true);
        var target = env.Output("plain (flattened).pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.App.CommandAsync("flatten");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        var flat = PdfFacts.Of(target);
        Assert.Equal(["MARKER-P1", "MARKER-P2", "MARKER-P4", "MARKER-P5"], PagesAssert.Markers(flat));
        Assert.False(flat.BytesContain("MARKER-P3"));
        var tab = S9.Tab(await env.App.GetStateAsync());
        Assert.True(tab.GetProperty("dirty").GetBoolean());                                      // an export: the tab keeps its state
        Assert.Equal(env.DocPath, tab.GetProperty("path").GetString(), ignoreCase: true);
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-17
    public async Task E_F21_17_closing_a_tab_with_changed_pages_asks_and_saving_takes_the_pages_path()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        await Edit.WaitDirtyAsync(env.App, true);                                                // Dirty: Windows shutdown is held back (F5)

        await env.App.AnswerNextPromptAsync("Cancel");
        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(s => S9.Prompts(s, "confirmClose") == 1, "confirmClose asked");
        Assert.Equal(1, S9.TabCount(await env.App.GetStateAsync()));                              // cancelled: the tab stays

        await env.App.AnswerNextPromptAsync("Save");
        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(s => S9.TabCount(s) == 0, "tab closed after saving");
        var saved = PdfFacts.Of(env.DocPath);
        Assert.Equal(["MARKER-P1", "MARKER-P2", "MARKER-P4", "MARKER-P5"], PagesAssert.Markers(saved));
    }
}

// Document with markup annotations or unsaved work: which tools stay, which are refused, with the banner (F21).
public class PagesAvailabilityE2ETests
{
    // Every gesture that would change the pages: the mapping must stay empty, the host must not be asked for a file.
    static async Task TryEveryPageChangeAsync(PagesEnv env, int pageCount)
    {
        var p = env.Panel;
        await p.DragAsync(pageCount, 1, mustSucceed: false);
        await p.CheckAsync(2);                                                                   // allowed at SELECT
        await env.Page.Keyboard.PressAsync("Delete");
        foreach (var item in new[] { "viewsManagerStatusActionDelete", "viewsManagerStatusActionCut", "viewsManagerStatusActionCopy" })
            await p.ClickManageItemAsync(item);
        await env.Page.Locator("#viewsManagerAddFileButton").ClickAsync(new() { Force = true, Timeout = 10_000 });
        await p.AssertMappingUnchangedAsync();
        Assert.Equal(0, S9.Prompts(await env.App.GetStateAsync(), "openFile"));
    }

    static async Task AnnotatedDocumentAsync(string fixture, int[] pagesToCheck, string[] expectedMarkers, Action<PdfFacts> more)
    {
        await using var env = await PagesEnv.OpenAsync(fixture);
        await S9.WaitToolsAsync(env.App, "select", "annotated");
        var rejected = S9.Tab(await env.App.GetStateAsync()).GetProperty("rejectedMessages").GetInt32();
        await TryEveryPageChangeAsync(env, await env.Panel.ThumbCountAsync());
        var s = await env.App.GetStateAsync();
        Assert.Equal("pagesLocked", S9.Banner(s));
        Assert.Equal(rejected, S9.Tab(s).GetProperty("rejectedMessages").GetInt32());            // the messages were valid: nothing was refused by the bridge
        foreach (var n in await env.Panel.CheckedPositionsAsync()) await env.Panel.CheckAsync(n);   // uncheck what the loop above checked
        Assert.Empty(await env.Panel.CheckedPositionsAsync());

        foreach (var n in pagesToCheck) await env.Panel.CheckAsync(n);
        Assert.Equal(pagesToCheck, await env.Panel.CheckedPositionsAsync());
        var target = env.Output("extract.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        var extract = PdfFacts.Of(target);
        Assert.Equal(expectedMarkers, PagesAssert.Markers(extract));
        more(extract);
        s = await env.App.GetStateAsync();
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());                               // read-only for the document
        Assert.Equal(0, S9.Prompts(s, "saveAttachment"));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-03
    public async Task E_F21_03_an_annotated_document_cannot_be_reorganised_but_pages_can_be_selected_and_exported()
    {
        await AnnotatedDocumentAsync("pages-rich.pdf", [1, 3], ["MARKER-P1", "MARKER-P3"], extract =>
        {
            Assert.Contains(extract.Annotations, a => a is { Page: 2, Subtype: "Text" });
            Assert.Contains(extract.Annotations, a => a is { Page: 2, Subtype: "Popup" });
            Assert.Contains(extract.Annotations, a => a is { Page: 2, Subtype: "FreeText", Contents: "EXISTING-NOTE" });
        });
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-03: a Square without appearance counts too
    public async Task E_F21_03_a_square_without_appearance_makes_the_document_annotated()
    {
        await using var env = await PagesEnv.OpenAsync("annotated.pdf");
        await S9.WaitToolsAsync(env.App, "select", "annotated");
        await env.Panel.CheckAsync(1);
        var target = env.Output("extract.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(1, PdfFacts.Of(target).Pages);
        Assert.Contains(PdfFacts.Of(target).Annotations, a => a.Subtype == "Square");
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-03: a single hidden Highlight counts (the scan is about the document, not the drawing)
    public async Task E_F21_03_a_single_hidden_highlight_makes_the_document_annotated()
    {
        await AnnotatedDocumentAsync("pages-hidden-highlight.pdf", [1, 3], ["MARKER-P1", "MARKER-P3"],
            extract => Assert.Contains(extract.Annotations, a => a is { Page: 2, Subtype: "Highlight" }));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-04
    public async Task E_F21_04_an_unsaved_editor_blocks_every_page_tool_exports_included_until_it_is_saved()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.InsertSignatureUnsavedAsync(S9.MakeSignaturePng(env.Dir, "sig.png"));
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        await env.Panel.DragAsync(3, 1, mustSucceed: false);
        await env.Panel.AssertMappingUnchangedAsync();
        await env.Panel.CheckAsync(2);
        Assert.False(await env.Panel.IsCheckedAsync(2));                                         // the box stays unchecked
        var prompts = S9.Prompts(await env.App.GetStateAsync(), "saveFile");
        Assert.False(await env.Panel.TryClickManageItemAsync("viewsManagerStatusActionExport"));   // the menu does not even open
        await Task.Delay(700, TestContext.Current.CancellationToken);
        var s = await env.App.GetStateAsync();
        Assert.Equal(prompts, S9.Prompts(s, "saveFile"));
        Assert.Equal("pagesLocked", S9.Banner(s));

        await Edit.SaveCleanAsync(env.App);
        await S9.WaitToolsAsync(env.App, "select", "annotated");                                  // the editor stays in the storage: annotated, nothing unsaved
        var panel = await Panel.OfAsync(env.App, 0);
        await panel.DragAsync(3, 1, mustSucceed: false);
        await panel.AssertMappingUnchangedAsync();                                               // still refused
        await panel.CheckAsync(1);
        var target = env.Output("extract.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        var extract = PdfFacts.Of(target);
        Assert.Equal(1, extract.Pages);
        Assert.Contains(extract.Annotations, a => a.Subtype == "Stamp");                          // the saved signature follows its page
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-04 variant
    public async Task E_F21_04_a_signature_removed_before_any_save_leaves_the_document_organisable()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.InsertSignatureUnsavedAsync(S9.MakeSignaturePng(env.Dir, "sig.png"));
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        await env.Panel.DeleteEditorAsync(13, ".stampEditor");
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DragAsync(3, 1);
        await env.Panel.WaitMappingAsync([3, 1, 2, 4, 5]);                                       // the drag passes
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-05
    public async Task E_F21_05_links_and_filled_fields_are_fine_after_saving_and_unsaved_values_block_until_saved()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");                                        // links and form fields: not "annotated"
        await env.Panel.FocusFieldAndTypeAsync("Bob");
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        await env.Panel.DragAsync(3, 1, mustSucceed: false);                                                         // the first gesture shows the banner
        await env.Panel.AssertMappingUnchangedAsync();
        Assert.Equal("pagesLocked", S9.Banner(await env.App.GetStateAsync()));

        await Edit.SaveCleanAsync(env.App);
        await S9.WaitToolsAsync(env.App, "full", "none");
        var panel = await Panel.OfAsync(env.App, 0);
        await panel.DragAsync(2, 1);
        await panel.WaitMappingAsync([2, 1, 3, 4, 5]);
        await Edit.SaveCleanAsync(env.App);
        var after = PdfFacts.Of(env.DocPath);
        Assert.Contains(after.Fields, f => f is { Name: "name", Value: "Bob", Page: 1 });
        Assert.Contains(after.Annotations, a => a is { Page: 5, Subtype: "Link", Dest: 2 });     // the link of page 5 to page 1 follows page 1
        Assert.Contains(after.Annotations, a => a is { Page: 2, Subtype: "Link", Dest: 5 });
    }

    [Trait("Req", "F21")]
    [Theory(Timeout = 240_000)] // E-F21-05: forms and links alone never block
    [InlineData("form.pdf")]
    [InlineData("links.pdf")]
    public async Task E_F21_05_links_only_and_unfilled_forms_give_full_tools_at_load(string fixture)
    {
        await using var env = await PagesEnv.OpenAsync(fixture);
        await S9.WaitToolsAsync(env.App, "full", "none", timeoutMs: 5000);
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-06
    public async Task E_F21_06_flattening_from_the_banner_opens_a_copy_where_pages_can_be_organised()
    {
        await using var env = await PagesEnv.OpenAsync("pages-rich-flattenable.pdf");
        await S9.WaitToolsAsync(env.App, "select", "annotated");
        await env.Panel.DragAsync(3, 1, mustSucceed: false);                                                         // refused: the banner offers the way out
        await env.Panel.AssertMappingUnchangedAsync();
        Assert.Equal("pagesLocked", S9.Banner(await env.App.GetStateAsync()));

        var target = env.Output("flat.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.App.CommandAsync("bannerAction", new { index = 0, action = "flatten" });
        var s = await env.App.WaitForTabAsync("Ready", 2);
        Assert.Equal(target, S9.TabPaths(s)[1], ignoreCase: true);                                 // the flattened copy opens in a new tab
        Assert.Equal(1, S9.Active(s));
        await S9.WaitToolsAsync(env.App, "full", "none", tab: 1);
        var copy = await Panel.OfAsync(env.App, 1);
        await copy.DragAsync(3, 1);
        await copy.WaitMappingAsync([3, 1, 2, 4, 5]);
        await Edit.SaveCleanAsync(env.App, tab: 1);
        var saved = PdfFacts.Of(target);
        Assert.Equal(5, saved.Pages);
        Assert.Contains("MARKER-P3", saved.PageTexts[0]);
        Assert.DoesNotContain(saved.Annotations, a => PagesAssert.MarkupSubtypes.Contains(a.Subtype));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-06: what flattening cannot integrate keeps the copy annotated
    public async Task E_F21_06_a_note_without_appearance_survives_flattening_and_the_copy_stays_annotated()
    {
        await using var env = await PagesEnv.OpenAsync("pages-rich.pdf");
        await S9.WaitToolsAsync(env.App, "select", "annotated");
        await env.Panel.DragAsync(3, 1, mustSucceed: false);
        var target = env.Output("flat-rich.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.App.AnswerNextPromptAsync("Continue");                                          // the pre-check lists the note (flattenWarning)
        await env.App.CommandAsync("bannerAction", new { index = 0, action = "flatten" });
        var s = await env.App.WaitForTabAsync("Ready", 2);
        Assert.True(S9.Prompts(s, "flattenWarning") >= 1);
        await S9.WaitToolsAsync(env.App, "select", "annotated", tab: 1);
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-07
    public async Task E_F21_07_while_page_changes_are_unsaved_annotation_tools_fields_and_the_sign_button_are_unavailable()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        await Edit.WaitDirtyAsync(env.App, true);
        var page = env.Page;
        var prompts = (await env.App.GetStateAsync()).GetProperty("prompts").GetArrayLength();

        await Ribbon.PressAsync(env.App, "text");
        await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFirstAnnotate") == 1, "asked to save first"); // no answer: Cancel
        await page.WaitForTimeoutAsync(500);
        Assert.Equal(0, await env.Panel.EditorModeAsync());                                       // the tool did not start
        await env.Panel.FocusFieldAndTypeAsync("X");
        Assert.Equal("Alice", await env.Panel.FieldValueAsync());                                 // no focus, value unchanged
        var png = S9.MakeSignaturePng(env.Dir, "drop.png");
        await S7.DropAsync(page, png);                                                           // a PNG on the page: no image editor
        await page.WaitForTimeoutAsync(800);
        Assert.Equal(0, await env.Panel.StampEditorsAsync());

        var s = await env.App.GetStateAsync();
        Assert.Equal(prompts + 1, s.GetProperty("prompts").GetArrayLength());                     // the tool press asked once; the field and the drop: no box
        Assert.Equal(1, S9.Prompts(s, "saveFirstAnnotate"));
        Assert.Equal("pagesUnsaved", S9.Banner(s));
        Assert.False(s.GetProperty("ribbon").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "sign").GetProperty("enabled").GetBoolean());

        var reloads = await env.ReloadsAsync();
        await env.App.CommandAsync("save");                                                       // Ctrl+S saves the pages and reloads the tab
        await Edit.WaitSavedAsync(env.App);
        await env.Panel.WaitReloadedAsync(env.App, 0, reloads);
        s = await env.App.GetStateAsync();
        Assert.True(s.GetProperty("ribbon").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "sign").GetProperty("enabled").GetBoolean());
        await Ribbon.PressAsync(env.App, "text");
        await env.Page.WaitForTimeoutAsync(500);
        Assert.Equal(3, await env.Panel.EditorModeAsync());                                       // FreeText tool is on again
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 240_000)] // E-F21-08
    public async Task E_F21_08_an_inconsistent_page_state_makes_save_refuse_and_write_nothing()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 2");
        var field = env.Page.Locator(".page[data-page-number='2'] .annotationLayer input").First;
        await field.WaitForAsync(new() { Timeout = 20_000 });
        // a field value changed by script: the DOM events the interception listens to never happen
        await field.EvaluateAsync("el => { el.value = 'Bob'; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); }");
        await env.Page.WaitForTimeoutAsync(800);
        await Edit.WaitDirtyAsync(env.App, true);
        var before = File.ReadAllBytes(env.DocPath);
        await env.App.CommandAsync("save");
        await env.App.WaitForStateAsync(s => S9.Prompts(s, "pagesConflict") == 1, "pagesConflict shown");
        Assert.Equal(before, File.ReadAllBytes(env.DocPath));                                    // nothing was written
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-09
    public async Task E_F21_09_a_signed_document_asks_once_per_tab_before_its_pages_change()
    {
        await using var env = await PagesEnv.OpenAsync("three-pages.pdf", transformDoc: doc =>
        {
            var signed = Paths.Fixture("signed-fake.pdf");
            PagesEnv.MakeVariant(signed, "--pages", signed, Paths.Fixture("three-pages.pdf"), "1-2", "--", doc + ".signed");
            File.Move(doc + ".signed", doc, overwrite: true);
        });
        await S9.WaitToolsAsync(env.App, "full", "none");                                        // the signature field is a Widget: not annotated
        await S9.WaitPolicyAppliedAsync(env.App);                                                // the page has the locked policy of a signed document
        Assert.Equal(3, S9.Tab(await env.App.GetStateAsync()).GetProperty("numPages").GetInt32());

        await env.App.AnswerNextPromptAsync("No");
        await env.Panel.DeletePageAsync(3);                                                      // page 3 stays checked from now on
        var s = await env.App.WaitForStateAsync(x => S9.Prompts(x, "signedPages") == 1, "signedPages asked");
        Assert.False(S9.Tab(s).GetProperty("signedPagesAcknowledged").GetBoolean());
        await env.Panel.AssertMappingUnchangedAsync();                                           // No: no page deleted

        await env.App.AnswerNextPromptAsync("Yes");
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionDelete");
        s = await env.App.WaitForStateAsync(x => S9.Prompts(x, "signedPages") == 2 && S9.Tab(x).GetProperty("signedPagesAcknowledged").GetBoolean(), "acknowledged");
        await env.App.WaitForStateAsync(x => S9.Tab(x).GetProperty("signedPagesAcknowledged").GetBoolean() && S9.Tab(x).GetProperty("pagesPolicyApplied").GetBoolean(), "the unlocked policy is applied");
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionDelete");                  // the next deletion passes
        await env.Panel.WaitMappingAsync([1, 2]);

        var reloads = await env.ReloadsAsync();
        await env.App.CommandAsync("save");
        await Edit.WaitSavedAsync(env.App);
        await env.Panel.WaitReloadedAsync(env.App, 0, reloads);
        Assert.Equal(2, PdfFacts.Of(env.DocPath).Pages);
        await env.Panel.DeletePageAsync(2);                                                      // after the reload: no second question
        await env.Panel.WaitMappingAsync([1]);
        Assert.Equal(2, S9.Prompts(await env.App.GetStateAsync(), "signedPages"));
    }
}

public class PagesInsertExportE2ETests
{
    static string Locked(PagesEnv env)
    {
        var locked = env.Output("locked.pdf");
        PagesEnv.MakeVariant("--encrypt", "userpw", "ownerpw", "256", "--", Paths.Fixture("pages-other.pdf"), locked);
        return locked;
    }

    static async Task ClickAddFileAsync(PagesEnv env, int afterPage)
    {
        await env.Page.EvaluateAsync($"PDFViewerApplication.page = {afterPage}");
        await env.Page.Locator("#viewsManagerAddFileButton").ClickAsync(new() { Force = true, Timeout = 10_000 });
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-11
    public async Task E_F21_11_insert_a_pdf_gives_an_unsaved_working_copy_and_refuses_protected_or_annotated_files()
    {
        await using var env = await PagesEnv.OpenAsync();                                          // a plain document: insertion is a FULL tool
        await S9.WaitToolsAsync(env.App, "full", "none");
        var other = env.Files.Pdf("other-copy.pdf", "pages-other.pdf");
        await env.App.AnswerNextPromptAsync(other);
        await ClickAddFileAsync(env, 2);
        var s = await env.App.WaitForStateAsync(x => S9.NumPages(x) == 7 && S9.Tab(x).GetProperty("workingCopy").GetBoolean(), "7 pages, working copy");
        var prompt = S9.LastPrompt(s, "openFile");
        Assert.Equal("PdfOpen", prompt.GetProperty("purpose").GetString());
        Assert.Equal(Path.GetDirectoryName(env.DocPath), prompt.GetProperty("folder").GetString(), ignoreCase: true);   // the folder of the document (F13)
        Assert.True(S9.Tab(s).GetProperty("dirty").GetBoolean());
        await AppHost.WaitFirstCanvasAsync(env.Page);
        var shown = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10) && shown != 3)
        {
            shown = await env.Page.EvaluateAsync<int>("PDFViewerApplication.pdfViewer.currentPageNumber");
            if (shown != 3) await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Equal(3, shown);                                                                  // the first inserted page is shown
        // F21: with an unsaved insertion the annotation tools, the form fields and the Sign button are unavailable
        await Ribbon.PressAsync(env.App, "text");
        await env.Page.WaitForTimeoutAsync(500);
        Assert.Equal(0, await env.Panel.EditorModeAsync());
        await env.Panel.FocusFieldAndTypeAsync("X");
        Assert.Equal("Alice", await env.Panel.FieldValueAsync());
        s = await env.App.GetStateAsync();
        Assert.Equal("pagesUnsaved", S9.Banner(s));
        Assert.False(s.GetProperty("ribbon").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "sign").GetProperty("enabled").GetBoolean());

        await env.App.CommandAsync("save");                                                      // the page already shows the saved content: the tab need not reload
        await Edit.WaitSavedAsync(env.App);
        await env.App.WaitForStateAsync(x => !S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.Tab(x).GetProperty("state").GetString() == "Ready", "working copy saved");
        await S9.WaitPolicyAppliedAsync(env.App);                                                // pagesPolicy {workingCopy:false} reached the page
        var after = PdfFacts.Of(env.DocPath);
        Assert.Equal(7, after.Pages);
        Assert.Equal(["MARKER-P1", "MARKER-P2", "MARKER-O1", "MARKER-O2", "MARKER-P3", "MARKER-P4", "MARKER-P5"], PagesAssert.Markers(after));
        Assert.Contains(after.Fields, f => f is { Name: "name+1", Value: "Zed" });
        Assert.Contains(after.Fields, f => f.Name == "other");
        Assert.Equal(0, after.CheckExitCode);
        await Ribbon.PressAsync(env.App, "text");   // saved: the tool works again
        await env.Page.WaitForTimeoutAsync(500);
        Assert.Equal(3, await env.Panel.EditorModeAsync());
        await Ribbon.PressAsync(env.App, "text");
        await env.Page.WaitForTimeoutAsync(300);

        // refusals: nothing changes
        await env.App.AnswerNextPromptAsync(Locked(env));
        await ClickAddFileAsync(env, 1);
        await env.App.WaitForStateAsync(x => S9.Prompts(x, "insertPasswordProtected") == 1, "protected file refused");
        await env.App.AnswerNextPromptAsync(env.Files.Pdf("annotated-copy.pdf", "annotated.pdf"));
        await ClickAddFileAsync(env, 1);
        s = await env.App.WaitForStateAsync(x => S9.Prompts(x, "insertAnnotated") == 1, "annotated file refused");
        Assert.Contains("annotated-copy.pdf", S9.LastPrompt(s, "insertAnnotated").GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(7, S9.Tab(s).GetProperty("numPages").GetInt32());
        Assert.False(S9.Tab(s).GetProperty("workingCopy").GetBoolean());
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-12
    public async Task E_F21_12_undo_page_changes_returns_to_the_saved_file()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        var sha = Qpdf.Sha(env.DocPath);
        await env.App.AnswerNextPromptAsync(env.Files.Pdf("other-copy.pdf", "pages-other.pdf"));
        await ClickAddFileAsync(env, 2);
        await env.App.WaitForStateAsync(x => S9.NumPages(x) == 7 && S9.Tab(x).GetProperty("workingCopy").GetBoolean(), "7 pages");
        await AppHost.WaitFirstCanvasAsync(env.Page);
        var panel = await Panel.OfAsync(env.App, 0);
        await panel.DeletePageAsync(1);
        await panel.WaitMappingAsync([2, 3, 4, 5, 6, 7]);
        Assert.Equal("pagesUnsaved", S9.Banner(await env.App.GetStateAsync()));

        var reloads = await env.ReloadsAsync();
        await env.App.CommandAsync("bannerAction", new { index = 0, action = "undoPages" });
        await env.Panel.WaitReloadedAsync(env.App, 0, reloads);
        var s = await env.App.GetStateAsync();
        Assert.Equal(5, S9.Tab(s).GetProperty("numPages").GetInt32());
        Assert.False(S9.Tab(s).GetProperty("workingCopy").GetBoolean());
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());
        Assert.Equal(sha, Qpdf.Sha(env.DocPath));                                                 // the file on disk never changed
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-13
    public async Task E_F21_13_export_selected_pages_through_the_host_dialog_never_the_download_circuit()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.CheckAsync(1);
        await env.Panel.CheckAsync(5);
        var target = env.Output("extract.pdf");
        await env.App.AnswerNextPromptAsync(target);
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        var s = await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFile") == 1, "save dialog");
        var prompt = S9.LastPrompt(s, "saveFile");
        Assert.Equal("PdfSave", prompt.GetProperty("purpose").GetString());
        Assert.Equal(Path.GetDirectoryName(env.DocPath), prompt.GetProperty("folder").GetString(), ignoreCase: true);
        Assert.Equal("pages-plain (pages).pdf", prompt.GetProperty("text").GetString());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(target) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(["MARKER-P1", "MARKER-P5"], PagesAssert.Markers(PdfFacts.Of(target)));
        s = await env.App.GetStateAsync();
        Assert.Equal(0, S9.Prompts(s, "saveAttachment"));                                         // not the attachment circuit of the download
        Assert.False(S9.Tab(s).GetProperty("dirty").GetBoolean());

        // the document itself as the target: refused with the usual message, file untouched
        var sha = Qpdf.Sha(env.DocPath);
        var errors = S9.Prompts(s, "error");
        await env.App.AnswerNextPromptAsync(env.DocPath);
        await env.Panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        s = await env.App.WaitForStateAsync(x => S9.Prompts(x, "error") == errors + 1, "refusal message");
        Assert.Contains("pages-plain.pdf", S9.LastPrompt(s, "error").GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(sha, Qpdf.Sha(env.DocPath));

        // an unsaved value: no export until it is saved
        foreach (var n in await env.Panel.CheckedPositionsAsync()) await env.Panel.CheckAsync(n);   // nothing checked
        await env.Panel.FocusFieldAndTypeAsync("Bob");
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        var saveFiles = S9.Prompts(await env.App.GetStateAsync(), "saveFile");
        await env.Panel.CheckAsync(2);
        Assert.False(await env.Panel.IsCheckedAsync(2));
        Assert.False(await env.Panel.TryClickManageItemAsync("viewsManagerStatusActionExport"));   // the menu does not open
        await Task.Delay(700, TestContext.Current.CancellationToken);
        s = await env.App.GetStateAsync();
        Assert.Equal(saveFiles, S9.Prompts(s, "saveFile"));
        Assert.Equal("pagesLocked", S9.Banner(s));

        await Edit.SaveCleanAsync(env.App);
        var panel = await Panel.OfAsync(env.App, 0);
        await S9.WaitToolsAsync(env.App, "full", "none");
        await panel.CheckAsync(2);
        var second = env.Output("extract2.pdf");
        await env.App.AnswerNextPromptAsync(second);
        await panel.ClickManageItemAsync("viewsManagerStatusActionExport");
        sw.Restart();
        while (!File.Exists(second) && sw.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Contains(PdfFacts.Of(second).Fields, f => f is { Name: "name", Value: "Bob" });
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-15
    public async Task E_F21_15_an_image_dropped_on_the_thumbnails_is_refused_and_a_pdf_opens_in_a_tab()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Page.EvaluateAsync("() => { window.__loaded = 0; PDFViewerApplication.eventBus.on('documentloaded', () => window.__loaded++); }");
        var png = S9.MakeSignaturePng(env.Dir, "drop.png");
        await env.Panel.DropFilesOnAsync("#thumbnailsView", png);
        await env.Page.WaitForTimeoutAsync(1500);
        Assert.Equal(5, await env.Panel.ThumbCountAsync());
        Assert.Equal(0, await env.Page.EvaluateAsync<int>("() => window.__loaded"));            // no second loaded (pdf.js would have merged it as a page)
        Assert.Equal(0, await env.Panel.StampEditorsAsync());
        Assert.Equal(1, S9.TabCount(await env.App.GetStateAsync()));

        await env.Panel.DropFilesOnAsync("#thumbnailsView", env.Files.Pdf("dropped.pdf", "simple-text.pdf"));
        var s = await env.App.WaitForTabAsync("Ready", 2);                                        // F12 on the panel too
        Assert.EndsWith("dropped.pdf", S9.TabPaths(s)[1], StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-16
    public async Task E_F21_16_delete_with_no_page_checked_never_removes_the_selected_annotation_or_a_page()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.InsertSignatureUnsavedAsync(S9.MakeSignaturePng(env.Dir, "sig.png"));
        await env.Page.EvaluateAsync("PDFViewerApplication.eventBus.dispatch('switchannotationeditormode', { source: null, mode: 13 })");
        await env.Page.Locator(".stampEditor").First.ClickAsync();                                // the signature is selected
        await env.Page.Locator("#thumbnailsView .thumbnailImageContainer").Nth(2).ClickAsync(new() { Force = true });   // focus on a thumbnail, no box checked
        await env.Page.Keyboard.PressAsync("Delete");
        await env.Page.WaitForTimeoutAsync(800);
        Assert.Equal(1, await env.Panel.StampEditorsAsync());
        Assert.Equal(5, await env.Panel.ThumbCountAsync());
        Assert.Null(await env.Panel.MappingAsync());
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-18
    public async Task E_F21_18_the_availability_is_evaluated_again_when_a_document_loads_not_when_annotations_are_deleted()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.InsertSignatureUnsavedAsync(S9.MakeSignaturePng(env.Dir, "sig.png"));
        await Edit.SaveCleanAsync(env.App);
        await S9.WaitToolsAsync(env.App, "select", "annotated");                                  // an editor in the storage

        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(x => S9.TabCount(x) == 0, "closed");
        await env.App.AnswerNextPromptAsync(env.DocPath);
        await env.App.CommandAsync("open");
        await env.App.WaitForTabAsync("Ready");
        await S9.WaitToolsAsync(env.App, "select", "annotated");                                  // the saved annotation, found by the analysis
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 300_000)] // E-F21-18
    public async Task E_F21_18_deleting_every_existing_annotation_and_saving_keeps_the_tools_unavailable_until_the_file_is_reopened()
    {
        await using var env = await PagesEnv.OpenAsync("pages-rich-flattenable.pdf");
        await S9.WaitToolsAsync(env.App, "select", "annotated");
        await env.Page.EvaluateAsync("PDFViewerApplication.page = 3");                            // pdf.js builds editors only for rendered pages
        await env.Page.WaitForSelectorAsync(".page[data-page-number='3'] .annotationLayer", new() { State = WaitForSelectorState.Attached, Timeout = 20_000 });
        await env.Panel.DeleteEditorAsync(3, ".freeTextEditor");
        await env.Panel.DeleteEditorAsync(13, ".stampEditor");
        await Edit.WaitDirtyAsync(env.App, true);
        await Edit.SaveCleanAsync(env.App);
        await S9.WaitToolsAsync(env.App, "select", "annotated");                                  // still annotated until the file is loaded again
        Assert.DoesNotContain(PdfFacts.Of(env.DocPath).Annotations, a => a.Subtype is "FreeText" or "Stamp");

        await env.App.CommandAsync("closeTab");
        await env.App.WaitForStateAsync(x => S9.TabCount(x) == 0, "closed");
        await env.App.AnswerNextPromptAsync(env.DocPath);
        await env.App.CommandAsync("open");
        await env.App.WaitForTabAsync("Ready");
        await S9.WaitToolsAsync(env.App, "full", "none");
    }
}
