using VersoPdf.Documents;
using VersoPdf.Flatten;
using VersoPdf.Localization;
using VersoPdf.Resilience;

namespace VersoPdf.App;

// F21: the page organiser of pdf.js, written by the host. The page gives the order (source pages); qpdf rewrites the
// saved version (PageWriter). Saving, exporting the selection, inserting a PDF, turning pages, undoing page changes, the signature
// warning.
public sealed partial class MainForm
{
    PageWriter? _pageWriter;

    PageWriter Pages => _pageWriter ??= new PageWriter(new QpdfRunner(QpdfExe, QpdfRunner.DefaultTimeout, QpdfRunner.DefaultMemoryLimit), TempRoot);

    void AttachPages(DocumentTab tab)
    {
        tab.SaveRequested = () => Ui.Run(() => SaveTabAsync(tab, saveAs: false));
        tab.UndoPageChangesRequested = () => UndoPageChanges(tab);
        tab.FlattenRequested = () => Ui.Run(() => RunExclusiveAsync(tab, () => FlattenAsync(tab, openCopy: true)));
        tab.PagesGuard += (_, _) => AskSignedPages(tab);
        tab.SaveFirstRequested += (_, action) => AskSaveFirst(tab, action);
        tab.PagesMenuRequested += (_, at) => BeginInvoke(() => ShowPagesMenu(tab, at));
        tab.PagesMenuDismissed += (_, _) => BeginInvoke(ClosePagesMenu);
        tab.InsertRequested += (_, after) => BeginInvoke(() => Ui.Run(() => RunExclusiveAsync(tab, () => InsertAsync(tab, after))));
        tab.RotateRequested += (_, turns) => BeginInvoke(() => Ui.Run(() => RunExclusiveAsync(tab, () => RotateAsync(tab, turns))));
        tab.ExportRequested += (_, _) => BeginInvoke(() =>
        {
            if (ConfirmMarksStay(tab)) Ui.Run(() => RunExclusiveAsync(tab, () => ExportAsync(tab)));
        });
    }

    // Registered as the tab's current save: Ctrl+S and closing wait for it (F5). Always "not a save". Not a tracked write: it
    // needs the UI thread to finish; its disk writes are tracked themselves, so the exit waits for those only (S6).
    // An operation of the tab from its request, like a save: a close waits for it even while it is queued (F5).
    // textFirst: a text being edited is part of what the user sees, as for a save (F24); false for the application of that text itself.
    Task RunExclusiveAsync(DocumentTab tab, Func<Task<bool>> work, bool textFirst = true)
    {
        var operation = QueuedExclusiveAsync(tab, work, textFirst);
        tab.AddOperation(operation);
        return operation;
    }

    async Task QueuedExclusiveAsync(DocumentTab tab, Func<Task<bool>> work, bool textFirst)
    {
        if (textFirst && tab.TextEditing)
        {
            // Not applied: the operation stops and the banner says why. Applied: the page reloads with it, then the operation runs.
            if (!await tab.CommitTextAsync().ConfigureAwait(true)) return;
            if (tab.State == TabState.Loading) await tab.WaitReadyAsync(ReloadWaitTimeout).ConfigureAwait(true);
        }
        while (tab.CurrentSave is { } running)
        {
            await running.ConfigureAwait(true);
            if (tab.CurrentSave == running) tab.CurrentSave = null;
        }
        if (!IsOpen(tab)) return; // closed while this operation was queued
        var task = YieldThen(work);
        tab.CurrentSave = task;
        try
        {
            await task.ConfigureAwait(true);
        }
        finally
        {
            if (tab.CurrentSave == task) tab.CurrentSave = null;
            tab.ReleasePagesBusy(); // F21: every operation that did not reload the tab unlocks its page
        }
    }

    // CurrentSave is set before the work opens a dialog.
    static async Task<bool> YieldThen(Func<Task<bool>> work)
    {
        await Task.Yield();
        await work().ConfigureAwait(true);
        return false;
    }

