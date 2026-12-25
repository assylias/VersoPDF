using VersoPdf.Facts;
using Xunit;

namespace VersoPdf.E2E;

// F21: a click refused for changes not saved asks whether to save them first (prompt kinds saveFirstPages, saveFirstAnnotate; "Continue"
// = save). After a save that succeeded, the ribbon command refused just before is sent again; Cancel leaves the refusal as it was.
public class SaveFirstTests
{
    static async Task<PagesEnv> WithUnsavedValueAsync()
    {
        var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await env.Panel.FocusFieldAndTypeAsync("Bob"); // the field of page 2, which is shown
        await S9.WaitToolsAsync(env.App, "none", "unsaved");
        // pdf.js records the place a resize (the save's bar) zooms back to after a scroll only; a page set by script, with update().
        await env.Page.EvaluateAsync("() => PDFViewerApplication.pdfViewer.update()");
        return env;
    }

    static Task<int> ShownRotationAsync(PagesEnv env, int page) =>
        env.Page.EvaluateAsync<int>("async n => (await PDFViewerApplication.pdfDocument.getPage(n)).rotate", page);

    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F21-43: "Turn right" with a form value not saved: Save and continue saves the value, then turns the page shown
    public async Task E_F21_43_save_and_continue_saves_then_turns_the_page()
    {
        await using var env = await WithUnsavedValueAsync();
        var shown = await env.Page.EvaluateAsync<int>("() => PDFViewerApplication.page");
        int[] inFile = [0, 90, 0, 0, 0];
        await env.App.AnswerNextPromptAsync("Continue");
        await env.App.CommandAsync("ribbon", new { id = "turnRight" });
        await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFirstPages") == 1, "asked");
        await env.App.WaitForStateAsync(x => S9.Tab(x).GetProperty("workingCopy").GetBoolean() && S9.TabState(x) == "Ready" && S9.Tab(x).GetProperty("pagesPolicyApplied").GetBoolean(),
            "turned after the save");
        Assert.Contains(PdfFacts.Of(env.DocPath).Fields, f => f is { Name: "name", Value: "Bob" });
        for (var n = 1; n <= 5; n++)
            Assert.Equal(n == shown ? (inFile[n - 1] + 90) % 360 : inFile[n - 1], await ShownRotationAsync(env, n));
        Assert.Equal(1, S9.Prompts(await env.App.GetStateAsync(), "saveFirstPages"));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F21-44: Cancel (no answer) changes nothing: the file, the value typed, and the reason stays in the banner
    public async Task E_F21_44_cancel_leaves_the_refusal_as_it_was()
    {
        await using var env = await WithUnsavedValueAsync();
        var sha = Qpdf.Sha(env.DocPath);
        await env.App.CommandAsync("ribbon", new { id = "turnRight" });
        await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFirstPages") == 1, "asked");
        await env.App.WaitForStateAsync(x => S9.Banner(x) == "pagesLocked", "the reason");
        await env.Page.WaitForTimeoutAsync(700);
        var s = await env.App.GetStateAsync();
        Assert.False(S9.Tab(s).GetProperty("workingCopy").GetBoolean());
        Assert.True(S9.Tab(s).GetProperty("dirty").GetBoolean());
        Assert.Equal("Bob", await env.Panel.FieldValueAsync());
        Assert.Equal(sha, Qpdf.Sha(env.DocPath));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F21-45: the free text tool with a page deleted and not saved: Save and continue writes the pages, then turns the tool on
    public async Task E_F21_45_save_and_continue_saves_the_pages_then_turns_the_tool_on()
    {
        await using var env = await PagesEnv.OpenAsync();
        await S9.WaitToolsAsync(env.App, "full", "none");
        await RotatePagesTests.WaitListReadyAsync(env); // else the click on page 3's box can miss it
        await env.Panel.DeletePageAsync(3);
        await env.Panel.WaitMappingAsync([1, 2, 4, 5]);
        await env.App.WaitForStateAsync(x => S9.Banner(x) == "pagesUnsaved", "the bar of the unsaved pages");
        await env.App.AnswerNextPromptAsync("Continue");
        await env.App.CommandAsync("ribbon", new { id = "text" });
        await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFirstAnnotate") == 1, "asked");
        await env.Page.WaitForFunctionAsync("() => window.PDFViewerApplication?.pdfViewer?.annotationEditorMode === 3", null, new() { Timeout = 30_000 }); // FREETEXT; the save reloads the page
        Assert.Equal(["MARKER-P1", "MARKER-P2", "MARKER-P4", "MARKER-P5"], PagesAssert.Markers(PdfFacts.Of(env.DocPath)));
    }

    [Trait("Req", "F21")]
    [Fact(Timeout = 180_000)] // E-F21-46: Save and continue when the save fails (a read-only file): nothing continues
    public async Task E_F21_46_nothing_continues_when_the_save_fails()
    {
        await using var env = await WithUnsavedValueAsync();
        var sha = Qpdf.Sha(env.DocPath);
        File.SetAttributes(env.DocPath, FileAttributes.ReadOnly);
        try
        {
            await env.App.AnswerNextPromptAsync("Continue");
            await env.App.CommandAsync("ribbon", new { id = "turnRight" });
            await env.App.WaitForStateAsync(x => S9.Prompts(x, "saveFirstPages") == 1, "asked");
            await env.App.WaitForStateAsync(x => x.GetProperty("pendingSaves").GetInt32() == 0 && S9.Tab(x).GetProperty("dirty").GetBoolean(), "the save ended");
            await env.Page.WaitForTimeoutAsync(1500);
            var s = await env.App.GetStateAsync();
            Assert.False(S9.Tab(s).GetProperty("workingCopy").GetBoolean());
            for (var n = 1; n <= 5; n++)
                Assert.Equal(n == 2 ? 90 : 0, await ShownRotationAsync(env, n)); // nothing turned
            Assert.Equal(sha, Qpdf.Sha(env.DocPath));
        }
        finally
        {
            File.SetAttributes(env.DocPath, FileAttributes.Normal);
        }
    }
}
