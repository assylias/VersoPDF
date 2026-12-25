using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using VersoPdf.Bridge;
using VersoPdf.Documents;
using VersoPdf.Localization;
using VersoPdf.Resilience;
using VersoPdf.Theme;
using VersoPdf.Web;

namespace VersoPdf.App;

// Pending (F20): a session tab shown in the strip, not read nor loaded until it is first activated.
public enum TabState { Loading, Ready, Failed, Pending }

// Bytes produced by the page for a save (Token: last modification they include, see DirtyTracker), or why there are none.
// RequestId: the request they answer (saveCompleted carries it); Generation: the page load they come from.
public sealed record SaveBytes(byte[]? Bytes, string? Failure, int Token, int RequestId = 0, int Generation = 0);

// Files dropped on the page (F12): the paths to open, or none and how many network or device paths refused the drop (DroppedFiles).
public sealed record PageDrop(IReadOnlyList<string> Paths, int Refused);

// F21: the page order the page gave (source pages, 1-based), or why there is none (notAltered, annotations, noSelection,
// pdfjsError, invalid, timeout, busy, closed, reloaded, noDocument).
public sealed record PageOrderResult(int[]? Pages, string? Failure)
{
    // Purpose rotate: the 1-based positions to turn.
    public int[] Turned { get; init; } = [];
}

// F21: the last pagesTools message: level full | select | none, reason none | checking | annotated | unsaved.
public sealed record PagesToolsState(string Level, string Reason);

// One document = one WebView2 control on its own origin, hence its own renderer process (F2).
public sealed partial class DocumentTab : IDisposable
{
    const int MaxRejectLogsPerMinute = 10;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(2);
    const int BytesPerSecondAtLeast = 20 << 20; // extra time once the size is known (very large documents)
    const int ReadOffUiThreshold = 16 << 20;
    string _initialUrl;
    NavigationPolicy _navigation;
    string _bridgeScript;
    readonly bool _devTools;
    readonly List<DateTimeOffset> _renderCrashes = [];
    readonly Panel _banner = new()
    {
        Dock = DockStyle.Top,
        Visible = false,
        AutoSize = true,
        BackColor = Graphite.Pick(Graphite.Tab, SystemColors.Info),
        ForeColor = Graphite.Pick(Graphite.Text, SystemColors.InfoText),
        Padding = new Padding(6),
    };
    readonly Panel _errorPanel = new()
    {
        Dock = DockStyle.Fill,
        Visible = false,
        BackColor = Graphite.Pick(Graphite.Canvas, SystemColors.Window),
        ForeColor = Graphite.Pick(Graphite.Text, SystemColors.WindowText),
        Padding = new Padding(24),
    };
    readonly Func<Keys, bool> _shortcut;
    BridgeValidator _validator;
    CoreWebView2Environment? _environment;
    CoreWebView2SharedBuffer? _buffer;
    TaskCompletionSource<SaveBytes>? _pending;
    DateTime _rejectWindowStart;
    DateTimeOffset _lastUnresponsive;
    int _rejectLogsInWindow, _unresponsive, _requestId, _saveSize, _saveToken, _generation;
    CancellationTokenSource? _requestDeadline;
    TaskCompletionSource? _checked;
    // A signature insertion in progress (F7): its request id is the validator's current one until signatureInserted, a reset,
    // the close, or the host's deadline.
    TaskCompletionSource? _inserting;
    CancellationTokenSource? _insertDeadline;
    // Longer than the page's own bound for an insertion (20 s: layer wait, mode switch, image).
    static readonly TimeSpan InsertTimeout = TimeSpan.FromSeconds(30);
    bool _disposed;
    int _checkSeq;
    bool _active;
    // F2: a hang reported by WebView2 that the page has not answered yet.
    bool _hung;
    // F2: the WebView2 and page load of the running hang watch (null: none).
    (WebView2 Control, int Generation)? _hangWatch;
    // F2: the question before reloading a hung tab is open (the banner button that asked is on the stack).
    bool _askingHungReload;
    // The WebView2 whose ProcessFailed handler is wired (RecreateAsync replaces it).
    WebView2? _wired;
    // A new WebView2 could not be made for this tab: Retry makes another.
    bool _recreateFailed;
    // The browser process of the tab's last WebView2 (0: none on this environment).
    int _browserPid;
    // The banner shown, and the one the hang banner covers (F5: a choice is not dropped silently).
    (string Kind, string Text, (string Id, string Label, Action Click)[] Buttons)? _shownBanner;
    (string Kind, string Text, (string Id, string Label, Action Click)[] Buttons)? _coveredBanner;
    // F2: WebView2 reports a hang once; then each interval without an answer from the page counts as one more report.
    static readonly TimeSpan HangCheckInterval = TimeSpan.FromSeconds(5);
    bool _incrementalNoticeShown;
    // F21: a page order request, the page to show after a reload of ReloadWith, the last pagesLocked banner.
    TaskCompletionSource<PageOrderResult>? _pendingOrder;
    int _orderCount;
    string _orderPurpose = "";
    int _orderSeq;
    int _policySeq;
    int _policyApplied;
    bool _dirtyBeforePages;
    int? _reloadPage;
    DateTime _lastPagesLocked;
    static readonly TimeSpan PagesLockedInterval = TimeSpan.FromSeconds(5);
    readonly Dictionary<string, Action> _bannerActions = new(StringComparer.Ordinal);
    static readonly string[] s_minorBanners = ["none", "saveNotCleaned", "saveIncremental", "pagesUnsaved", "pagesLocked", "pagesRepaired", "textMode"];