    // The page order is written by qpdf from the base (the saved version, or an insertion not saved), then the page reloads it.
    // A signed document needs the user's consent first (asked at the first page gesture); without it, nothing is written.
    async Task<bool> SavePagesAsync(DocumentTab tab, string target, bool sameFile, bool saveAs, int[] pages)
    {
        if (tab.Signed && !tab.SignedPagesAcknowledged)
        {
            Log.Write("pages save refused: signed document not acknowledged");
            _options.Prompt.ShowInfo(this, "pagesSaveFailed", Strings.Format(Strings.PagesSaveFailed, tab.Title), "signed");
            return false;
        }
        var source = tab.Base;
        var result = await Pages.Reorder(source, pages).ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (result.Status == PagesStatus.Ok && result.Detail is { } warning) Log.Write("pages save: " + Log.ForLog(warning));
        if (result.Status != PagesStatus.Ok || result.Bytes is not { } bytes)
        {
            Log.Write($"pages save: {result.Status} {Log.ForLog(result.Detail ?? "")}");
            _options.Prompt.ShowInfo(this, "pagesSaveFailed", Strings.Format(Strings.PagesSaveFailed, tab.Title), result.Status.ToString());
            return false;
        }
        // F21, defence in depth: a change reported after the order was taken would be lost by the reload: asked first,
        // nothing is written on Cancel. The page stays locked (busy) from the order to the reload.
        // qpdf repaired a damaged file: the original is never replaced by a repaired version; a new file is offered (F21).
        if (result.Repaired && sameFile)
        {
            Log.Write("pages save: qpdf repaired the file; nothing written over the original");
            return _options.Prompt.ConfirmContinue(this, "pagesRepaired", Strings.Format(Strings.PagesRepairedSameFile, tab.Title), Strings.ButtonSaveAs)
                && await SaveCoreAsync(tab, saveAs: true).ConfigureAwait(true);
        }
        if (tab.ModifiedSinceOrder && !_options.Prompt.ConfirmContinue(this, "pagesSaveDiscard", Strings.Format(Strings.PagesSaveDiscard, tab.Title)))
        {
            Log.Write("pages save cancelled: changed after the order was taken");
            return false;
        }
        var repaired = result.Repaired;
        var page = tab.LastPage ?? 1;
        return await WriteSaveAsync(tab, target, sameFile, saveAs, bytes, (success, written) =>
        {
            if (!success || written is null) return;
            if (tab.ModifiedSinceOrder) Log.Write("pages save: a change reported during the write is lost by the reload");
            tab.CompletePagesSave(written, page);
            if (repaired) tab.ShowRepairedNotice();
        }).ConfigureAwait(true);
    }

    // A page order that could not be obtained. Closed, reloaded or busy: not reported (like a save). Annotations with page changes:
    // impossible through the page's own rules, defence in depth.
    void PageOrderError(DocumentTab tab, string? failure, string purpose)
    {
        Log.Write($"page order for {purpose} not obtained: {failure}");
        if (failure is "closed" or "reloaded" or "busy" or "noSelection") return;
        if (failure == "noDocument" && tab.State is TabState.Loading or TabState.Pending) return; // Ctrl+S during a reload (after an insertion)
        if (failure == "annotations")
            _options.Prompt.ShowInfo(this, "pagesConflict", Strings.Format(Strings.PagesConflict, tab.Title), "annotations");
        else if (purpose == "save")
            SaveError(WriteOutcome.Failed, failure == "timeout" ? Strings.SaveTimeout : Strings.Format(Strings.SaveErrorFailed, tab.Title));
        else if (purpose == "flatten")
            FlattenError("Failed", Strings.FlattenFailed);
        else if (purpose == "password")
            PasswordError("Failed", Strings.PasswordFailed);
        else if (purpose == "export")
            _options.Prompt.ShowError(this, Strings.ExportFailed);
        else if (purpose == "rotate")
            _options.Prompt.ShowInfo(this, "rotateFailed", Strings.Format(Strings.RotateFailed, tab.Title), failure);
        else
            _options.Prompt.ShowInfo(this, "insertFailed", Strings.Format(Strings.InsertFailed, tab.Title), failure);
    }

