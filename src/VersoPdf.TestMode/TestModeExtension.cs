using System.Globalization;
using System.Text.RegularExpressions;
using VersoPdf.App;
using VersoPdf.Startup;

namespace VersoPdf.TestMode;

// Created by TestModeLoader only. Reads the test options; never shipped.
public sealed partial class TestModeExtension : ITestModeExtension
{
    readonly ScriptedPrompt _prompt = new();
    readonly RecordingLauncher _launcher = new();
    RecordingRecycleBin? _recycleBin;
    CommandLine _commandLine = CommandLine.Parse([]);
    TestControlServer? _server;

    public void Initialize(CommandLine commandLine)
    {
        _commandLine = commandLine;
        // A crashing test instance must never show an OS dialog (WER "stopped working", critical-error boxes).
        _ = SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox);
        _ = WerSetFlags(WerFaultReportingNoUi);
    }

    const uint SemFailCriticalErrors = 0x1, SemNoGpFaultErrorBox = 0x2, WerFaultReportingNoUi = 0x20;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern int WerSetFlags(uint flags);

    string? Option(string name) => _commandLine.Options.TryGetValue(name, out var v) ? v : null;

    public string? DataRoot => Option(CommandLine.DataRoot) is { Length: > 0 } d ? d : null;

    // Only inside Product.TestRegistryRoot: anything else is refused (null), so a test can never reach the real keys.
    public string? RegistryRoot => Option(CommandLine.RegistryRoot) is { } r && r.StartsWith(Product.TestRegistryRoot, StringComparison.OrdinalIgnoreCase)
        && !r.Contains("..", StringComparison.Ordinal) && !r.Contains("\\\\", StringComparison.Ordinal) ? r : null;

    // Chromium binds the debugging port to 127.0.0.1 when no --remote-debugging-address is given.
    public string? AdditionalBrowserArguments =>
        int.TryParse(Option(CommandLine.CdpPort), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
            ? "--remote-debugging-port=" + port.ToString(CultureInfo.InvariantCulture)
            : null;

    public bool ProductionSettings => Option(CommandLine.ProductionSettings) is not null;

    public bool WindowVisible => Option(CommandLine.TestVisible) is not null;

    public string? QpdfDirectory => Option(CommandLine.QpdfDir) is { Length: > 0 } d ? Path.GetFullPath(d) : null;

    public string TitleSuffix => " [TEST]";

    public IUserPrompt Prompt => _prompt;

    public VersoPdf.Web.IExternalLauncher ExternalLauncher => _launcher;

    // Deleted signatures go to <data-root>\recycled, never to the real Recycle Bin.
    public VersoPdf.Signatures.IRecycleBin RecycleBin => _recycleBin ??= new RecordingRecycleBin(DataRoot is { } root ? Path.Combine(Path.GetFullPath(root), "recycled") : null);

    // Always scoped, so a test instance can never join the user's real instance.
    public string InstanceScope => Option(CommandLine.InstanceScope) is { } s && ScopePattern().IsMatch(s) ? s : "default";

    public void Attach(MainForm form)
    {
        _server = new TestControlServer(InstanceScope, form, _prompt, _launcher, (RecordingRecycleBin)RecycleBin);
        _server.Start();
    }

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex ScopePattern();
}

// Records every box instead of showing it; dialogs take their answers from a FIFO filled by answerNextPrompt.
// No queued answer = the user cancelled. Kinds and answers: see the E2E contract (EditingTests).
public sealed class ScriptedPrompt : IUserPrompt
{
    public const string Cancel = "Cancel";
    readonly Lock _lock = new();
    readonly List<ShownPrompt> _shown = [];
    readonly Queue<string> _answers = new();

    public void Enqueue(string answer)
    {
        lock (_lock) _answers.Enqueue(answer);
    }

    public IReadOnlyList<ShownPrompt> Shown { get
    {
        lock (_lock) return [.. _shown];
    } }

    void Record(string kind, string text, string? code = null)
    {
        lock (_lock) _shown.Add(new ShownPrompt(kind, text, code));
    }

