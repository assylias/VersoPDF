using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using VersoPdf.Bridge;
using VersoPdf.Localization;
using VersoPdf.Resilience;

namespace VersoPdf.App;

// F24: editing a paragraph of existing text. The page (textedit.js, injected at the first use) chooses the paragraph and edits it; the
// window writes the result with qpdf (MainForm.TextEdit.cs). An applied edit is a working copy, like an insertion (F21): shown by the
// page, not saved yet, undone as a whole.
public sealed partial class DocumentTab
{
    static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(60);
    CoreWebView2SharedBuffer? _textBuffer;
    int _textSize;
    // The page load textedit.js was injected in; another one needs it again.
    int _textScriptGeneration = -1;
    TaskCompletionSource<bool>? _textVerified;
    TaskCompletionSource<bool>? _textCommit;
    string? _textNotice;

    // The user is editing texts: kept across the reload that shows an applied edit, until turned off.
    public bool TextMode { get; private set; }
    // The editor is open in the page, and holds a change not applied yet.
    public bool TextEditing { get; private set; }
    public bool TextChanged { get; private set; }
    // The working copy holds edited text: the banner says text, not pages.
    public bool TextUnsaved { get; private set; }

    public Action? TextModeRequested { get; set; }
    public Action? TextModeReloaded { get; set; }
    public event EventHandler<TextPickMessage>? TextPicked;
    public event EventHandler<(int Seq, byte[] Payload)>? TextApplied;