    // "Export selected…" (exportRequest): host dialog, then the selected source pages extracted by qpdf from the base. The tab is unchanged.
    async Task<bool> ExportAsync(DocumentTab tab)
    {
        var request = await WithExistingFolderAsync(FileDialogs.ExportPages(tab.DialogPath)).ConfigureAwait(true);
        if (!IsOpen(tab) || _options.Prompt.AskSaveFile(this, request) is not { } chosen || PathOrNull(chosen) is not { } target) return false;
        var isTabFile = await TabFileTestAsync(target).ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (_tabs.Any(isTabFile))
        {
            _options.Prompt.ShowError(this, Strings.Format(Strings.SaveTargetOpen, Path.GetFileName(target)));
            return false;
        }
        var order = await tab.RequestPageOrderAsync("export").ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        tab.ReleasePagesBusy(); // the tab is unchanged by an export: the page is free as soon as the list is here (F21)
        if (order.Pages is not { } pages)
        {
            PageOrderError(tab, order.Failure, "export");
            return false;
        }
        var result = await Pages.Extract(tab.Base, pages).ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (result.Status == PagesStatus.Ok && result.Detail is { } warning) Log.Write("export: " + Log.ForLog(warning));
        if (result.Status == PagesStatus.Ok && result.Repaired) tab.ShowRepairedNotice();
        if (result.Status != PagesStatus.Ok || result.Bytes is not { } bytes)
        {
            Log.Write($"export: {result.Status} {Log.ForLog(result.Detail ?? "")}");
            _options.Prompt.ShowError(this, Strings.ExportFailed);
            return false;
        }
        var write = Task.Run(() => _writer.Save(target, bytes, bytes.Length, reference: null));
        TrackWrite(write);
        var written = await write.ConfigureAwait(true);
        Log.Write($"export {written.Outcome}: {Path.GetFileName(target)}");
        if (written.Outcome != WriteOutcome.Success) SaveError(written.Outcome, SaveErrorText(written, Path.GetFileName(target)));
        return false;
    }

    // "+" (insertRequest {after}): host dialog, the file read like any document, checked by qpdf (open password, markup annotations),
    // inserted after the position `after` of the current order. The result is a working copy: the tab is modified, the page shows
    // the first inserted page.
    async Task<bool> InsertAsync(DocumentTab tab, int after)
    {
        // A signed document: like the save of a page order, never without the user's consent (the page asks at the first gesture).
        if (tab.Signed && !tab.SignedPagesAcknowledged)
        {
            Log.Write("insert refused: signed document not acknowledged");
            _options.Prompt.ShowInfo(this, "insertFailed", Strings.Format(Strings.InsertFailed, DisplayText.Sanitize(tab.Title)), "signed");
            return false;
        }
        if (!ConfirmMarksDropped(tab)) return false;
        var request = await WithExistingFolderAsync(FileDialogs.Open(tab.Path)).ConfigureAwait(true);
        if (!IsOpen(tab) || _options.Prompt.AskOpenFile(this, request) is not { } path) return false;
        DocumentSnapshot other;
        try
        {
            other = await _registry.OpenAsync(path).ConfigureAwait(true);
        }
        catch (DocumentOpenException ex)
        {
            Log.Write($"insert refused: {ex.Error}");
            if (IsOpen(tab)) ShowError(OpenErrorText(ex));
            return false;
        }
        if (!IsOpen(tab)) return false;
        var name = DisplayText.Sanitize(Path.GetFileName(other.Path));
        var order = await tab.RequestPageOrderAsync("insert").ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (order.Pages is not { } pages)
        {
            PageOrderError(tab, order.Failure, "insert");
            return false;
        }
        if (after > pages.Length) after = pages.Length;
        var result = await Pages.Insert(tab.Base, pages, other.Bytes, after).ConfigureAwait(true);
        if (result.Detail is not null) Log.Write($"insert: {result.Status} {Log.ForLog(result.Detail)}");
        if (!IsOpen(tab)) return false; // closed meanwhile: nothing to reload, nothing to report
        switch (result.Status)
        {
            // Also while a close of the tab is waiting for this operation: the insertion is then an unsaved change it asks about (F5).
            case PagesStatus.Ok when result.Bytes is { } bytes:
                // A change reported after the order was taken would be lost by the reload (F21): asked first.
                if (tab.ModifiedSinceOrder && !_options.Prompt.ConfirmDiscard(this, tab.Title))
                {
                    Log.Write("insert cancelled: changed after the order was taken");
                    return false;
                }
                DropMarks(tab);
                tab.ReloadWith(bytes, after + 1);
                if (result.Repaired) tab.ShowRepairedNotice();
                return false;
            case PagesStatus.Ok:
                break; // no bytes: nothing to reload
            default:
                var (kind, text, code) = InsertRefusal(result.Status, name);
                _options.Prompt.ShowInfo(this, kind, text, code);
                break;
        }
        return false;
    }