    string Answer(string kind, string text, FileDialogRequest? request = null)
    {
        lock (_lock)
        {
            var answer = _answers.Count > 0 ? _answers.Dequeue() : Cancel;
            _shown.Add(new ShownPrompt(kind, text, null, request?.Folder, request?.Purpose.ToString()));
            return answer;
        }
    }

    // Dialogs keep their kinds and texts (the suggested name); folder and purpose are recorded as well (F13).
    string? AnswerPath(string kind, FileDialogRequest request, string text) => Answer(kind, text, request) is var a && a != Cancel ? a : null;

    public void ShowError(IWin32Window? owner, string text) => Record("error", text);
    public void ShowInfo(IWin32Window? owner, string kind, string text, string? code = null) => Record(kind, text, code);
    public bool ConfirmContinue(IWin32Window? owner, string kind, string text, string? continueLabel = null) => Answer(kind, text) is "Continue" or "Yes";
    public void ShowSaveError(IWin32Window? owner, string code, string text) => Record("saveError", text, code);
    public string? AskOpenFile(IWin32Window? owner, FileDialogRequest request) =>
        AnswerPath(request.Purpose == FileDialogPurpose.SignatureImage ? "imageFile" : "openFile", request, "");

    public string? AskSaveFile(IWin32Window? owner, FileDialogRequest request) => AnswerPath("saveFile", request, request.FileName ?? "");
    public string? AskSaveAttachment(IWin32Window? owner, FileDialogRequest request) => AnswerPath("saveAttachment", request, request.FileName ?? "");

    public SaveChoice AskSaveChanges(IWin32Window? owner, string documentName) =>
        Enum.TryParse<SaveChoice>(Answer("confirmClose", documentName), out var c) ? c : SaveChoice.Cancel;

    public ExternalChangeChoice AskExternalChange(IWin32Window? owner, string documentName) =>
        Enum.TryParse<ExternalChangeChoice>(Answer("externalChange", documentName), out var c) ? c : ExternalChangeChoice.Cancel;

    public bool ConfirmExternal(IWin32Window? owner, string text) => Answer("confirmExternal", text) == "Open";
    public bool ConfirmDiscard(IWin32Window? owner, string documentName) => Answer("confirmDiscard", documentName) is "Reload" or "Yes";

    // The typed text, or null for Cancel (no answer queued).
    public string? AskText(IWin32Window? owner, string kind, string title, string initial) => Answer(kind, initial) is var a && a != Cancel ? a : null;

    // F25: the list as it opens, and the files to combine, both with | between paths; Cancel (or no answer) closes the dialog.
    public IReadOnlyList<string>? AskCombine(IWin32Window? owner, IReadOnlyList<string> initial) =>
        Answer("combineFiles", string.Join('|', initial)) is var a && a != Cancel ? a.Split('|') : null;

    // F26: "<new>", or "<current>|<new>" for a protected document (nothing after | removes the password). The answer is never recorded.
    public VersoPdf.Documents.PasswordChange? AskPassword(IWin32Window? owner, bool protectedNow)
    {
        var answer = Answer("password", protectedNow ? "protected" : "");
        if (answer == Cancel) return null;
        var split = answer.IndexOf('|', StringComparison.Ordinal);
        var (current, fresh) = protectedNow ? (answer[..split], answer[(split + 1)..]) : (null, answer);
        return new VersoPdf.Documents.PasswordChange(current, fresh.Length == 0 ? null : VersoPdf.Documents.PasswordWriter.Prepare(fresh));
    }

    // F28: "SaveCopy" or "AllPages".
    public RedactChoice AskRedactedCopy(IWin32Window? owner, string text, bool allPages) =>
        Enum.TryParse<RedactChoice>(Answer(allPages ? "redactedCopy" : "redactedCopyAll", text), out var c) ? c : RedactChoice.Cancel;