    // script: textedit.js. Turned on once the page has it.
    public async Task StartTextModeAsync(string script)
    {
        if (State != TabState.Ready || CoreOrNull() is not { } core) return;
        var generation = _generation;
        if (_textScriptGeneration != generation)
        {
            await core.ExecuteScriptAsync(script).ConfigureAwait(true);
            if (_disposed || generation != _generation || State != TabState.Ready) return;
            _textScriptGeneration = generation;
        }
        TextMode = true;
        _textNotice = null;
        Post(new { v = 1, type = "textMode", on = true });
        ShowTextMode();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void StopTextMode()
    {
        if (!TextMode) return;
        TextMode = false;
        _textNotice = null;
        Post(new { v = 1, type = "textMode", on = false });
        if (Banner == "textMode") HideBanner();
        UpdatePagesBanner();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // The page's content stream for the paragraph chosen, or why it cannot be edited (textContent).
    public void PostTextContent(int seq, string? url, IReadOnlyDictionary<string, string>? fonts, string? reason) =>
        Post(new { v = 1, type = "textContent", seq, url, fonts, reason });

    // The page draws its page again from the candidate at url: true when only the paragraph changed.
    public async Task<bool> VerifyTextAsync(int seq, string url)
    {
        var verified = _textVerified = new TaskCompletionSource<bool>();
        Post(new { v = 1, type = "textVerify", seq, url });
        try
        {
            return await verified.Task.WaitAsync(VerifyTimeout).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            Log.Write($"tab {Origin}: no answer to textVerify");
            return false;
        }
        finally
        {
            if (_textVerified == verified) _textVerified = null;
        }
    }

    // The edit was not applied: the editor stays open with its text.
    public void FailTextEdit(int seq, string reason)
    {
        _validator.EndTextEdit();
        Post(new { v = 1, type = "textFailed", seq });
        ShowTextNotice(reason);
        EndTextCommit(false);
    }

    // Before a save (F5: an open editor is part of what the user sees): applies the change being typed. False: it could not be.
    public async Task<bool> CommitTextAsync()
    {
        if (!TextEditing) return true;
        if (!TextChanged)
        {
            Post(new { v = 1, type = "textCancel" });
            return true;
        }
        var commit = _textCommit ??= new TaskCompletionSource<bool>();
        Post(new { v = 1, type = "textCommit" });
        try
        {
            return await commit.Task.WaitAsync(VerifyTimeout + VerifyTimeout).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void EndTextCommit(bool applied)
    {
        var commit = _textCommit;
        _textCommit = null;
        commit?.TrySetResult(applied);
    }

    // The edited document, checked: shown as the unsaved version of the tab.
    public void ReloadWithText(byte[] bytes, int page)
    {
        ReloadWith(bytes, page);
        TextUnsaved = true;
        UpdatePagesBanner();
    }

    void OnTextMessage(BridgeMessage message)
    {
        switch (message)
        {
            case TextModeRequestMessage:
                TextModeRequested?.Invoke();
                break;
            case TextPickMessage m when TextMode:
                TextPicked?.Invoke(this, m);
                break;
            case TextStateMessage m:
                TextEditing = m.Editing;
                TextChanged = m.Editing && m.Changed;
                if (m.Editing && _textNotice is not null && TextMode) ShowTextNotice(null);
                if (!m.Editing) EndTextCommit(false); // closed without a change applied
                Changed?.Invoke(this, EventArgs.Empty);
                break;
            case TextRefusedMessage m when TextMode:
                Log.Write($"tab {Origin}: text edit refused ({m.Reason})");
                ShowTextNotice(m.Reason);
                if (m.Reason == "unsaved") SaveFirstRequested?.Invoke(this, "text"); // the notice stays if the user does not save
                if (m.Reason != "font") EndTextCommit(false); // "font" only says that another font is used
                break;
            case TextApplyMessage m when TextMode:
                OnTextApply(m);
                break;
            case TextWrittenMessage m when TextMode:
                OnTextWritten(m);
                break;
            case TextVerifiedMessage m:
                _textVerified?.TrySetResult(m.Ok);
                break;
        }
    }

    void OnTextApply(TextApplyMessage m)
    {
        if (_environment is null || CoreOrNull() is not { } core) return;
        try
        {
            _textSize = m.Size;
            _textBuffer?.Dispose();
            _textBuffer = _environment.CreateSharedBuffer((ulong)m.Size);
            core.PostSharedBufferToScript(_textBuffer, CoreWebView2SharedBufferAccess.ReadWrite, JsonSerializer.Serialize(new { seq = m.Seq, kind = "textEdit" }));
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException or OutOfMemoryException)
        {
            Log.Error($"tab {Origin}: text edit buffer", e);
            FailTextEdit(m.Seq, "failed");
        }
    }

    void OnTextWritten(TextWrittenMessage m)
    {
        if (_textBuffer is not { } buffer) return;
        _textBuffer = null;
        try
        {
            var payload = new byte[_textSize];
            using (var stream = buffer.OpenStream()) stream.ReadExactly(payload);
            TextApplied?.Invoke(this, (m.Seq, payload));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Error($"tab {Origin}: read text edit", e);
            FailTextEdit(m.Seq, "failed");
        }
        finally
        {
            buffer.Dispose();
        }
    }

    // A new page load: the editor is gone, the mode comes back once the page is ready (TextModeReloaded).
    void ResetTextEdit()
    {
        _textBuffer?.Dispose();
        _textBuffer = null;
        TextEditing = false;
        TextChanged = false;
        _textVerified?.TrySetResult(false);
    }

    // One banner for the whole mode: it comes and goes with it, so that the page never moves under an open editor.
    void ShowTextMode()
    {
        if (!s_minorBanners.Contains(Banner)) return;
        var text = _textNotice ?? Strings.TextModeHint;
        List<(string, string, Action)> buttons = [];
        if (PagesChangesUnsaved)
        {
            buttons.Add(("save", Strings.ButtonSave, () => SaveRequested?.Invoke()));
            buttons.Add(("undoPages", Strings.ButtonUndoTextChanges, () => UndoPageChangesRequested?.Invoke()));
        }
        buttons.Add(("textDone", Strings.ButtonTextDone, () => TextModeRequested?.Invoke()));
        ShowBanner("textMode", text, [.. buttons]);
    }

    void ShowTextNotice(string? reason)
    {
        _textNotice = reason switch
        {
            null => null,
            "noText" => Strings.TextRefusedNoText,
            "rotated" => Strings.TextRefusedRotated,
            "scanned" => Strings.TextRefusedScanned,
            "space" => Strings.TextRefusedSpace,
            "font" => Strings.TextOtherFont,
            "guard" => Strings.TextRefusedGuard,
            "busy" => Strings.TextRefusedBusy,
            "unsaved" => Strings.TextRefusedUnsaved,
            "password" => Strings.TextRefusedPassword,
            "failed" => Strings.TextRefusedFailed,
            _ => Strings.TextRefusedContent, // notFound, content
        };
        TextNoticeReason = reason;
        ShowTextMode();
    }

    // Test mode: the last refusal shown.
    public string? TextNoticeReason { get; private set; }
}