    // "Rotate pages" (rotateRequest): the selected pages are turned by qpdf in the order shown. Like an insertion, the result is a
    // working copy: nothing is written before a save, and "Undo page changes" gives the saved version back.
    async Task<bool> RotateAsync(DocumentTab tab, int quarterTurns)
    {
        if (tab.Signed && !tab.SignedPagesAcknowledged)
        {
            Log.Write("rotate refused: signed document not acknowledged");
            _options.Prompt.ShowInfo(this, "rotateFailed", Strings.Format(Strings.RotateFailed, DisplayText.Sanitize(tab.Title)), "signed");
            return false;
        }
        if (!ConfirmMarksDropped(tab)) return false;
        var order = await tab.RequestPageOrderAsync("rotate").ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (order.Pages is not { } pages || order.Turned.Length == 0)
        {
            PageOrderError(tab, order.Failure ?? "noSelection", "rotate");
            return false;
        }
        var result = await Pages.Rotate(tab.Base, pages, order.Turned, quarterTurns).ConfigureAwait(true);
        if (result.Detail is not null) Log.Write($"rotate: {result.Status} {Log.ForLog(result.Detail)}");
        if (!IsOpen(tab)) return false;
        if (result.Status != PagesStatus.Ok || result.Bytes is not { } bytes)
        {
            _options.Prompt.ShowInfo(this, "rotateFailed", Strings.Format(Strings.RotateFailed, DisplayText.Sanitize(tab.Title)), result.Status.ToString());
            return false;
        }
        // A change reported after the order was taken would be lost by the reload (F21): asked first.
        if (tab.ModifiedSinceOrder && !_options.Prompt.ConfirmDiscard(this, tab.Title))
        {
            Log.Write("rotate cancelled: changed after the order was taken");
            return false;
        }
        DropMarks(tab);
        tab.ReloadWith(bytes, tab.LastPage ?? 1); // the page shown stays shown, whichever pages were turned
        if (result.Repaired) tab.ShowRepairedNotice();
        return false;
    }

    // The message of an insertion that was refused or failed (any status but Ok).
    internal static (string Kind, string Text, string? Code) InsertRefusal(PagesStatus status, string name) => status switch
    {
        PagesStatus.PasswordProtected => ("insertPasswordProtected", Strings.Format(Strings.InsertPasswordProtected, name), null),
        PagesStatus.Annotated => ("insertAnnotated", Strings.Format(Strings.InsertAnnotated, name), null),
        PagesStatus.CheckFailed => ("insertCheckFailed", Strings.Format(Strings.InsertCheckFailed, name), "checkFailed"),
        PagesStatus.TooLarge => ("insertTooLarge",
            Strings.Format(Strings.InsertTooLarge, name, Bridge.BridgeValidator.MaxPages, DocumentRegistry.MaxDocumentBytes >> 20), "tooLarge"),
        _ => ("insertFailed", Strings.Format(Strings.InsertFailed, name), status.ToString()),
    };