    // F22: records the text shown; an answer "copy" queued before presses Copy (the real clipboard code), then OK.
    public void ShowAbout(IWin32Window? owner, AboutInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        bool copy;
        lock (_lock)
        {
            copy = _answers.Count > 0 && _answers.Peek() == "copy";
            if (copy) _answers.Dequeue();
        }
        Record("about", info.Text);
        if (copy) AboutForm.CopyToClipboard(info.Text);
    }

    // F32: "type:<name>" or "type:<name>|<font>" (blue ink, the first font offered when none is given) or "draw" (two strokes, black
    // ink, the default name); anything else = cancelled. Recorded as newSignature, the fonts offered as text, separated by "|".
    public VersoPdf.Signatures.SignatureDraft? AskNewSignature(IWin32Window? owner, IReadOnlyList<string> fonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        var answer = Answer("newSignature", string.Join("|", fonts));
        if (answer == "draw")
        {
            System.Drawing.PointF[] first = [new(30, 120), new(90, 60), new(150, 130), new(230, 70), new(330, 110)];
            System.Drawing.PointF[] second = [new(360, 90), new(420, 120), new(480, 80)];
            var png = VersoPdf.Signatures.SignatureDrawing.FromStrokes([first, second], VersoPdf.Signatures.SignatureDrawing.Black);
            return png is null ? null : new(png, VersoPdf.Localization.Strings.SignatureDefaultName);
        }
        if (!answer.StartsWith("type:", StringComparison.Ordinal)) return null;
        var parts = answer[5..].Split('|', 2);
        var font = parts.Length == 2 ? parts[1] : fonts.FirstOrDefault() ?? "";
        return VersoPdf.Signatures.SignatureDrawing.FromName(parts[0], font, VersoPdf.Signatures.SignatureDrawing.Blue) is { } typed ? new(typed, parts[0]) : null;
    }

    // F19: the dialog driven by queued answers rename <i> | delete <i> | default <i> | create (F32) | use <i> (closes, as the dialog's
    // "Use") | close; nested questions (new name, confirmation, the new signature) take the following answers. No answer left = close.
    public void ManageSignatures(IWin32Window? owner, VersoPdf.Signatures.SignatureManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        Record("manageSignatures", "");
        while (true)
        {
            string answer;
            lock (_lock) answer = _answers.Count > 0 ? _answers.Dequeue() : "close";
            var parts = answer.Split(' ', 2);
            var index = parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1;
            manager.Refresh();
            var id = index >= 0 && index < manager.Items.Count ? manager.Items[index].Id : "";
            switch (parts[0])
            {
                case "rename":
                    manager.Rename(owner, id);
                    break;
                case "delete":
                    manager.Delete(owner, id);
                    break;
                case "default":
                    manager.SetDefault(id);
                    break;
                case "create":
                    manager.Create();
                    break;
                case "use":
                    manager.Use(id);
                    return;
                default:
                    return;
            }
        }
    }
}

// F19: a deleted signature is moved into a folder of the test (never the real Recycle Bin); the original paths are recorded.
public sealed class RecordingRecycleBin(string? folder) : VersoPdf.Signatures.IRecycleBin
{
    readonly Lock _lock = new();
    readonly List<string> _recycled = [];

    public bool Send(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (folder is null) return false;
        try
        {
            Directory.CreateDirectory(folder);
            File.Move(path, Path.Combine(folder, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        lock (_lock) _recycled.Add(path);
        return true;
    }

    public IReadOnlyList<string> Recycled { get
    {
        lock (_lock) return [.. _recycled];
    } }
}

// A box as the tests see it; Folder and Purpose only for file dialogs.
public sealed record ShownPrompt(string Kind, string Text, string? Code, string? Folder = null, string? Purpose = null);

// What the application asked to open outside (E-S2-01); never opens anything.
public sealed class RecordingLauncher : VersoPdf.Web.IExternalLauncher
{
    readonly Lock _lock = new();
    readonly List<string> _opened = [];

    public void Open(string absoluteUrl)
    {
        lock (_lock) _opened.Add(absoluteUrl);
    }

    public IReadOnlyList<string> Opened { get
    {
        lock (_lock) return [.. _opened];
    } }
}