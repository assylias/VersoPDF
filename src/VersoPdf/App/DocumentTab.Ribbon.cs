using System.Text.Json;
using VersoPdf.Bridge;
using VersoPdf.Resilience;

namespace VersoPdf.App;

// F29: the tab's side of the ribbon: what the page shows (viewState), and the commands sent to it (ribbon.js).
public sealed partial class DocumentTab
{
    // Null until the page has said it. Kept while the page is loaded again.
    public ViewStateMessage? ViewState { get; private set; }

    // Only the ribbon follows it: far more frequent than Changed.
    public event EventHandler? ViewStateChanged;

    // The page asks for the whole screen, or gives it back (a presentation).
    public event EventHandler<bool>? FullScreenChanged;

    public event EventHandler? PageFocused;

    // value: a page, a percentage, a mode...; options: the options of a tool as pdf.js numbers them.
    public void RunInPage(string command, int value = 0, object? option = null, IReadOnlyList<object[]>? options = null)
    {
        _lastCommand = (() => RunInPage(command, value, option, options), command, DateTime.UtcNow);
        Post(new { v = 1, type = "ribbon", command, value, option, options = options ?? [] });
    }

    (Action Run, string Command, DateTime At)? _lastCommand;

    // F21: the command of the ribbon sent last, when it is one of commands and was sent within the last 2 s (the one a refusal answers),
    // to send again after a save; taken once.
    public Action? TakeRecentCommand(IReadOnlyCollection<string> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var last = _lastCommand;
        _lastCommand = null;
        return last is { } l && commands.Contains(l.Command) && DateTime.UtcNow - l.At < TimeSpan.FromSeconds(2) ? l.Run : null;
    }

    // For what a page may do only after a click of the user (a file picker, full screen): evaluated as one. The command is one of ours.
    public async Task RunInPageAsClickAsync(string command)
    {
        if (_disposed || CoreOrNull() is not { } core) return;
        try
        {
            var expression = "window.versoRibbon?.(" + JsonSerializer.Serialize(new { command }) + ")";
            await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new { expression, userGesture = true })).ConfigureAwait(true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Error($"tab {Origin}: ribbon {command}", e);
        }
    }

    // The requests of the page's own menu, made by the ribbon.
    public void RequestCombine() => CombineRequested?.Invoke(this, EventArgs.Empty);

    public void RequestPassword() => PasswordRequested?.Invoke(this, EventArgs.Empty);

    public void RequestOcr() => OcrRequested?.Invoke(this, EventArgs.Empty);

    public void RequestRedact() => RedactRequested?.Invoke(this, EventArgs.Empty);

    public void RequestRedactedCopy() => RedactCopyRequested?.Invoke(this, EventArgs.Empty);

    void OnViewState(ViewStateMessage m)
    {
        ViewState = m;
        ViewStateChanged?.Invoke(this, EventArgs.Empty);
    }
}