    // shortcut: host shortcuts arriving through the WebView2 accelerator path (F2); true = handled.
    public DocumentTab(DocumentSnapshot document, string webRoot, bool recordRequests, string bridgeScript, bool devTools, Func<Keys, bool> shortcut)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        Signed = DocumentCleaner.IsSigned(document.Bytes);
        Server = new WebServer(webRoot, WebServer.NewHost(), document, recordRequests ? WebServer.DefaultRecordLimit : 0);
        _validator = new BridgeValidator(Server.Origin);
        _initialUrl = Server.Origin + WebServer.ViewerPath + "?file=/doc/" + document.DocId.ToString(CultureInfo.InvariantCulture);
        _navigation = new NavigationPolicy(_initialUrl);
        _bridgeScript = bridgeScript;
        _devTools = devTools;
        _shortcut = shortcut;
        Control = NewControl();
        Host = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Graphite.Pick(Graphite.Canvas, SystemColors.Window) };
        Host.Controls.Add(Control);
        Host.Controls.Add(_errorPanel);
        Host.Controls.Add(_banner);
        // The panels over the document take Explorer drops too (F12); the document itself through the page (filesDropped).
        foreach (var panel in new[] { Host, _errorPanel, _banner }) FileDrops.Accept(panel, OnNativeDrop);
    }

    // F20: a session tab waiting for its first activation: only its path is known (nothing is read).
    public static DocumentTab Pending(string path, string webRoot, bool recordRequests, string bridgeScript, bool devTools, Func<Keys, bool> shortcut)
    {
        var tab = new DocumentTab(new DocumentSnapshot(0, path, [], 0, default, ""), webRoot, recordRequests, bridgeScript, devTools, shortcut);
        tab.State = TabState.Pending;
        return tab;
    }

    public bool IsPending => State == TabState.Pending;

    // A pending tab whose file is being read (shown as Loading); ReturnToPending if it cannot be loaded now.
    bool _reading;

    // Pending, or its file being read: no document and no WebView2 yet.
    public bool AwaitingDocument => IsPending || _reading;

    public void MarkReading()
    {
        if (!IsPending) return;
        _reading = true;
        State = TabState.Loading;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ReturnToPending()
    {
        if (!_reading) return;
        _reading = false;
        State = TabState.Pending;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Ctrl+S during a reload: true once Ready, false after the timeout or another state (Failed, closed).
    public async Task<bool> WaitReadyAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (State == TabState.Loading && !_disposed && DateTime.UtcNow < deadline) await Task.Delay(50).ConfigureAwait(true);
        return State == TabState.Ready && !_disposed;
    }

    // F21: qpdf repaired the document while rewriting its pages (a new file was written): the user checks the result.
    public void ShowRepairedNotice()
    {
        if (!s_minorBanners.Contains(Banner)) return;
        ShowBanner("pagesRepaired", Strings.PagesRepaired, ("dismiss", Strings.ButtonDismiss, () =>
        {
            HideBanner();
            UpdatePagesBanner();
        }));
    }

    // The document of a pending tab, read at its first activation; InitializeAsync follows.
    public void Load(DocumentSnapshot document, string bridgeScript)
    {
        ArgumentNullException.ThrowIfNull(document);
        _bridgeScript = bridgeScript; // the preferences of now (F11), not those of the startup
        if (!IsPending && !_reading) throw new InvalidOperationException("the tab is already loaded");
        _reading = false;
        Document = document;
        Signed = DocumentCleaner.IsSigned(document.Bytes);
        Server.Assign(document);
        _initialUrl = Server.Origin + WebServer.ViewerPath + "?file=/doc/" + document.DocId.ToString(CultureInfo.InvariantCulture);
        _navigation = new NavigationPolicy(_initialUrl);
        State = TabState.Loading;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    void OnNativeDrop(IReadOnlyList<string> files) => FilesDropped?.Invoke(this, files);

    // The reference version (F5): what was opened or last saved; a reload comes back to it.
    public DocumentSnapshot Document { get; private set; }
    public string Path => Document.Path;
    public string Title => System.IO.Path.GetFileName(Document.Path);

    // F31: a web page shown as the PDF it makes, printed in VersoPDF's temporary folder: its HTML file, until the tab shows another
    // file (saved elsewhere). Save asks where; never in the session or the recent files.
    (string Pdf, string Html)? _preview;

    public string? PreviewOf => _preview is { } p && string.Equals(Path, p.Pdf, StringComparison.OrdinalIgnoreCase) ? p.Html : null;

    public void ShowsPreviewOf(string html) => _preview = (Path, html);

    // Where the save and copy dialogs start: for a preview, its web page's folder and name, never VersoPDF's temporary folder (F31).
    public string DialogPath => PreviewOf is { } html ? System.IO.Path.ChangeExtension(html, ".pdf") : Path;
    public string Origin => Server.Origin;
    public WebServer Server { get; }
    public WebView2 Control { get; private set; }
    public Panel Host { get; }
    public TabState State { get; private set; } = TabState.Loading;
    public int? NumPages { get; private set; }
    public string? Fingerprint { get; private set; }
    public string? FailureReason { get; private set; }
    public int RejectedMessages { get; private set; }
    public int Reloads { get; private set; }
    public int? LastPage { get; private set; }
    public DirtyTracker Changes { get; private set; } = new();
    // An inserted PDF not saved yet (WorkingCopy) is a change too (F21).
    public bool Dirty => Changes.Dirty || WorkingCopy is not null || PagesAltered || TextChanged;

    // ---- F21 ----
    // The unsaved result of an insertion; what the page shows instead of Document until it is saved or undone.
    public byte[]? WorkingCopy { get; private set; }
    // The bytes served to the page: the base of every page order (qpdf).
    public byte[] Base => WorkingCopy ?? Document.Bytes;
    // Last pagesState: the page order differs from the base.
    public bool PagesAltered { get; private set; }
    // Null until the page sends its first pagesTools after loading.
    public PagesToolsState? PagesTools { get; private set; }
    // Digitally signed (byte search, as DocumentCleaner.Classify), at the open and after each save.
    public bool Signed { get; private set; }
    // The user accepted to invalidate the signature by changing pages (asked once per tab).
    public bool SignedPagesAcknowledged { get; private set; }
    // Page changes not saved: annotation tools, form filling and the Sign button are unavailable.
    public bool PagesChangesUnsaved => PagesAltered || WorkingCopy is not null;
    // The signature question is open (one at a time per tab).
    public bool GuardAsking { get; set; }
    // F21: an action was refused for changes not saved (pages, annotate; text: F24): the window offers to save them first.
    public event EventHandler<string>? SaveFirstRequested;
    // The save-first question is open (one at a time per tab).
    public bool SaveFirstAsking { get; set; }
    // F21: a right click on a thumbnail, where it was in the view (device pixels): the window shows its pages menu.
    public event EventHandler<Point>? PagesMenuRequested;
    // F21: a click, the wheel or Esc in the page: the pages menu closes.
    public event EventHandler? PagesMenuDismissed;
    // Banner buttons (set by the window): Save, Undo page changes, Flatten and save as.
    public Action? SaveRequested { get; set; }
    public Action? UndoPageChangesRequested { get; set; }
    public Action? FlattenRequested { get; set; }
    public event EventHandler? PagesGuard;
    public event EventHandler<int>? InsertRequested;  // after (position)
    public event EventHandler<int>? ExportRequested;  // number of selected pages
    public event EventHandler<int>? RotateRequested;  // quarter turns clockwise
    public event EventHandler? CombineRequested;       // F25
    public event EventHandler? PasswordRequested;      // F26
    // Unsaved changes were lost by a crash or a reload.
    public bool ChangesLost { get; private set; }
    // Changes lost when the engine stopped, kept until the window reports them (the working copy survives).
    bool _engineLostChanges;
    // none | crashReloaded | unresponsive | crashed | savedDuringReload
    public string Banner { get; private set; } = "none";
    string _bannerText = "";
    // Set by the window for the whole save (bytes and write); a second save waits for it.
    public Task<bool>? CurrentSave { get; set; }
    // Operations of the tab (saves, flatten, export, insertion) from their request to their end, those still queued behind
    // CurrentSave included, and how many were ever requested: closing the tab waits for them (F5). UI thread only.
    readonly List<Task> _operations = [];
    public int OperationsRequested { get; private set; }

    public void AddOperation(Task operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        OperationsRequested++;
        _operations.RemoveAll(o => o.IsCompleted);
        if (!operation.IsCompleted) _operations.Add(operation);
    }

    public Task? UnfinishedOperation => _operations.FirstOrDefault(o => !o.IsCompleted);
    // A close of this tab is asking (a second Ctrl+W does nothing meanwhile).
    public bool Closing { get; set; }
    // Removed from the window: no request, reload or view update any more.
    public bool IsDisposed => _disposed;
    // Asks before an unresponsive tab is reloaded while it has unsaved changes; true = reload anyway.
    public Func<bool>? ConfirmDiscard { get; set; }
    // Tells the user the page could not insert a signature image.
    public Action? SignatureFailed { get; set; }
    // Chooses where to save an attachment of the document (host dialog); null = cancel.
    public Func<string, string?>? AttachmentTarget { get; set; }

    public event EventHandler? EngineStopped;
    public event EventHandler? Changed;              // dirty flag, title or state changed
    public event EventHandler<string>? Loaded;        // fingerprint
    public event EventHandler<PrefMessage>? PreferenceChanged;
    public event EventHandler<(string Url, bool UserInitiated)>? ExternalLink;
    // F12: files dropped from Explorer on the panels over the document (native OLE drop, like the tab strip).
    public event EventHandler<IReadOnlyList<string>>? FilesDropped;
    // F12: files dropped on the page itself, to open in tabs (never written: S1).
    public event EventHandler<PageDrop>? PageFilesDropped;
    // Cleaning (F14) gave up on a qpdf limit (timeout, memory, crash): not tried again for this tab.
    public bool CleaningDisabled { get; set; }

    WebView2 NewControl()
    {
        // F18: the colour shown before the page paints (loading, reload after a crash): no white flash.
        var control = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Graphite.Pick(Graphite.Canvas, SystemColors.Window) };
        control.KeyDown += (_, e) =>
        {
            if (_shortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };
        control.GotFocus += (_, _) => PageFocused?.Invoke(this, EventArgs.Empty); // F29
        return control;
    }

    // A new WebView2, reloaded from the reference version (or the working copy): on the new environment after the browser process
    // died, or on the same one for a hung page (F2). lost: as for ResetDocumentState.
    public async Task RecreateAsync(CoreWebView2Environment environment, bool lost = true)
    {
        var old = Control;
        Control = NewControl();
        Host.Controls.Add(Control);
        Host.Controls.SetChildIndex(Control, Host.Controls.GetChildIndex(old));
        Host.Controls.Remove(old);
        old.Dispose();
        HideBanner();
        _errorPanel.Visible = false;
        ResetDocumentState(lost);
        Reloads++;
        UpdatePagesBanner();
        await InitializeAsync(environment).ConfigureAwait(true);
    }

    // The WebView2 is the one current at the call: when RecreateAsync replaces it meanwhile, this initialisation stops.
    public async Task InitializeAsync(CoreWebView2Environment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!ReferenceEquals(_environment, environment)) _browserPid = 0;
        _environment = environment;
        var control = Control;
        // InPrivate: no cookie, storage or cache of a page survives the tab.
        var controllerOptions = environment.CreateCoreWebView2ControllerOptions();
        controllerOptions.IsInPrivateModeEnabled = true;
        await control.EnsureCoreWebView2Async(environment, controllerOptions).ConfigureAwait(true);
        if (control.IsDisposed || !ReferenceEquals(control, Control)) return;
        var core = control.CoreWebView2;
        _browserPid = (int)core.BrowserProcessId;
        WebViewFactory.ApplySettings(core.Settings, _devTools);
        // F18: prefers-color-scheme of the page (pdf.js dialogs, native form controls) follows the theme (official API).
        if (Graphite.Applied) core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
        // F12: the page takes the drop (bridge.js) and sends the files as CoreWebView2File objects; pdf.js never gets a PDF.
        control.AllowExternalDrop = true;
        // Every HTTP(S) request of the page is answered by the host (S2: WebSocket/WebTransport/WebRTC are not seen here).
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) => OnRequest(environment, e);
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            Navigate(e.Uri, e.IsUserInitiated);
        };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += OnDownloadStarting;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        // No page dialog: alert/confirm/prompt are dismissed; "leave page?" is accepted, the host has already asked (ConfirmDiscard).
        core.ScriptDialogOpening += (_, e) =>
        {
            if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload) e.Accept();
        };
        core.WebMessageReceived += OnWebMessage;
        core.ContainsFullScreenElementChanged += (_, _) =>
        {
            if (ReferenceEquals(control, Control)) FullScreenChanged?.Invoke(this, core.ContainsFullScreenElement); // F29
        };
        // A WebView2 replaced by RecreateAsync no longer speaks for the tab.
        core.ProcessFailed += (sender, e) =>
        {
            if (ReferenceEquals(control, Control)) OnProcessFailed(sender, e);
        };
        _wired = control;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(_bridgeScript).ConfigureAwait(true);
        if (control.IsDisposed || !ReferenceEquals(control, Control)) return;
        ApplyActivity();
        core.Navigate(_initialUrl);
    }

    // Background tabs: hidden controller and low memory target (F2).
    public void SetActive(bool active)
    {
        _active = active;
        Host.Visible = active;
        ApplyActivity();
    }

    void ApplyActivity()
    {
        if (Control.CoreWebView2 is { } core)
            core.MemoryUsageTargetLevel = _active ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
    }

    // Reloads the page from the reference version (F5), never from disk. Unsaved changes are lost.
    public void Reload()
    {
        if (_hung || _recreateFailed)
        {
            ReloadInNewWebView(lost: true);
            return;
        }
        if (CoreOrNull() is not { } core) return;
        HideBanner();
        _errorPanel.Visible = false;
        ResetDocumentState();
        Reloads++;
        core.Navigate(_initialUrl);
        UpdatePagesBanner(); // an insertion not saved survives a reload
    }

    // The WebView2's core, or null: not created yet, or its browser process is gone (the getter then throws).
    CoreWebView2? CoreOrNull()
    {
        try
        {
            return Control.CoreWebView2;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // F2: a hung page cannot run a navigation, and neither Stop nor a DevTools command reaches it: the tab gets a new WebView2
    // on the same environment, which ends the hung renderer (one per tab). Also Retry after a failed one. Closing the tab or
    // the end of the browser process meanwhile is not an error; the browser's end is reported here while the new WebView2
    // cannot report it yet. Any other failure leaves the tab failed, with Retry.
    void ReloadInNewWebView(bool lost)
    {
        if (_disposed) return;
        if (_environment is not { } environment) return;
        // The engine is already gone (Retry after a failed attempt): the window recovers it.
        if (HasExited(_browserPid))
        {
            EngineStoppedDuringReload();
            return;
        }
        Log.Write($"tab {Origin}: reloaded in a new WebView2" + (_hung ? " (hung page)" : ""));
        var browser = _browserPid;
        var form = Host.FindForm();
        var focus = _active && form is not null && (form.ContainsFocus || Form.ActiveForm == form);
        EventHandler<CoreWebView2BrowserProcessExitedEventArgs> exited = (_, e) =>
        {
            // A normal exit (all WebView2 closed) is not a failure of the engine.
            if (e.BrowserProcessExitKind == CoreWebView2BrowserProcessExitKind.Failed && ReferenceEquals(_environment, environment) && !ReferenceEquals(_wired, Control))
                EngineStoppedDuringReload();
        };
        environment.BrowserProcessExited += exited;
        Ui.Run(async () =>
        {
            try
            {
                await RecreateAsync(environment, lost).ConfigureAwait(true);
                // As after an engine recovery: the new page takes the focus back (ActivateTab).
                if (focus && _active && !_disposed) Control.Focus();
            }
            catch (Exception ex) when ((_disposed || !ReferenceEquals(_environment, environment) || HasExited(browser))
                && ex is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                Log.Write($"tab {Origin}: closed or engine stopped during a reload in a new WebView2");
                if (ReferenceEquals(_environment, environment)) EngineStoppedDuringReload();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error($"tab {Origin}: reload in a new WebView2", ex);
                // Closed, failed meanwhile (its panel says why), or moved to a new engine: nothing to add.
                if (_disposed || State == TabState.Failed || !ReferenceEquals(_environment, environment)) return;
                _recreateFailed = true;
                Fail(Windowing.Session.EngineFailure); // the document is not at fault: the next session reopens it
                ShowErrorPanel(Strings.ErrorWebView2Failed);
            }
            finally
            {
                environment.BrowserProcessExited -= exited;
            }
        });
    }

    // The browser process ended while the tab had no wired WebView2 to report it: the window recovers the engine.
    void EngineStoppedDuringReload()
    {
        if (_disposed) return;
        // A tab failed for another reason keeps its panel; one whose new WebView2 failed is recovered with the others.
        if (State == TabState.Failed && !_recreateFailed) return;
        _recreateFailed = false;
        Decide(ProcessFailureKind.BrowserProcessExited, ProcessFailureReason.Unexpected);
    }

    static bool HasExited(int pid)
    {
        if (pid == 0) return false;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // F2: WebView2 reports a hang once. Until the page runs a script again, each interval without its answer counts as one more
    // report (the banner, and its return after Wait); the answer ends the hang and hides its banner. A probe that fails twice
    // in a row counts as no answer. One watch per WebView2 and page load; it stops with the hang (reload, renderer or browser
    // exit, failed tab).
    async Task WatchHangAsync()
    {
        var key = (Control, _generation);
        if (_hangWatch == key || !Watching(key)) return;
        if (CoreOrNull() is not { } core) return;
        _hangWatch = key;
        try
        {
            var reported = false;
            var faults = 0;
            void Unanswered()
            {
                if (!reported) Log.Write($"tab {Origin}: still unresponsive");
                reported = true;
                Decide(ProcessFailureKind.RenderProcessUnresponsive, ProcessFailureReason.Unresponsive);
            }
            while (true)
            {
                var answer = Probe(core);
                while (await Task.WhenAny(answer, Task.Delay(HangCheckInterval)).ConfigureAwait(true) != answer)
                {
                    if (!Watching(key)) return;
                    faults = 0;
                    Unanswered();
                }
                if (!Watching(key)) return;
                if (answer.IsCompletedSuccessfully) break;
                faults++;
                if (faults == 1) Log.Write($"tab {Origin}: hang probe failed: {answer.Exception?.InnerException?.Message}");
                await Task.Delay(HangCheckInterval).ConfigureAwait(true);
                if (!Watching(key)) return;
                if (faults >= 2) Unanswered();
            }
            Log.Write($"tab {Origin}: responsive again");
            EndHang();
        }
        finally
        {
            if (_hangWatch == key) _hangWatch = null;
        }
    }

    // A script run by the page: its answer, or a failed task (never a throw).
    static Task<string> Probe(CoreWebView2 core)
    {
        Task<string> answer;
        try
        {
            answer = core.ExecuteScriptAsync("0");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return Task.FromException<string>(ex);
        }
        _ = answer.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return answer;
    }

    bool Watching((WebView2 Control, int Generation) key) =>
        !_disposed && _hung && State != TabState.Failed && ReferenceEquals(key.Control, Control) && key.Generation == _generation;

    // F2: the page answered, or its renderer is gone. The hang banner goes (unless its question is open).
    void EndHang()
    {
        _hung = false;
        _unresponsive = 0;
        if (Banner != "unresponsive" || _askingHungReload) return;
        HideHangBanner();
    }

    // F2: the hang banner gives back the banner it covered (F5: a choice is not dropped silently), then the pages banner (F21).
    void HideHangBanner()
    {
        var covered = _coveredBanner;
        _coveredBanner = null;
        HideBanner();
        if (covered is { } b) ShowBanner(b.Kind, b.Text, b.Buttons);
        UpdatePagesBanner();
    }

    // lost: unsaved changes of the page are lost (crash, reload); false when they were kept elsewhere or discarded on purpose.
    void ResetDocumentState(bool lost = true)
    {
        _validator = new BridgeValidator(Server.Origin);
        _pending?.TrySetResult(new SaveBytes(null, "reloaded", 0));
        _pendingOrder?.TrySetResult(new PageOrderResult(null, "reloaded"));
        EndOcrPage("reloaded");
        EndInsert();
        DisposeBuffer();
        _generation++;
        if (lost)
            LoseChanges();
        else
            Changes = new DirtyTracker();
        State = TabState.Loading;
        FullScreenChanged?.Invoke(this, false); // the page that had the whole screen is gone (F29)
        NumPages = null;
        Fingerprint = null;
        FailureReason = null;
        _unresponsive = 0;
        _hung = false;
        _recreateFailed = false;
        _coveredBanner = null;
        PagesAltered = false;
        PagesTools = null;
        PagesBusy = false;
        _policyApplied = 0;
        _dirtyBeforePages = false;
        ResetTextEdit();
        ResetRedact();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // F21: the page reloads workingCopy (an insertion not saved), or the saved version when null, then shows goToPage.
    // Never marks changes as lost: they are in the working copy, were written, or the user chose to undo them.
    public void ReloadWith(byte[]? workingCopy, int goToPage)
    {
        WorkingCopy = workingCopy;
        Server.WorkingCopy = workingCopy;
        TextUnsaved &= workingCopy is not null;
        _ocrUnsaved = null;
        if (_hung)
        {
            _reloadPage = goToPage;
            ReloadInNewWebView(lost: false);
            return;
        }
        if (Control.CoreWebView2 is not { } core) return;
        if (Banner is "pagesUnsaved" or "pagesLocked") HideBanner();
        _errorPanel.Visible = false;
        ResetDocumentState(lost: false);
        _reloadPage = goToPage;
        Reloads++;
        core.Navigate(_initialUrl);
        UpdatePagesBanner();
    }

    // A save of the page order was written (F21): the written bytes become the reference, the page reloads them.
    public void CompletePagesSave(DocumentSnapshot written, int goToPage)
    {
        ArgumentNullException.ThrowIfNull(written);
        Document = written with { DocId = Document.DocId };
        Server.SetDocument(Document);
        Signed = DocumentCleaner.IsSigned(Document.Bytes);
        ReloadWith(null, goToPage);
    }

    // F30: the file as another program left it becomes the reference, as a written one does; the page shows it.
    public void ReloadFromDisk(DocumentSnapshot read, int goToPage)
    {
        ArgumentNullException.ThrowIfNull(read);
        Document = read with { DocId = Document.DocId };
        Server.SetDocument(Document);
        Signed = DocumentCleaner.IsSigned(Document.Bytes);
        SignedPagesAcknowledged = false; // F21: the consent was for the file read before
        ReloadWith(null, goToPage);
    }

    // pagesPolicy {locked, workingCopy} (F21): a signed document holds page gestures back until the user accepts; an
    // insertion not saved makes annotation tools unavailable in the page, like any page change.
    void PostPagesPolicy() => Post(new
    {
        v = 1,
        type = "pagesPolicy",
        seq = ++_policySeq,
        locked = Signed && !SignedPagesAcknowledged,
        workingCopy = WorkingCopy is not null,
        busy = PagesBusy,
    });

    // F21: the page is busy from a pageOrderRequest until it reloads or the host releases it; every page operation that
    // does not reload the tab releases it (finally).
    public bool PagesBusy { get; private set; }

    public void ReleasePagesBusy()
    {
        if (!PagesBusy || _disposed) return;
        PagesBusy = false;
        if (State == TabState.Ready) PostPagesPolicy();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // The page applied the last pagesPolicy sent since it loaded (test mode: pagesPolicyApplied).
    public bool PagesPolicyApplied => _policyApplied > 0 && _policyApplied == _policySeq;

    // F21: the page takes page and tool commands again: loaded, its policy applied, the annotation check done, nothing left to save
    // first. False after the timeout or once the tab is gone.
    public async Task<bool> WaitPagesFreeAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!(State == TabState.Ready && PagesPolicyApplied && !PagesBusy && !PagesChangesUnsaved && PagesTools is { Reason: not ("checking" or "unsaved") }))
        {
            if (_disposed || DateTime.UtcNow > until) return false;
            await Task.Delay(50).ConfigureAwait(true);
        }
        return true;
    }

    // A modification reported after the page gave its order (F21, defence in depth).
    public bool ModifiedSinceOrder => Changes.BeginSave() > _orderSeq;

    // Undo page changes asks first when other changes would be lost: reported by the page, or made before the pages changed.
    public bool HasChangesBesidesPages => _dirtyBeforePages || PagesTools?.Reason == "unsaved";

    // The user accepted to invalidate the signature: page gestures are no longer held back in this tab.
    public void AcknowledgeSignedPages()
    {
        SignedPagesAcknowledged = true;
        PostPagesPolicy();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---- Saving: saveRequest -> saveReady -> shared buffer -> saveWritten; the host writes, then saveCompleted. ----

    // True once if the engine stop lost this tab's changes (or if they are still unsaved and about to be lost).
    public bool TakeEngineLostChanges()
    {
        var lost = _engineLostChanges || HasChangesInPage;
        _engineLostChanges = false;
        return lost;
    }

    // Unsaved changes held by the page only (annotations, form values, page order): a crash or a reload loses them.
    bool HasChangesInPage => Changes.Dirty || PagesAltered || TextChanged;

    // Unsaved changes of the page are gone (reload, crash, engine stop): recorded, and they no longer make the tab modified.
    // An unsaved insertion (WorkingCopy) is kept by the host: the tab stays modified for it (F21).
    void LoseChanges()
    {
        if (HasChangesInPage) ChangesLost = true;
        Changes = new DirtyTracker();
        PagesAltered = false;
        _dirtyBeforePages = false;
    }

    public async Task<SaveBytes> RequestBytesAsync()
    {
        // One request at a time: a save right after Sign waits for the insertion (its resize is part of the change), otherwise
        // the save would take the validator's request and the page's signatureInserted would be refused.
        // The insertion always ends (answer, reset, close, or the host's deadline); a reload or close meanwhile is reported as such.
        if (_inserting is { } inserting)
        {
            var generationBefore = _generation;
            await inserting.Task.ConfigureAwait(true);
            if (_disposed) return new SaveBytes(null, "closed", 0);
            if (generationBefore != _generation) return new SaveBytes(null, "reloaded", 0);
        }
        if (_disposed) return new SaveBytes(null, "closed", 0);
        if (Control.CoreWebView2 is not { } core || State != TabState.Ready) return new SaveBytes(null, "noDocument", 0);
        if (_pending is not null || _inserting is not null || _pendingOrder is not null) return new SaveBytes(null, "busy", 0);
        var id = ++_requestId;
        var generation = _generation;
        var pending = _pending = new TaskCompletionSource<SaveBytes>();
        using var deadline = _requestDeadline = new CancellationTokenSource(RequestTimeout);
        try
        {
            _validator.BeginRequest(id);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { v = 1, type = "saveRequest", requestId = id, purpose = "save" }));
            var result = await pending.Task.WaitAsync(deadline.Token).ConfigureAwait(true);
            return result with { RequestId = id, Generation = generation };
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _validator.EndRequest();
            DisposeBuffer();
            Post(new { v = 1, type = "saveCompleted", requestId = id, ok = false }); // the page releases its bytes
            return new SaveBytes(null, e is OperationCanceledException ? "timeout" : "pdfjsError", 0, id, generation);
        }
        finally
        {
            _pending = null;
            _requestDeadline = null;
        }
    }

    // F21: the page order for purpose save | flatten | export | insert | rotate, through the same one-request-at-a-time
    // machine as the bytes of a save: pageOrderRequest -> pageOrderReady {count} -> shared buffer -> pageOrderWritten.
    // The entries are checked against the base's page count (PageOrder.Validate); anything else fails, nothing is written.
    public async Task<PageOrderResult> RequestPageOrderAsync(string purpose)
    {
        if (_inserting is { } inserting)
        {
            var generationBefore = _generation;
            await inserting.Task.ConfigureAwait(true);
            if (_disposed) return new PageOrderResult(null, "closed");
            if (generationBefore != _generation) return new PageOrderResult(null, "reloaded");
        }
        if (_disposed) return new PageOrderResult(null, "closed");
        if (Control.CoreWebView2 is not { } core || State != TabState.Ready) return new PageOrderResult(null, "noDocument");
        if (_pending is not null || _inserting is not null || _pendingOrder is not null) return new PageOrderResult(null, "busy");
        var id = ++_requestId;
        var generation = _generation;
        var pending = _pendingOrder = new TaskCompletionSource<PageOrderResult>();
        using var deadline = new CancellationTokenSource(RequestTimeout);
        try
        {
            _validator.BeginRequest(id);
            _orderPurpose = purpose;
            PagesBusy = true; // the page locks itself on this request, whatever it answers
            Changed?.Invoke(this, EventArgs.Empty);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { v = 1, type = "pageOrderRequest", requestId = id, purpose }));
            var result = await pending.Task.WaitAsync(deadline.Token).ConfigureAwait(true);
            return generation == _generation || result.Pages is null ? result : new PageOrderResult(null, "reloaded");
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (generation == _generation) _validator.EndRequest();
            DisposeBuffer();
            return new PageOrderResult(null, e is OperationCanceledException ? "timeout" : "pdfjsError");
        }
        finally
        {
            if (_pendingOrder == pending) _pendingOrder = null;
        }
    }

    void OnPageOrderReady(PageOrderReadyMessage m)
    {
        if (_pendingOrder is null || _environment is null || Control.CoreWebView2 is not { } core) return;
        _orderCount = m.Count;
        _orderSeq = Changes.BeginSave(); // every modified message before the list is included (messages are ordered)
        try
        {
            _buffer = _environment.CreateSharedBuffer((ulong)m.Count * 4);
            core.PostSharedBufferToScript(_buffer, CoreWebView2SharedBufferAccess.ReadWrite, JsonSerializer.Serialize(new { requestId = m.RequestId, kind = "pageOrder" }));
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException or OutOfMemoryException)
        {
            Log.Error($"tab {Origin}: page order buffer", e);
            DisposeBuffer();
            _validator.EndRequest();
            _pendingOrder.TrySetResult(new PageOrderResult(null, "pdfjsError"));
        }
    }

    void OnPageOrderWritten()
    {
        if (_pendingOrder is not { } pending || _buffer is not { } buffer) return;
        _buffer = null;
        try
        {
            var bytes = new byte[_orderCount * 4];
            using (var stream = buffer.OpenStream()) stream.ReadExactly(bytes);
            var pages = PageOrder.Read(bytes, _orderCount);
            int[] turned = [];
            if (_orderPurpose == "rotate") (pages, turned) = PageOrder.ReadTurned(pages);
            if (PageOrder.Validate(pages, NumPages ?? 0))
                pending.TrySetResult(new PageOrderResult(pages, null) { Turned = turned });
            else
            {
                Log.Write($"tab {Origin}: page order refused (out of bounds)");
                pending.TrySetResult(new PageOrderResult(null, "invalid"));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            Log.Error($"tab {Origin}: read page order", e);
            pending.TrySetResult(new PageOrderResult(null, "pdfjsError"));
        }
        finally
        {
            buffer.Dispose();
        }
    }

    // After the write: the dirty flag is cleared only if no change arrived during the save (sequence numbers); a successful save makes the written bytes the reference version.
    // Always tells the page the request is over (its id), whatever happened.
    public void CompleteSave(SaveBytes data, bool success, DocumentSnapshot? newReference)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.RequestId != 0) Post(new { v = 1, type = "saveCompleted", requestId = data.RequestId, ok = success && data.Generation == _generation });
        if (success && newReference is not null)
        {
            Document = newReference with { DocId = Document.DocId };
            Server.SetDocument(Document);
            Signed = DocumentCleaner.IsSigned(Document.Bytes);
            // An inserted PDF was in the page's bytes: it is now the saved version; its annotation tools are available again.
            var hadWorkingCopy = WorkingCopy is not null;
            WorkingCopy = null;
            Server.WorkingCopy = null;
            TextUnsaved = false;
            _ocrUnsaved = null;
            UpdatePagesBanner();
            if (hadWorkingCopy && data.Generation == _generation) PostPagesPolicy();
            // The page was reloaded while the file was being written: show what is now on disk, unless the reloaded page
            // already has new changes (never dropped silently: the user chooses).
            if (data.Generation != _generation)
            {
                if (!Dirty)
                {
                    Reload();
                    return;
                }
                ShowBanner("savedDuringReload", Strings.Format(Strings.SavedDuringReload, Title),
                    ("reload", Strings.ButtonReload, () =>
                    {
                        if (ConfirmDiscard?.Invoke() != false) Reload();
                    }), ("dismiss", Strings.ButtonDismiss, HideBanner));
            }
        }
        if (data.Generation == _generation) Changes.CompleteSave(data.Token, success);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Before a close treats the tab as clean: the page reports any change not reported yet, then answers "checked" (messages
    // are ordered). True = modified, or no answer within 2 s (the user is asked rather than a change lost).
    public async Task<bool> CheckModifiedAsync()
    {
        if (Inserting) return true; // a signature being inserted is a change: closing asks first
        if (State != TabState.Ready || Dirty) return Dirty;
        // A check already waiting (tab close and window close at once) is shared: a second one would leave the first unanswered.
        var answer = _checked;
        if (answer is null)
        {
            answer = _checked = new TaskCompletionSource();
            Post(new { v = 1, type = "checkModified", seq = ++_checkSeq });
        }
        try
        {
            await answer.Task.WaitAsync(CheckTimeout).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            Log.Write($"tab {Origin}: no answer to checkModified");
            return true;
        }
        finally
        {
            if (_checked == answer) _checked = null;
        }
        return Dirty;
    }

    // F7: the page inserts the image served at url (/signature/<opaque id>); not during a save handshake (one request at a time).
    // size: points, computed by the host (SignatureSize.Default).
    public bool InsertSignature(string url, (double Width, double Height) size)
    {
        if (State != TabState.Ready || PagesBusy || _pending is not null || _inserting is not null || _pendingOrder is not null) return false;
        var id = ++_requestId;
        _validator.BeginRequest(id);
        var inserting = _inserting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = _insertDeadline = new CancellationTokenSource();
        Ui.Run(() => ExpireInsertAsync(inserting, deadline.Token));
        Post(new { v = 1, type = "insertSignature", requestId = id, url, widthPt = size.Width, heightPt = size.Height,
            maxWidthPt = Signatures.SignatureSize.WidthPt, maxHeightPt = Signatures.SignatureSize.MaxHeightPt });
        return true;
    }

    // A signature insertion is in progress (counts as a change for the close and shutdown checks).
    public bool Inserting => _inserting is not null;

    // A page that never answers must not block later signatures and saves: the request ends after InsertTimeout.
    async Task ExpireInsertAsync(TaskCompletionSource inserting, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(InsertTimeout, cancellation).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_inserting != inserting || _disposed) return;
        Log.Write($"tab {Origin}: no answer to insertSignature");
        _validator.EndRequest();
        EndInsert();
        SignatureFailed?.Invoke();
    }

    // Cleared before completion: a save waiting for the insertion must find the tab free.
    void EndInsert()
    {
        var inserting = _inserting;
        _inserting = null;
        _insertDeadline?.Cancel();
        _insertDeadline?.Dispose();
        _insertDeadline = null;
        inserting?.TrySetResult();
    }

    // F11: reopen at the last page read (sent once pdf.js knows the fingerprint).
    public void GoToPage(int page) => Post(new { v = 1, type = "goToPage", page });

    void Post(object message)
    {
        if (_disposed) return;
        try
        {
            Control.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Error($"tab {Origin}: post", e);
        }
    }

    void OnSaveReady(SaveReadyMessage m)
    {
        if (_pending is null || _environment is null || Control.CoreWebView2 is not { } core) return;
        _saveToken = Changes.BeginSave(); // every modification received so far is in these bytes (messages are ordered)
        _saveSize = m.Size;
        try
        {
            _requestDeadline?.CancelAfter(RequestTimeout + TimeSpan.FromSeconds((double)m.Size / BytesPerSecondAtLeast));
            _buffer = _environment.CreateSharedBuffer((ulong)m.Size);
            core.PostSharedBufferToScript(_buffer, CoreWebView2SharedBufferAccess.ReadWrite, JsonSerializer.Serialize(new { requestId = m.RequestId }));
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException or OutOfMemoryException)
        {
            Log.Error($"tab {Origin}: shared buffer", e);
            DisposeBuffer();
            _pending.TrySetResult(new SaveBytes(null, "tooLarge", 0)); // the caller's CompleteSave sends saveCompleted with the id
        }
    }

    async void OnSaveWritten()
    {
        if (_pending is not { } pending || _buffer is not { } buffer) return;
        _buffer = null; // owned here: a reset or close while the copy runs cannot dispose it under the reader
        var bytes = new byte[_saveSize];
        var token = _saveToken;
        try
        {
            using var stream = buffer.OpenStream();
            // A big copy must not freeze the window.
            if (bytes.Length > ReadOffUiThreshold)
                await Task.Run(() => stream.ReadExactly(bytes)).ConfigureAwait(true);
            else
                stream.ReadExactly(bytes);
            pending.TrySetResult(new SaveBytes(bytes, null, token));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Error($"tab {Origin}: read shared buffer", e);
            pending.TrySetResult(new SaveBytes(null, "pdfjsError", 0));
        }
        finally
        {
            buffer.Dispose();
        }
    }

    // pdf.js saves an attachment through a blob: URL of this origin; the host chooses the file. Anything else: cancelled.
    void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (AttachmentTarget is not { } target || !e.DownloadOperation.Uri.StartsWith("blob:" + Origin + "/", StringComparison.Ordinal))
        {
            e.Cancel = true;
            return;
        }
        // F21: pdf.js's own "Export selected…" downloads under the document's name; the host exports instead.
        if (IsDocumentName(System.IO.Path.GetFileName(e.ResultFilePath)))
        {
            e.Cancel = true;
            Log.Write($"tab {Origin}: download under the document's name refused");
            return;
        }
        var deferral = e.GetDeferral();
        e.Handled = true; // no browser download UI
        var suggested = string.Concat(System.IO.Path.GetFileName(e.ResultFilePath).Where(c => !System.IO.Path.GetInvalidFileNameChars().Contains(c)));
        Host.BeginInvoke(() =>
        {
            try
            {
                if (target(suggested.Length > 0 ? suggested : "attachment") is { } path)
                    e.ResultFilePath = path;
                else
                    e.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    // "doc.pdf", or the name the browser makes unique in the downloads folder ("doc (1).pdf").
    bool IsDocumentName(string name)
    {
        if (string.Equals(name, Title, StringComparison.OrdinalIgnoreCase)) return true;
        var stem = System.IO.Path.GetFileNameWithoutExtension(Title);
        var extension = System.IO.Path.GetExtension(Title);
        if (!name.StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(")" + extension, StringComparison.OrdinalIgnoreCase)) return false;
        var number = name[(stem.Length + 2)..^(extension.Length + 1)];
        return number.Length > 0 && number.All(char.IsAsciiDigit);
    }

    void DisposeBuffer()
    {
        _buffer?.Dispose();
        _buffer = null;
    }

    // ---- Crashes ----

    void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Write($"tab {Origin}: process failed {e.ProcessFailedKind} {e.Reason}");
        var kind = Enum.TryParse<ProcessFailureKind>(e.ProcessFailedKind.ToString(), out var k) ? k : ProcessFailureKind.UnknownProcessExited;
        var reason = Enum.TryParse<ProcessFailureReason>(e.Reason.ToString(), out var r) ? r : ProcessFailureReason.Unexpected;
        Decide(kind, reason);
        // Outside the WebView2 event: the watch calls into WebView2.
        if (kind == ProcessFailureKind.RenderProcessUnresponsive) Host.BeginInvoke(() => Ui.Run(WatchHangAsync));
    }

    // A failure reported by WebView2, or a hang still unanswered (WatchHangAsync).
    void Decide(ProcessFailureKind kind, ProcessFailureReason reason)
    {
        var now = DateTimeOffset.UtcNow;
        _renderCrashes.RemoveAll(t => now - t > CrashPolicy.RenderCrashWindow); // only the policy window matters
        if (kind == ProcessFailureKind.RenderProcessUnresponsive)
        {
            // Reports come every HangCheckInterval while hung: a longer gap means the page recovered in between.
            if (now - _lastUnresponsive > TimeSpan.FromSeconds(30)) _unresponsive = 0;
            _lastUnresponsive = now;
            _unresponsive++;
            _hung = true;
        }
        // A hang ends with its renderer (a GPU or utility exit leaves it in place).
        // The banner it covered is not brought back: a reload or an error panel follows.
        if (kind is ProcessFailureKind.RenderProcessExited or ProcessFailureKind.BrowserProcessExited)
        {
            _hung = false;
            _unresponsive = 0;
            _coveredBanner = null;
        }
        // Only changes that live in the page are lost; an unsaved insertion (WorkingCopy) is reloaded (F21).
        var decision = CrashPolicy.Decide(kind, reason, new CrashHistory(now, _renderCrashes, _unresponsive, [], HasChangesInPage));
        var message = decision.Message switch
        {
            CrashMessage.OutOfMemory => Strings.CrashOutOfMemory,
            CrashMessage.LaunchFailed => Strings.CrashLaunchFailed,
            _ => Strings.CrashGeneric,
        };
        if (decision.UnsavedChangesLost) message += " " + Strings.CrashUnsavedLost;
        switch (decision.Action)
        {
            case CrashAction.ReloadTab:
                _renderCrashes.Add(now);
                Host.BeginInvoke(() =>
                {
                    Reload();
                    ShowBanner("crashReloaded", Strings.Format(Strings.CrashReloaded, message), ("dismiss", Strings.ButtonDismiss, HideBanner));
                });
                break;
            case CrashAction.ShowErrorPanel:
                _renderCrashes.Add(now);
                LoseChanges();
                Fail("crashed");
                HideBannerUnlessAsking();
                Banner = "crashed";
                ShowErrorPanel(Strings.Format(Strings.CrashFailed, message));
                break;
            case CrashAction.ShowUnresponsiveBanner:
                if (Banner == "unresponsive") break; // already shown: not rebuilt under the user's pointer
                _coveredBanner = _shownBanner is { } shown && shown.Kind == Banner ? shown : null;
                ShowBanner("unresponsive", Strings.Unresponsive, ("wait", Strings.ButtonWait, () =>
                {
                    _unresponsive = 0;
                    HideHangBanner();
                }), ("reload", Strings.ButtonReload, ReloadHungAsked));
                break;
            case CrashAction.RecreateEnvironmentAndReloadAll or CrashAction.GiveUp:
                // Every tab lost its browser process; the window decides whether to recreate the environment.
                _engineLostChanges |= HasChangesInPage;
                LoseChanges();
                Fail(Windowing.Session.EngineFailure);
                HideBannerUnlessAsking();
                Banner = "crashed";
                ShowErrorPanel(Strings.EngineStopped, retry: false);
                EngineStopped?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    // Reload of the hang banner (F5: unsaved changes are confirmed first). While the question is open the banner stays, its
    // button being on the stack; if the page answered meanwhile, a Cancel hides it then.
    void ReloadHungAsked()
    {
        bool reload;
        _askingHungReload = true;
        try
        {
            reload = !Dirty || ConfirmDiscard?.Invoke() != false;
        }
        finally
        {
            _askingHungReload = false;
        }
        if (State == TabState.Failed)
        {
            // The renderer or the engine ended while the question was open: only the error panel stays.
            if (_shownBanner?.Kind != "unresponsive") return;
            var kind = Banner;
            HideBanner();
            Banner = kind;
        }
        else if (reload)
            Reload();
        else if (!_hung && _shownBanner?.Kind == "unresponsive") HideHangBanner();
    }

    // Before an error panel: no banner above it, except the hang banner whose question is open (its button is on the stack).
    void HideBannerUnlessAsking()
    {
        if (!_askingHungReload) HideBanner();
    }

    // Id: the button's name for the test hook bannerAction (dismiss, reload, wait, save, undoPages, removeOcr, flatten).
    void ShowBanner(string kind, string text, params (string Id, string Label, Action Click)[] buttons)
    {
        Banner = kind;
        _shownBanner = (kind, text, buttons);
        _bannerText = text;
        _banner.SuspendLayout();
        ClearControls(_banner);
        _bannerActions.Clear();
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        flow.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(3, 8, 12, 3) });
        foreach (var (id, label, click) in buttons)
        {
            var b = GraphiteDialog.Themed(new BannerButton(), label);
            b.Name = id;
            b.Click += (_, _) => click();
            flow.Controls.Add(b);
            _bannerActions[id] = click;
        }
        FileDrops.AcceptTree(flow, OnNativeDrop);
        _banner.Controls.Add(flow);
        _banner.Visible = !(kind == "redact" && !_bannerActions.ContainsKey("redactCancel")); // F29: the ribbon has a tab for the marking; the banner stays only for the progress of the copy
        _banner.ResumeLayout();
    }

    // Buttons of the banner and the error panel in Graphite (F18); standard buttons in high contrast.
    static Button ThemedButton(string text) => GraphiteDialog.ThemedButton(text);

    // Removed controls are disposed (their handles would otherwise live as long as the tab); later when possible, since the
    // banner's own button may be the caller (Dismiss).
    static void ClearControls(Control parent)
    {
        var old = parent.Controls.Cast<Control>().ToList();
        parent.Controls.Clear();
        void DisposeOld()
        {
            foreach (var c in old) c.Dispose();
        }
        if (parent.IsHandleCreated)
            parent.BeginInvoke(DisposeOld);
        else
            DisposeOld();
    }

    // F14 notices after a written save, never a box: not cleaned, each time; kept incremental (signed or encrypted),
    // the first time only. A more important banner (crash, reload, saved during reload) is not replaced.
    public void ShowSaveNotice(CleanOutcome outcome)
    {
        var ours = Banner is "none" or "saveNotCleaned" or "saveIncremental";
        if (outcome == CleanOutcome.NotCleaned && ours)
            ShowBanner("saveNotCleaned", Strings.SaveNotCleaned, ("dismiss", Strings.ButtonDismiss, HideBanner));
        else if (outcome == CleanOutcome.KeptIncremental && ours && !_incrementalNoticeShown)
        {
            _incrementalNoticeShown = true;
            ShowBanner("saveIncremental", Strings.SaveIncremental, ("dismiss", Strings.ButtonDismiss, HideBanner));
        }
        else if (outcome == CleanOutcome.Cleaned && Banner == "saveNotCleaned") HideBanner();
    }

    // The banner's Dismiss button (test mode: dismissBanner).
    public void DismissBanner() => HideBanner();

    // Test mode (bannerAction): a click on a button of the current banner by id. False when there is none.
    public bool ClickBanner(string id)
    {
        if (!_banner.Visible || !_bannerActions.TryGetValue(id, out var click)) return false;
        click();
        return true;
    }

    public IReadOnlyList<string> BannerButtons => _banner.Visible ? [.. _bannerActions.Keys] : [];

    // The banner's message as shown (test mode reports it).
    public string BannerText => _banner.Visible ? _bannerText : "";

    void HideBanner()
    {
        Banner = "none";
        _shownBanner = null;
        _bannerText = "";
        _banner.Visible = false;
        _bannerActions.Clear();
        ClearControls(_banner);
    }

    // F21: pagesUnsaved while page changes are not saved; never over a more important banner (crash, reload).
    void UpdatePagesBanner()
    {
        if (RedactMode)
        {
            if (!Redacting) ShowRedact(); // F28: its banner stays as long as something is marked
            return;
        }
        if (TextMode)
        {
            ShowTextMode(); // F24: its banner also offers Save and Undo
            return;
        }
        if (PagesChangesUnsaved)
        {
            if (s_minorBanners.Contains(Banner) && Banner != "pagesUnsaved") ShowPagesUnsaved();
        }
        else if (Banner == "pagesUnsaved") HideBanner();
    }

    void ShowPagesUnsaved() => ShowBanner("pagesUnsaved", _ocrUnsaved ?? (TextUnsaved ? Strings.TextUnsaved : Strings.PagesUnsaved),
        ("save", Strings.ButtonSave, () => SaveRequested?.Invoke()),
        _ocrUnsaved is not null && !_ocrOverChanges
            ? ("removeOcr", Strings.ButtonUndoOcr, () => UndoPageChangesRequested?.Invoke())
            : ("undoPages", TextUnsaved && _ocrUnsaved is null ? Strings.ButtonUndoTextChanges : Strings.ButtonUndoPageChanges, () => UndoPageChangesRequested?.Invoke()));

    // A page gesture refused by the page (pagesBlocked): the reason, at most once every 5 s, never a box.
    void ShowPagesLocked(string reason)
    {
        if (reason == "checking") return; // a few tens of ms after loading: no banner
        var now = DateTime.UtcNow;
        if (now - _lastPagesLocked < PagesLockedInterval || !s_minorBanners.Contains(Banner))
        {
            Log.Write($"tab {Origin}: page gesture refused ({reason})");
            return;
        }
        _lastPagesLocked = now;
        if (reason == "annotated")
            ShowBanner("pagesLocked", Strings.PagesLockedAnnotated,
                ("flatten", Strings.ButtonFlattenSaveAs, () => FlattenRequested?.Invoke()),
                ("dismiss", Strings.ButtonDismiss, HideBanner));
        else if (reason == "password")
            ShowBanner("pagesLocked", Strings.PagesLockedPassword, ("dismiss", Strings.ButtonDismiss, HideBanner));
        else
            ShowBanner("pagesLocked", Strings.PagesLockedUnsaved,
                ("save", Strings.ButtonSave, () => SaveRequested?.Invoke()),
                ("dismiss", Strings.ButtonDismiss, HideBanner));
    }

    void ShowErrorPanel(string text, bool retry = true)
    {
        ClearControls(_errorPanel);
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown };
        flow.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(600, 0) });
        if (retry)
        {
            var b = ThemedButton(Strings.ButtonRetry);
            b.Click += (_, _) => Reload();
            flow.Controls.Add(b);
        }
        FileDrops.AcceptTree(flow, OnNativeDrop);
        _errorPanel.Controls.Add(flow);
        _errorPanel.Visible = true;
        _errorPanel.BringToFront();
    }

    // The give-up text of the engine panel (the policy stopped recreating it).
    public void ShowEngineGaveUp() => ShowErrorPanel(Strings.EngineGaveUp, retry: false);

    void OnRequest(CoreWebView2Environment env, CoreWebView2WebResourceRequestedEventArgs e)
    {
        // Never throw into the WebView2 callback: any failure becomes a 404.
        try
        {
            var r = e.Request;
            var headers = r.Headers.Contains("Range") ? new Dictionary<string, string> { ["Range"] = r.Headers.GetHeader("Range") } : null;
            var response = Server.Handle(new WebRequest(r.Method, r.Uri, headers));
            var headerText = string.Join("\r\n", response.Headers.Select(h => h.Key + ": " + h.Value));
            e.Response = env.CreateWebResourceResponse(response.Body, response.StatusCode, ReasonPhrase(response.StatusCode), headerText);
        }
        catch (Exception ex)
        {
            Log.Error($"tab {Origin}: request handler", ex);
            try
            {
                e.Response = env.CreateWebResourceResponse(null, 404, ReasonPhrase(404), "X-Content-Type-Options: nosniff");
            }
            catch (Exception inner) when (inner is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        }
    }

    static string ReasonPhrase(int status) => status switch { 200 => "OK", 405 => "Method Not Allowed", _ => "Not Found" };

    // Only the tab's own viewer URL loads (S2).
    void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_navigation.Decide(e.Uri, e.IsUserInitiated) == NavigationVerdict.Allow) return;
        // The viewer itself never leaves: only a link opened as a new window (anchor target=_blank) is offered outside.
        e.Cancel = true;
        Log.Write($"tab {Origin}: navigation blocked");
    }

    void Navigate(string url, bool userInitiated)
    {
        var verdict = _navigation.Decide(url, userInitiated);
        if (verdict == NavigationVerdict.OfferExternalOpen)
            Host.BeginInvoke(() => ExternalLink?.Invoke(this, (url, userInitiated))); // no modal inside the WebView2 event
        else if (verdict == NavigationVerdict.Block) Log.Write($"tab {Origin}: navigation blocked");
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json;
        try
        {
            json = e.WebMessageAsJson;
        }
        catch (ArgumentException)
        {
            json = "";
        }
        var result = _validator.Validate(json, e.Source);
        var attached = AttachedPaths(e);
        // S1: files come only as objects attached by WebView2, and only with filesDropped.
        if (result.Message is { } accepted && !DroppedFiles.Accepts(accepted, attached))
        {
            result = BridgeResult.Reject("attached objects");
            // A real drop refused for its network files: the user is told (nothing was opened, no file was touched).
            if (accepted is FilesDroppedMessage && DroppedFiles.NetworkPaths(attached) is > 0 and var network)
                PageFilesDropped?.Invoke(this, new PageDrop([], network));
        }
        switch (result.Message)
        {
            case FilesDroppedMessage:
                PageFilesDropped?.Invoke(this, new PageDrop(DroppedFiles.Paths(attached)!, 0));
                break;
            case LoadedMessage m:
                NumPages = m.NumPages;
                Fingerprint = m.Fingerprint;
                State = TabState.Ready;
                Changed?.Invoke(this, EventArgs.Empty);
                // F21: a signed document holds page gestures back until the user accepts.
                PostPagesPolicy();
                if (_reloadPage is { } page)
                {
                    _reloadPage = null;
                    if (page > 1) GoToPage(page);
                }
                else
                    Loaded?.Invoke(this, m.Fingerprint);
                if (TextMode) TextModeReloaded?.Invoke();
                break;
            case TextModeRequestMessage or TextPickMessage or TextStateMessage or TextRefusedMessage or TextApplyMessage or TextWrittenMessage or TextVerifiedMessage:
                OnTextMessage(result.Message);
                break;
            case RedactRequestMessage or RedactMarksMessage or RedactPrintMessage or RedactPageReadyMessage or RedactPageWrittenMessage or RedactPageFailedMessage or RedactFoundMessage or RedactCheckedMessage:
                OnRedactMessage(result.Message);
                break;
            case PagesStateMessage m:
                if (m.Altered && !PagesAltered) _dirtyBeforePages = Changes.Dirty;
                PagesAltered = m.Altered;
                UpdatePagesBanner();
                Changed?.Invoke(this, EventArgs.Empty);
                break;
            case PagesToolsMessage m:
                PagesTools = new PagesToolsState(m.Level, m.Reason);
                Changed?.Invoke(this, EventArgs.Empty);
                break;
            case PagesBlockedMessage m:
                ShowPagesLocked(m.Reason);
                break;
            case PagesGuardMessage:
                PagesGuard?.Invoke(this, EventArgs.Empty);
                break;
            case SaveFirstMessage m:
                SaveFirstRequested?.Invoke(this, m.Action);
                break;
            case PagesMenuMessage m:
                PagesMenuRequested?.Invoke(this, new Point(m.X, m.Y));
                break;
            case PagesMenuDismissMessage:
                PagesMenuDismissed?.Invoke(this, EventArgs.Empty);
                break;
            case AnnotateBlockedMessage:
                if (PagesChangesUnsaved && s_minorBanners.Contains(Banner)) ShowPagesUnsaved();
                break;
            case InsertRequestMessage m:
                InsertRequested?.Invoke(this, m.After);
                break;
            case ExportRequestMessage m:
                ExportRequested?.Invoke(this, m.Count);
                break;
            case RotateRequestMessage m:
                RotateRequested?.Invoke(this, m.Turns);
                break;
            case CombineRequestMessage:
                CombineRequested?.Invoke(this, EventArgs.Empty);
                break;
            case PasswordRequestMessage:
                PasswordRequested?.Invoke(this, EventArgs.Empty);
                break;
            case OcrRequestMessage:
                OcrRequested?.Invoke(this, EventArgs.Empty);
                break;
            case OcrPageReadyMessage m:
                OnOcrPageReady(m);
                break;
            case OcrPageWrittenMessage:
                OnOcrPageWritten();
                break;
            case OcrPageFailedMessage m:
                EndOcrPage(m.Reason);
                break;
            case PagesPolicyAppliedMessage m:
                if (m.Seq <= _policySeq) _policyApplied = Math.Max(_policyApplied, m.Seq);
                Changed?.Invoke(this, EventArgs.Empty);
                break;
            case PageOrderReadyMessage m:
                OnPageOrderReady(m);
                break;
            case PageOrderWrittenMessage:
                OnPageOrderWritten();
                break;
            case PageOrderFailedMessage m:
                DisposeBuffer();
                _pendingOrder?.TrySetResult(new PageOrderResult(null, m.Reason));
                break;
            case LoadFailedMessage m:
                Fail(m.Reason);
                break;
            case ModifiedMessage m:
                Changes.Modified(m.Seq);
                Changed?.Invoke(this, EventArgs.Empty);
                break;
            case SignatureInsertedMessage m:
                EndInsert();
                if (!m.Ok)
                {
                    Log.Write($"tab {Origin}: signature not inserted");
                    SignatureFailed?.Invoke();
                }
                break;
            case CheckedMessage m:
                if (m.Seq == _checkSeq) _checked?.TrySetResult();
                break;
            case SaveReadyMessage m:
                OnSaveReady(m);
                break;
            case SaveWrittenMessage:
                OnSaveWritten();
                break;
            case SaveFailedMessage m:
                DisposeBuffer();
                _pending?.TrySetResult(new SaveBytes(null, m.Reason, 0));
                break;
            case PrefMessage m:
                PreferenceChanged?.Invoke(this, m);
                break;
            case LastPageMessage m:
                LastPage = m.Page;
                break;
            case ViewStateMessage m:
                OnViewState(m);
                break;
            case null:
                RejectedMessages++;
                LogRejected(result.Error);
                if (_validator.VersionMismatch) Fail("version");
                break;
        }
    }

    // The path of each attached object, null for one that is not a file. Unreadable: none (a filesDropped is then refused).
    IReadOnlyList<string?> AttachedPaths(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            return e.AdditionalObjects is { } objects ? [.. objects.Select(o => (o as CoreWebView2File)?.Path)] : [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            Log.Error($"tab {Origin}: attached objects", ex);
            return [];
        }
    }

    void Fail(string reason)
    {
        State = TabState.Failed;
        FailureReason = reason;
        Log.Write($"tab {Origin}: failed ({reason})");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    void LogRejected(string? error)
    {
        var now = DateTime.UtcNow;
        if (now - _rejectWindowStart > TimeSpan.FromMinutes(1))
        {
            _rejectWindowStart = now;
            _rejectLogsInWindow = 0;
        }
        if (++_rejectLogsInWindow <= MaxRejectLogsPerMinute) Log.Write($"tab {Origin}: bridge message rejected ({error})");
    }

    // Closing the controller frees the tab's renderer (F2).
    public void Dispose()
    {
        _disposed = true;
        _pending?.TrySetResult(new SaveBytes(null, "closed", 0));
        _pendingOrder?.TrySetResult(new PageOrderResult(null, "closed"));
        CancelOcr();
        EndOcrPage("closed");
        CancelRedact();
        EndRedactRequests();
        EndInsert();
        DisposeBuffer();
        ResetTextEdit();
        EndTextCommit(false);
        Control.Dispose();
        Host.Dispose();
    }
}