    // "Undo page changes" (banner): back to the saved version; other unsaved changes are confirmed first.
    void UndoPageChanges(DocumentTab tab)
    {
        if (tab.CurrentSave is { IsCompleted: false })
        {
            Log.Write("undo page changes ignored: an operation of the tab is running");
            return;
        }
        if (tab.HasChangesBesidesPages && !_options.Prompt.ConfirmDiscard(this, tab.Title)) return;
        tab.ReloadWith(null, 1);
    }

    // pagesGuard {signed}: the only question of F21, once per tab, before any change of pages (Cancel by default).
    void AskSignedPages(DocumentTab tab)
    {
        if (tab.GuardAsking)
        {
            Log.Write($"tab {tab.Origin}: signature question already open");
            return;
        }
        tab.GuardAsking = true;
        BeginInvoke(() =>
        {
            try
            {
                if (_tabs.Contains(tab) && _options.Prompt.ConfirmContinue(this, "signedPages", Strings.Format(Strings.SignedPages, tab.Title)))
                    tab.AcknowledgeSignedPages();
            }
            finally
            {
                tab.GuardAsking = false;
            }
        });
    }

    static readonly string[] s_pageCommands = ["insert", "delete", "cut", "copy", "paste", "extract", "turnLeft", "turnRight"];
    static readonly string[] s_toolCommands = ["highlight", "comment", "text", "draw"];

    // F21, F24: a click refused for changes not saved (saveFirst). The refusal stays as shown (banner or notice) unless the user saves;
    // after a save that succeeded, the ribbon command refused just before is sent again, once the page takes it. A gesture made in the
    // page itself is made again by the user. One question at a time per tab, never from inside the page's message.
    void AskSaveFirst(DocumentTab tab, string action)
    {
        if (tab.SaveFirstAsking)
        {
            Log.Write($"tab {tab.Origin}: save-first question already open");
            return;
        }
        var again = tab.TakeRecentCommand(action switch
        {
            "pages" => s_pageCommands,
            "annotate" => s_toolCommands,
            _ => [],
        });
        // A page command acts on the page shown, which the save's bar may move (a resize): that page is shown again first. Saving
        // annotations and form values does not change the order of the pages.
        if (action == "pages" && again is { } command && tab.LastPage is { } shown)
            again = () =>
            {
                tab.GoToPage(shown);
                command();
            };
        var name = DisplayText.Sanitize(tab.Title);
        var (kind, text) = action switch
        {
            "pages" => ("saveFirstPages", Strings.Format(Strings.SaveFirstPages, name)),
            "annotate" => ("saveFirstAnnotate", Strings.Format(Strings.SaveFirstAnnotate, name)),
            _ => ("saveFirstText", Strings.Format(Strings.SaveFirstText, name)),
        };
        AskSaveFirst(tab, kind, text, again);
    }

    // then: what continues after the save (null: the user does it again). Also for OCR (F27).
    void AskSaveFirst(DocumentTab tab, string kind, string text, Action? then)
    {
        tab.SaveFirstAsking = true;
        BeginInvoke(() => Ui.Run(async () =>
        {
            try
            {
                var label = then is null ? Strings.ButtonSave : Strings.ButtonSaveAndContinue;
                if (!IsOpen(tab) || !_options.Prompt.ConfirmContinue(this, kind, text, label) || !ConfirmMarksStay(tab)) return;
                if (!await SaveTabAsync(tab, saveAs: false).ConfigureAwait(true) || !IsOpen(tab) || then is null) return;
                if (await tab.WaitPagesFreeAsync(ReloadWaitTimeout).ConfigureAwait(true) && IsOpen(tab))
                    then();
                else
                    Log.Write($"tab {tab.Origin}: saved, the page did not take the command again");
            }
            finally
            {
                tab.SaveFirstAsking = false;
            }
        }));
    }


}
