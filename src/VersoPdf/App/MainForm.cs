using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using VersoPdf.Documents;
using VersoPdf.Localization;
using VersoPdf.Resilience;
using VersoPdf.Startup;
using VersoPdf.Theme;
using VersoPdf.Web;
using VersoPdf.Windowing;

namespace VersoPdf.App;

// InstanceHandle: the single-instance guard, stopped when the window closes (pipe first, then mutex).
public sealed record StartupOptions(IReadOnlyList<string> Files, string DataRoot, string Language, ITestModeExtension? TestMode,
    IUserPrompt Prompt, FileInbox Inbox, IDisposable? InstanceHandle = null);

// One window, one tab per document (F2), placement restored per PC (F9), saving (F5), preferences (F11).
public sealed partial class MainForm : Form
{
    static readonly TimeSpan UiAckTimeout = TimeSpan.FromSeconds(3);
    readonly StartupOptions _options;
    readonly DocumentRegistry _registry = new();
    readonly SafeFileWriter _writer = new(new RealFileSystem());
    readonly ExternalLinkHandler _links;
    readonly List<DocumentTab> _tabs = [];
    readonly List<DateTimeOffset> _recreations = [];
    readonly Dictionary<string, int> _lastPages;
    readonly SemaphoreSlim _openLock = new(1, 1);
    readonly SettingsStore _settings;
    readonly TabStrip _strip = new() { Dock = DockStyle.Top };
    readonly Panel _content = new() { Dock = DockStyle.Fill };
    readonly LinkLabel _emptyHint = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    readonly RecentFiles _recent;
    UiPreferences _preferences;
    Task<CoreWebView2Environment?>? _environment;
    TaskCompletionSource? _browserExited;
    string? _bridgeScript;
    Placement _logicalPlacement; // what is saved; the only placement of the hidden test window
    int _active = -1;
    volatile bool _closing;
    bool _recovering, _closeConfirmed, _confirmingClose;
    readonly ShutdownAgreement _shutdown = new();

    public MainForm(StartupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        // Production: settings under Product.LocalDataDir; test mode: inside its own data root.
        // Parsed once, written off the UI thread by a single writer.
        _settings = new SettingsStore(options.TestMode is null ? SettingsStore.DefaultPath : Path.Combine(options.DataRoot, "settings.json"), background: true);
        _preferences = _settings.LoadPreferences();
        _lastPages = _settings.LoadLastPages().ToDictionary(e => e.Fingerprint, e => e.Page, StringComparer.Ordinal);
        _recent = new RecentFiles(_settings.LoadRecentFiles());
        _restoreSession = _settings.LoadRestoreSession();
        Icon = LoadAppIcon();
        _links = new ExternalLinkHandler(text => options.Prompt.ConfirmExternal(this, text), options.TestMode?.ExternalLauncher ?? new ShellLauncher());
        Ui.Report = _ => ShowError(Strings.ErrorUnexpected);
        _logicalPlacement = WindowPlacement.Fix(_settings.LoadPlacement(), NativeWindows.Screens());
        StartPosition = FormStartPosition.Manual;
        var size = NativeWindows.ToRectangle(_logicalPlacement.Bounds).Size;
        if (HiddenTestWindow)
        {
            // Outside every monitor, set before the handle exists: E2E runs never draw on the desktop.
            var all = Screen.AllScreens.Select(s => s.Bounds).Aggregate(Rectangle.Union);
            Bounds = new Rectangle(new Point(all.Right + 200, all.Bottom + 200), size);
        }
        else
        {
            Bounds = NativeWindows.ToRectangle(_logicalPlacement.Bounds);
            // Started minimized (shortcut "Run: Minimized"): minimized, but a maximized placement is restored maximized (OnShown).
            WindowState = NativeWindows.StartedMinimized() ? FormWindowState.Minimized
                : _logicalPlacement.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        }
        AllowDrop = true;
        // F18: Graphite surfaces; the menus are drawn by GraphiteRenderer (ToolStripManager.Renderer).
        if (Graphite.Applied)
        {
            BackColor = Graphite.Canvas;
            ForeColor = Graphite.Text;
            _content.BackColor = Graphite.Canvas;
            _emptyHint.BackColor = Graphite.Canvas;
            _emptyHint.ForeColor = Graphite.Muted;
            _emptyHint.LinkColor = Graphite.Accent;
            _emptyHint.ActiveLinkColor = Graphite.Accent;
            _emptyHint.VisitedLinkColor = Graphite.Accent;
        }
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        BuildLayout();
        UpdateView();
    }

    public IReadOnlyList<DocumentTab> Tabs => _tabs;
    public int ActiveTabIndex => _active;
    public string SettingsPath => _settings.Path;

    // Null-safe: the Form base constructor reads CreateParams before _options is set (the handle is created later, at Show).
    bool HiddenTestWindow => _options?.TestMode is { WindowVisible: false };

    // Hidden test window: never activated, no taskbar button (WS_EX_TOOLWINDOW keeps Process.MainWindowHandle working,
    // unlike ShowInTaskbar = false which adds an owner window).
    protected override bool ShowWithoutActivation => HiddenTestWindow;

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x80;
            var cp = base.CreateParams;
            if (HiddenTestWindow) cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    void BuildLayout()
    {
        BuildSignMenu();
        _emptyHint.Text = Strings.EmptyWindowHint;
        _emptyHint.LinkClicked += (_, _) => OpenWithDialog();
        _content.Controls.Add(_emptyHint);
        BuildRibbon(); // F29: the only bar
        Controls.Add(_content);
        Controls.Add(_status);
        Controls.Add(_strip);
        Controls.Add(_ribbon);
        _strip.TabSelected += (_, i) => ActivateTab(i);
        _strip.TabCloseRequested += (_, i) => CloseTab(i);
        // Drops on the bar, tab strip and empty window; on a document: DocumentTab.FilesDropped (its panels) and PageFilesDropped (F12).
        foreach (var c in new Control[] { this, _content, _emptyHint, _strip }) FileDrops.Accept(c, OpenDropped);
        FileDrops.AcceptTree(_ribbon, OpenDropped);
        FileDrops.AcceptTree(_status, OpenDropped);
    }

    // Outside the OLE callback and the WebView2 event: an error box must not run inside the drop.
    void OpenDropped(IReadOnlyList<string> files) => BeginInvoke(() => Ui.Run(() => OpenFilesAsync(files)));

    readonly HashSet<DocumentTab> _pageDropsOpening = [];
    readonly Dictionary<DocumentTab, DateTime> _networkDropNotices = [];
    static readonly TimeSpan NetworkDropNoticeInterval = TimeSpan.FromSeconds(5);

    // F12, drop on the page: a drop with network or device paths was refused by DroppedFiles before any file access (one message
    // says why); a new drop on a tab whose previous drop is still opening is ignored (a page cannot queue unbounded work).
    void OpenPageDrop(DocumentTab tab, PageDrop drop)
    {
        if (!_pageDropsOpening.Add(tab))
        {
            Log.Write($"tab {tab.Origin}: drop ignored, the previous one is still opening");
            return;
        }
        BeginInvoke(() => Ui.Run(async () =>
        {
            try
            {
                if (drop.Refused > 0) NotifyNetworkDrop(tab, drop.Refused);
                await OpenFilesAsync(drop.Paths).ConfigureAwait(true);
            }
            finally
            {
                _pageDropsOpening.Remove(tab);
            }
        }));
    }

    // At most one DropNetworkRefused box every 5 s per tab: a page cannot pile up boxes; later refusals are only logged.
    void NotifyNetworkDrop(DocumentTab tab, int refused)
    {
        var now = DateTime.UtcNow;
        if (_networkDropNotices.TryGetValue(tab, out var last) && now - last < NetworkDropNoticeInterval)
        {
            Log.Write($"tab {tab.Origin}: drop with {refused} network file(s) refused");
            return;
        }
        _networkDropNotices[tab] = now;
        ShowError(Strings.Format(Strings.DropNetworkRefused, refused));
    }

    // F16: the embedded icon with all its sizes (WinForms picks the small and large ones for the DPI); also the exe's ApplicationIcon.
    static Icon LoadAppIcon()
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream(Product.IconResource) ?? throw new InvalidOperationException(Product.IconResource + " missing");
        return new Icon(stream);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (HiddenTestWindow) NativeWindows.DisableTransitions(Handle);
        if (Graphite.Applied)
        {
            var failed = NativeWindows.UseDarkTitleBar(Handle, Graphite.ToColorRef(Graphite.Title), Graphite.ToColorRef(Graphite.TitleText), Graphite.ToColorRef(Graphite.Separator));
            if (failed.Count > 0) Log.Write("title bar colours not set: " + string.Join(", ", failed));
        }
    }

    // Windows high contrast turned on or off while running: the theme follows at the next start (F18).
    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color
            && Graphite.ShouldApply(SystemInformation.HighContrast) != Graphite.Applied)
            Log.Write("high contrast changed: the theme follows at the next start");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _options.TestMode?.Attach(this);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (!HiddenTestWindow && WindowState == FormWindowState.Minimized && _logicalPlacement.Maximized) NativeWindows.SetRestoresToMaximized(Handle);
        _environment = CreateEnvironmentAsync();
        // F20: the last session, then the startup files; takes the open lock at once, before forwarded files are accepted.
        Ui.Run(OpenStartupAsync);
        _options.Inbox.Attach(AcceptForwarded);
    }

    // Files forwarded by later launches (pipe thread, F1). True only once the UI thread has taken them;
    // a closing or hung window answers false, so the client retries (and may become the next primary).
    bool AcceptForwarded(IReadOnlyList<string> files)
    {
        if (_closing || IsDisposed) return false;
        if (!InvokeRequired)
        {
            // Files queued before the window existed, replayed by Inbox.Attach on the UI thread: already acknowledged.
            Ui.Run(() => OpenFilesAsync(files));
            return true;
        }
        var taken = new TaskCompletionSource();
        var state = new System.Runtime.CompilerServices.StrongBox<int>(0); // 0 pending, 1 taken by the UI, 2 abandoned (refused)
        try
        {
            BeginInvoke(() =>
            {
                if (_closing || Interlocked.CompareExchange(ref state.Value, 1, 0) != 0) return; // too late: the client was refused
                taken.TrySetResult();
                BringForward(); // an empty list only brings the window forward
                Ui.Run(() => OpenFilesAsync(files));
            });
        }
        catch (InvalidOperationException)
        {
            return false;
        } // window gone
        return taken.Task.Wait(UiAckTimeout) || Interlocked.CompareExchange(ref state.Value, 2, 0) == 1;
    }

    void BringForward()
    {
        if (!HiddenTestWindow && !IsDisposed) NativeWindows.BringToFront(this);
    }

    public async Task OpenFilesAsync(IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        await _openLock.WaitAsync().ConfigureAwait(true);
        try
        {
            foreach (var f in files)
            {
                if (IsDisposed || _closing) break;
                await OpenPathAsync(f).ConfigureAwait(true);
            }
        }
        finally
        {
            _openLock.Release();
        }
    }

    // activate / addRecent: false for a tab restored from the session (F20); failed: replaces the error box (the session lists
    // the files not reopened in one box).
    async Task OpenOneAsync(string file, bool activate = true, bool addRecent = true, Action<DocumentOpenException>? failed = null)
    {
        // Same file again (any spelling): activate the existing tab (F2). Identity read off the UI thread (network paths).
        var identity = await Task.Run(() => FileIdentity.Of(file)).ConfigureAwait(true);
        if (IndexOf(identity, PathOrNull(file)) is var known and >= 0)
        {
            if (activate) ActivateAndLoad(known); // a file opened on purpose that is a pending session tab loads at once (no 200 ms wait)
            if (addRecent) AddRecent(_tabs[known].Path);
            return;
        }
        DocumentSnapshot doc;
        try
        {
            doc = await Task.Run(() => _registry.OpenAsync(file)).ConfigureAwait(true); // off the UI thread, path resolution included
        }
        catch (DocumentOpenException ex)
        {
            Log.Write($"open refused: {ex.Error} ({ex.InnerException?.GetType().Name})");
            if (failed is not null)
                failed(ex);
            else
                ShowError(OpenErrorText(ex));
            return;
        }
        if (IsDisposed || _closing) return;
        if (IndexOf(doc.FileId, doc.Path) is var again and >= 0)
        {
            if (activate) ActivateTab(again);
            if (addRecent) AddRecent(_tabs[again].Path);
            return;
        }
        var envTask = _environment;
        var env = envTask is null ? null : await envTask.ConfigureAwait(true);
        if (env is null || IsDisposed || _closing) return;

        var tab = WireTab(new DocumentTab(doc, WebRoot, recordRequests: _options.TestMode is not null,
            BridgeScript(), devTools: _options.TestMode is { ProductionSettings: false }, TryShortcut));
        _tabs.Add(tab);
        _content.Controls.Add(tab.Host);
        if (activate)
            ActivateTab(_tabs.Count - 1);
        else
            UpdateView();
        if (addRecent) AddRecent(doc.Path);
        ScheduleSessionWrite();
        // Not awaited under the open lock: a tab closed while its WebView2 is being created may never complete that call, and the
        // next openings must not wait for it (the tab is already in the list: same-file detection and order hold).
        Ui.Run(() => InitializeTabAsync(tab, env, envTask));
    }

    static string WebRoot => Path.Combine(AppContext.BaseDirectory, "web");

    // The window's handlers of a tab (loaded now, or pending: F20).
    DocumentTab WireTab(DocumentTab tab)
    {
        tab.EngineStopped += (_, _) => Ui.Run(RecoverEngineAsync);
        tab.Changed += (_, _) => UpdateView();
        tab.Loaded += (_, fingerprint) =>
        {
            if (_lastPages.TryGetValue(fingerprint, out var page) && page > 1) tab.GoToPage(page);
        };
        tab.PreferenceChanged += (_, p) => _preferences = _preferences.With(p.Name, p.Value);
        tab.ExternalLink += (_, link) => _links.Handle(link.Url, link.UserInitiated);
        tab.ConfirmDiscard = () => _options.Prompt.ConfirmDiscard(this, tab.Title);
        tab.AttachmentTarget = AttachmentTarget;
        tab.FilesDropped += (_, files) => OpenDropped(files);
        tab.PageFilesDropped += (_, drop) => OpenPageDrop(tab, drop);
        AttachTools(tab);
        AttachPages(tab);
        AttachTextEdit(tab);
        AttachCombine(tab);
        AttachPassword(tab);
        AttachOcr(tab);
        AttachRedact(tab);
        AttachRibbon(tab);
        return tab;
    }

    async Task InitializeTabAsync(DocumentTab tab, CoreWebView2Environment env, Task<CoreWebView2Environment?>? envTask)
    {
        try
        {
            await tab.InitializeAsync(env).ConfigureAwait(true);
        }
        catch (Exception ex) when ((!_tabs.Contains(tab) || !ReferenceEquals(_environment, envTask))
            && ex is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("tab closed or engine replaced during initialisation"); // Ctrl+W while loading, engine recovery: not an error
        }
    }

    static string? PathOrNull(string file)
    {
        try
        {
            return Path.GetFullPath(file);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // Same document: same valid file identity (volume + file ID), else same full path.
    int IndexOf(FileIdentity? id, string? path, DocumentTab? except = null) => _tabs.FindIndex(t => t != except &&
        (FileIdentity.AreSame(id, t.Document.FileId) || path is not null && string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)));

    static readonly TimeSpan IdentityTimeout = TimeSpan.FromSeconds(2);

    // Write targets: whether `full` is a tab's file, by the identity read at open, the path, or the current identity of the tab's
    // path (a program that saves with ReplaceFile, as editors and sync clients do, gives the file a new ID). Off the UI thread;
    // one handle per tab, at write time only, in parallel within IdentityTimeout: a late identity leaves the other two checks.
    async Task<Func<DocumentTab, bool>> TabFileTestAsync(string full)
    {
        var tabs = _tabs.ToArray();
        var paths = Array.ConvertAll(tabs, t => t.Path);
        var (id, current) = await FileIdentity.OfAllAsync(full, paths, IdentityTimeout).ConfigureAwait(true);
        return t => FileIdentity.AreSame(id, t.Document.FileId) || string.Equals(t.Path, full, StringComparison.OrdinalIgnoreCase)
            || Array.IndexOf(tabs, t) is var i and >= 0 && i < current.Length && FileIdentity.AreSame(id, current[i]);
    }

    public void OpenWithDialog() => Ui.Run(OpenWithDialogAsync);

    // F13: the active document's folder, else Windows' last PDF folder. A second Ctrl+O while this one is pending does nothing.
    async Task OpenWithDialogAsync()
    {
        if (_openDialogPending) return;
        _openDialogPending = true;
        string? path;
        try
        {
            var request = await WithExistingFolderAsync(FileDialogs.Open(_active >= 0 ? _tabs[_active].Path : null) with { Html = true }).ConfigureAwait(true);
            path = _options.Prompt.AskOpenFile(this, request);
        }
        finally
        {
            _openDialogPending = false;
        }
        if (path is not null) await OpenFilesAsync([path]).ConfigureAwait(true);
    }

    bool _openDialogPending;
    static readonly TimeSpan FolderCheckTimeout = TimeSpan.FromSeconds(2);

    // A folder that does not exist, or does not answer within 2 s (share offline), is not passed: Windows' memory for the
    // purpose is used. Off the UI thread.
    static async Task<FileDialogRequest> WithExistingFolderAsync(FileDialogRequest request)
    {
        if (request.Folder is not { } folder) return request;
        try
        {
            if (await Task.Run(() => Directory.Exists(folder)).WaitAsync(FolderCheckTimeout).ConfigureAwait(true)) return request;
        }
        catch (TimeoutException)
        {
            Log.Write("dialog folder check timed out");
        }
        return request with { Folder = null };
    }

    public void ActivateTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        _active = index;
        for (var i = 0; i < _tabs.Count; i++) _tabs[i].SetActive(i == index);
        UpdateView();
        if (ContainsFocus || ActiveForm == this) _tabs[index].Control.Focus();
        if (_tabs[index].IsPending)
        {
            var pending = _tabs[index];
            Ui.Run(() => LoadPendingWhenSettledAsync(pending)); // F20: loaded at its first activation that lasts
        }
        ScheduleSessionWrite();
    }

    // Activation by an opening (startup, pipe, dialog), not by browsing the tabs: a pending tab loads at once.
    void ActivateAndLoad(int index)
    {
        ActivateTab(index);
        if (index >= 0 && index < _tabs.Count && _tabs[index] is { IsPending: true } pending) Ui.Run(() => LoadPendingAsync(pending));
    }

    // Test mode: settings changes written to disk (the background writer).
    public bool FlushSettings(TimeSpan timeout) => _settings.Flush(timeout);

    public void NextTab()
    {
        if (_tabs.Count > 0) ActivateTab((_active + 1) % _tabs.Count);
    }

    public void PreviousTab()
    {
        if (_tabs.Count > 0) ActivateTab((_active - 1 + _tabs.Count) % _tabs.Count);
    }

    public void CloseTab(int index) => Ui.Run(() => TryCloseTabAsync(index));

    public void CloseActiveTab() => CloseTab(_active);

    // F5: a modified tab asks Save / Don't save / Cancel; a failed save keeps it open.
    public async Task<bool> TryCloseTabAsync(int index)
    {
        if (index < 0 || index >= _tabs.Count) return false;
        var tab = _tabs[index];
        if (tab.Closing) return false; // a second Ctrl+W while the first one is still asking
        tab.Closing = true;
        try
        {
            // An operation requested while the close checks or asks (Save As, export, insertion) is carried out, then the tab is
            // checked and asked about again: the close never drops what the user asked for (F5).
            int requested;
            do
            {
                if (!StopOcrToClose([tab])) return false;
                if (!ConfirmMarksLost([tab])) return false;
                await WaitForOperationsAsync(tab).ConfigureAwait(true);
                if (!_tabs.Contains(tab)) return true;
                requested = tab.OperationsRequested;
                // A change not reported yet is reported now; a page that does not answer counts as modified.
                if (await tab.CheckModifiedAsync().ConfigureAwait(true))
                {
                    ActivateTab(_tabs.IndexOf(tab));
                    var choice = _options.Prompt.AskSaveChanges(this, tab.Title);
                    if (choice == SaveChoice.Cancel) return false;
                    if (choice == SaveChoice.Save)
                    {
                        requested++; // the confirmation's own save is not a new request
                        if (!await SaveTabAsync(tab, saveAs: false).ConfigureAwait(true)) return false;
                    }
                }
            }
            while (tab.OperationsRequested != requested);
        }
        finally
        {
            tab.Closing = false;
        }
        index = _tabs.IndexOf(tab);
        if (index < 0) return true;
        RememberLastPages([tab]);
        RemoveTab(tab, rememberClosed: tab.State != TabState.Failed); // F20: Ctrl+Shift+T
        return true;
    }

    // Every operation of the tab, those queued behind the running one included, each from its request to its end (F5).
    static async Task WaitForOperationsAsync(DocumentTab tab)
    {
        while (tab.UnfinishedOperation is { } operation)
            await Task.WhenAny(operation).ConfigureAwait(true); // a failed operation is reported by its own caller
    }

    // An operation re-checks this after each await before it touches the tab or shows anything: the tab may have been
    // closed, or the window may be closing (only once the close is final: see OnFormClosing).
    bool IsOpen(DocumentTab tab) => !_closing && !IsDisposed && !tab.IsDisposed && _tabs.Contains(tab);

    // Takes the tab out of the window and frees it. When it was the active tab, the tab now at its place becomes active
    // (focus moves into it); otherwise the active document stays active (F2).
    void RemoveTab(DocumentTab tab, bool rememberClosed)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        if (rememberClosed) _closedTabs.Push(tab.PreviewOf ?? tab.Path); // F31: a preview comes back from its web page
        var wasActive = index == _active || _active < 0;
        _tabs.RemoveAt(index);
        _networkDropNotices.Remove(tab);
        _content.Controls.Remove(tab.Host);
        if (wasActive)
        {
            _active = -1;
            if (_tabs.Count > 0)
                ActivateTab(Math.Min(index, _tabs.Count - 1));
            else
                UpdateView();
        }
        else
        {
            if (index < _active) _active--;
            UpdateView();
        }
        // Last: disposing ends the tab's pending requests, whose awaiting code may run at once and update the view.
        tab.Dispose();
        ScheduleSessionWrite();
    }

    // ---- Saving (F5): the page produces the bytes, the host chooses the file and writes it safely. ----

    public void SaveActive(bool saveAs)
    {
        if (_active >= 0)
        {
            var tab = _tabs[_active];
            if (ConfirmMarksStay(tab)) Ui.Run(() => SaveTabAsync(tab, saveAs));
        }
    }

    // Saves still running (bytes or disk write), for the close and the test pipe ("pendingSaves").
    public int PendingSaves => _tabs.Count(t => t.CurrentSave is { IsCompleted: false });

    static readonly TimeSpan ReloadWaitTimeout = TimeSpan.FromSeconds(10);

    // One save per tab at a time, from the request to the end of the write: a second one waits for it. Registered as an
    // operation of the tab from its request, so a close waits for it even while it is queued (F5).
    public Task<bool> SaveTabAsync(DocumentTab tab, bool saveAs)
    {
        ArgumentNullException.ThrowIfNull(tab);
        var operation = QueuedSaveAsync(tab, saveAs);
        tab.AddOperation(operation);
        return operation;
    }

    async Task<bool> QueuedSaveAsync(DocumentTab tab, bool saveAs)
    {
        // F24: a text being edited is part of what the user sees: applied first, or the save stops and the banner says why.
        if (tab.TextEditing && !await tab.CommitTextAsync().ConfigureAwait(true)) return false;
        while (tab.CurrentSave is { } running)
        {
            var saved = await running.ConfigureAwait(true);
            if (!saveAs && saved && !tab.Dirty) return true; // the running save already wrote these changes
            if (tab.CurrentSave == running) tab.CurrentSave = null; // finished: its own caller may not have cleared it yet
        }
        if (!IsOpen(tab)) return false; // closed while this save was queued
        var save = SaveCoreAsync(tab, saveAs);
        tab.CurrentSave = save;
        try
        {
            return await save.ConfigureAwait(true);
        }
        finally
        {
            if (tab.CurrentSave == save) tab.CurrentSave = null;
            tab.ReleasePagesBusy(); // F21: a save that did not reload the tab unlocks its page
        }
    }

    async Task<bool> SaveCoreAsync(DocumentTab tab, bool saveAs)
    {
        await Task.Yield(); // CurrentSave is set before any work
        if (tab.IsPending || !IsOpen(tab)) return false; // never loaded: nothing to save
        // Ctrl+S during a reload (after an insertion): saved once the page is ready again, never dropped (F5).
        if (tab.State == TabState.Loading && !await tab.WaitReadyAsync(ReloadWaitTimeout).ConfigureAwait(true))
        {
            if (!IsOpen(tab)) return false;
            Log.Write("save: the tab did not become ready");
            SaveError(WriteOutcome.Failed, Strings.SaveTimeout);
            return false;
        }
        // F5: an attachment opened from a mail is never saved in the mail client's temporary folder without asking.
        saveAs |= MailAttachments.IsTemporaryCopy(tab.Path);
        saveAs |= tab.PreviewOf is not null; // F31: nothing of the user's holds a preview
        var target = tab.Path;
        var sameFile = true;
        if (saveAs)
        {
            if (await AskSaveTargetAsync(tab).ConfigureAwait(true) is not { } chosen) return false;
            (target, sameFile) = chosen;
        }
        // F21: changed pages are written by qpdf from the saved version; otherwise the page's bytes.
        var order = await tab.RequestPageOrderAsync("save").ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (order.Pages is { } pages) return await SavePagesAsync(tab, target, sameFile, saveAs, pages).ConfigureAwait(true);
        if (order.Failure != "notAltered")
        {
            PageOrderError(tab, order.Failure, "save");
            return false;
        }
        tab.ReleasePagesBusy(); // an ordinary save: the page is not locked while its bytes are produced
        var data = await tab.RequestBytesAsync().ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (data.Bytes is not { } produced)
        {
            tab.CompleteSave(data, success: false, null);
            Log.Write($"save not started: {data.Failure}");
            // Closed, reloaded or busy (another request of the tab): not a failure to report.
            if (data.Failure is not ("closed" or "reloaded" or "busy"))
                SaveError(WriteOutcome.Failed, data.Failure == "timeout" ? Strings.SaveTimeout : Strings.Format(Strings.SaveErrorFailed, tab.Title));
            return false;
        }
        var clean = await CleanAsync(tab, produced).ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        return await WriteSaveAsync(tab, target, sameFile, saveAs, clean.Bytes, (success, written) =>
        {
            tab.CompleteSave(data, success, written);
            if (success) tab.ShowSaveNotice(clean.Outcome);
        }).ConfigureAwait(true);
    }

    // The safe write of a save (S6, F5), shared by the page's bytes and the page order (F21). completed(success, written)
    // is called once when this write ends (not for a Save As offered after a failure, which runs a whole new save).
    async Task<bool> WriteSaveAsync(DocumentTab tab, string target, bool sameFile, bool saveAs, byte[] bytes, Action<bool, DocumentSnapshot?> completed)
    {
        var allowExternalChange = false;
        while (true)
        {
            var reference = sameFile ? tab.Document : null;
            var write = Task.Run(() => _writer.Save(target, bytes, bytes.Length, reference, allowExternalChange));
            TrackWrite(write);
            var result = await write.ConfigureAwait(true);
            Log.Write($"save {result.Outcome}: {Path.GetFileName(target)}"); // file name only; the message may hold full paths
            if (result.Outcome is WriteOutcome.Success or WriteOutcome.OriginalMoved && result.NewReference is { } saved)
            {
                // The identity can change on every save (ReplaceFile, sync clients): read it again, off the UI thread.
                var written = saved with { FileId = await Task.Run(() => FileIdentity.Of(target)).ConfigureAwait(true) };
                var open = IsOpen(tab); // false: written, but the tab or the window went away meanwhile
                if (open) completed(true, written);
                if (open && saveAs)
                {
                    AddRecent(target);
                    ScheduleSessionWrite();
                }
                // Saved, but the previous version is left under another name: the user is told where.
                if (result.Outcome == WriteOutcome.OriginalMoved) SaveError(result.Outcome, SaveErrorText(result, Path.GetFileName(target)));
                return true;
            }
            if (!IsOpen(tab))
            {
                // Not written, and the tab or the window went away meanwhile: a moved original is still reported (S6).
                if (result.BackupPath is not null) SaveError(result.Outcome, SaveErrorText(result, Path.GetFileName(target)));
                return false;
            }
            if (result.Outcome == WriteOutcome.ExternalChange)
            {
                var choice = _options.Prompt.AskExternalChange(this, tab.Title); // never a silent overwrite or re-creation (F5)
                if (choice == ExternalChangeChoice.Overwrite)
                {
                    allowExternalChange = true;
                    continue;
                }
                completed(false, null);
                return choice == ExternalChangeChoice.SaveAs && await SaveCoreAsync(tab, saveAs: true).ConfigureAwait(true);
            }
            completed(false, null);
            SaveError(result.Outcome, SaveErrorText(result, Path.GetFileName(target)));
            // The file itself cannot be written: offer another one (S6).
            return result.Outcome is WriteOutcome.ReadOnly or WriteOutcome.Locked or WriteOutcome.AccessDenied && await SaveCoreAsync(tab, saveAs: true).ConfigureAwait(true);
        }
    }

    // F14: written without its old revisions, unless signed or encrypted. Never fails the save: any error gives
    // pdf.js's bytes. After a qpdf limit (timeout, memory, crash, output over 1 GiB), the tab stops trying (F14).
    async Task<CleanResult> CleanAsync(DocumentTab tab, byte[] produced)
    {
        CleanResult clean;
        try
        {
            var pages = tab.NumPages ?? 0;
            var cleaner = Cleaner;
            var disabled = tab.CleaningDisabled;
            clean = await Task.Run(async () => disabled && DocumentCleaner.Classify(produced) == CleanKind.Rewrite
                ? new CleanResult(CleanOutcome.NotCleaned, produced, "disabled for this tab")
                : await cleaner.CleanAsync(produced, pages, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("clean", e);
            clean = new CleanResult(CleanOutcome.NotCleaned, produced, e.GetType().Name);
        }
        if (clean.GaveUp) tab.CleaningDisabled = true;
        if (clean.Reason is not null) Log.Write($"clean {clean.Outcome}: {Log.ForLog(clean.Reason)}");
        return clean;
    }

    // Disk writes in flight: the process waits for them before exiting (Program), so an original is never left under its backup name.
    // Thread-pool tasks only: a task that needs the UI thread cannot finish once Application.Run has returned (S6).
    readonly List<Task> _writes = [];

    // Disk writes not finished yet; any thread (the window may already be gone).
    public int PendingWrites { get
    {
        lock (_writes) return _writes.Count(w => !w.IsCompleted);
    } }

    void TrackWrite(Task write)
    {
        lock (_writes)
        {
            _writes.RemoveAll(w => w.IsCompleted);
            _writes.Add(write);
        }
    }

    public bool WaitForWrites(TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        Task[] pending;
        lock (_writes) pending = [.. _writes];
        var documents = Task.WaitAll(pending, timeout);
        var left = timeout - (DateTime.UtcNow - started);
        return _settings.Flush(left > TimeSpan.Zero ? left : TimeSpan.Zero) && documents;
    }

    // Host dialog only (never a path from the page). A file open in another tab is refused.
    // A file open in a tab is never a target (S6); the flattened copy cannot be the tab's own file either.
    // F13: the dialog starts in the document's folder, with its name ("<name> (flattened).pdf" for flatten).
    // SameFile: the tab's own file under any spelling (junction, 8.3 name, mapped drive), so that it gets the checks of a save in
    // place (external change, repaired file: F5, F21).
    // copy: the dialog of another copy that leaves the tab as it is (F26), with the rules of flatten.
    // redact: the dialog of the redacted copy (F28), with the same rules.
    async Task<(string Path, bool SameFile)?> AskSaveTargetAsync(DocumentTab tab, bool flatten = false, FileDialogRequest? copy = null, bool redact = false)
    {
        var shown = tab.PreviewOf ?? tab.Path; // F31: a preview is named after its web page, in its folder
        var request = await WithExistingFolderAsync(copy ?? (redact ? FileDialogs.Redacted(shown) : flatten ? FileDialogs.Flatten(shown)
            : tab.PreviewOf is { } html ? FileDialogs.HtmlToPdf(html) : FileDialogs.SaveAs(tab.Path))).ConfigureAwait(true);
        if (!IsOpen(tab) || _options.Prompt.AskSaveFile(this, request) is not { } chosen || PathOrNull(chosen) is not { } full) return null;
        var isTabFile = await TabFileTestAsync(full).ConfigureAwait(true);
        if (!IsOpen(tab)) return null;
        var open = _tabs.FindIndex(t => (flatten || redact || copy is not null || t != tab) && isTabFile(t));
        if (open < 0) return (full, isTabFile(tab));
        if (_tabs[open] == tab && redact)
            RedactError("TargetIsSource", Strings.RedactTargetIsSource);
        else if (_tabs[open] == tab && copy is not null)
            PasswordError("TargetIsSource", Strings.PasswordTargetIsSource);
        else if (_tabs[open] == tab)
            FlattenError("TargetIsSource", Strings.FlattenTargetIsSource);
        else
            _options.Prompt.ShowError(this, Strings.Format(Strings.SaveTargetOpen, Path.GetFileName(full)));
        return null;
    }

    static string SaveErrorText(WriteResult r, string name) => r.Outcome switch
    {
        WriteOutcome.ReadOnly => Strings.Format(Strings.SaveErrorReadOnly, name),
        WriteOutcome.Locked => Strings.Format(Strings.SaveErrorLocked, name),
        WriteOutcome.AccessDenied => Strings.Format(Strings.SaveErrorAccessDenied, name),
        WriteOutcome.DiskFull => Strings.Format(Strings.SaveErrorDiskFull, name),
        WriteOutcome.Corrupt => Strings.Format(Strings.SaveErrorCorrupt, name),
        WriteOutcome.OriginalMoved => Strings.Format(Strings.SaveErrorOriginalMoved, name, r.BackupPath),
        _ when r.BackupPath is not null => Strings.Format(Strings.SaveErrorPutBack, name, r.BackupPath),
        _ => Strings.Format(Strings.SaveErrorFailed, name),
    };

    void SaveError(WriteOutcome outcome, string text)
    {
        if (!IsDisposed) _options.Prompt.ShowSaveError(this, outcome.ToString(), text);
    }

    // One settings write for all the given tabs (F11).
    void RememberLastPages(IEnumerable<DocumentTab> tabs)
    {
        var entries = tabs.Where(t => t.Fingerprint is not null && t.LastPage is not null).Select(t => new LastPageEntry(t.Fingerprint!, t.LastPage!.Value)).ToList();
        foreach (var e in entries) _lastPages[e.Fingerprint] = e.Page;
        try
        {
            _settings.SetLastPages(entries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("last page", e);
        }
    }

    void UpdateView()
    {
        // "•" marks unsaved changes (F2).
        _strip.SetTabs(_tabs.Select(t => ((t.Dirty ? "• " : string.Empty) + t.Title, t.Path)).ToList(), _active);
        _emptyHint.Visible = _tabs.Count == 0;
        var name = _active >= 0 ? _tabs[_active].Title : null;
        var title = name is null ? Strings.AppTitle : Strings.Format(Strings.WindowTitleWithDocument, name, Strings.AppTitle);
        Text = title + (_options.TestMode?.TitleSuffix ?? string.Empty);
        UpdateRibbon();
    }

    // Shortcuts (F2): handled immediately, executed later (the WebView2 accelerator callback must not block).
    bool TryShortcut(Keys keys)
    {
        Action? command = keys switch
        {
            Keys.Control | Keys.O => OpenWithDialog,
            Keys.Control | Keys.S => () => SaveActive(saveAs: false),
            Keys.Control | Keys.Shift | Keys.S => () => SaveActive(saveAs: true),
            Keys.Control | Keys.W or Keys.Control | Keys.F4 => CloseActiveTab,
            Keys.Control | Keys.Tab or Keys.Control | Keys.PageDown => NextTab,
            Keys.Control | Keys.Shift | Keys.Tab or Keys.Control | Keys.PageUp => PreviousTab,
            Keys.Alt | Keys.F => ShowFileMenu,
            Keys.Control | Keys.Shift | Keys.T => ReopenClosedTab,
            Keys.Control | Keys.E => ToggleTextEdit, // F24
            Keys.F5 => ReloadActive, // F30: the file read again when it changed, never a reload of the page (S4)
            _ => RibbonShortcut(keys), // F29
        };
        if (command is null) return false;
        BeginInvoke(command);
        return true;
    }

    // Test mode: a shortcut pressed in a document. False when the window leaves it to the page.
    public bool PressShortcut(Keys keys) => TryShortcut(keys);

    // Keys while a native control has the focus; inside a document they arrive through the WebView2 KeyDown (no double fire).
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        !_tabs.Any(t => t.Control.ContainsFocus) && TryShortcut(keyData) || base.ProcessCmdKey(ref msg, keyData);

    // Browser process gone: new environment, every tab rebuilt from its reference version; at most twice in 5 minutes.
    // After a yes to a shutdown query: held back, run only if the shutdown is cancelled (F20).
    async Task RecoverEngineAsync()
    {
        if (_recovering || _closing) return;
        if (!_shutdown.MayRecover())
        {
            Log.Write("engine stopped during an agreed shutdown: recovery held back");
            return;
        }
        _recovering = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var decision = CrashPolicy.Decide(ProcessFailureKind.BrowserProcessExited, ProcessFailureReason.Unexpected, new CrashHistory(now, [], 0, _recreations, Dirty: false));
            if (decision.Action != CrashAction.RecreateEnvironmentAndReloadAll)
            {
                Log.Write("engine stopped again: giving up");
                foreach (var t in _tabs) t.ShowEngineGaveUp();
                return;
            }
            _recreations.Add(now);
            // The new environment may reuse the data folder only once the old browser process has fully exited.
            if (_browserExited is { } exited) await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(true);
            // After the wait: every tab has had its own process-failed event and recorded what it lost.
            var lost = _tabs.ToList().Where(t => t.TakeEngineLostChanges()).Select(t => t.Title).ToList();
            _environment = CreateEnvironmentAsync();
            var env = await _environment.ConfigureAwait(true);
            if (env is null || IsDisposed || _closing) return;
            foreach (var tab in _tabs.Where(t => !t.AwaitingDocument).ToList()) // pending tabs have no WebView2 yet
            {
                try
                {
                    await tab.RecreateAsync(env).ConfigureAwait(true);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error($"tab {tab.Origin}: recreate", e);
                }
            }
            if (_active >= 0) ActivateTab(_active);
            Log.Write("engine recreated");
            if (lost.Count > 0 && !_shutdown.Agreed) _options.Prompt.ShowInfo(this, "tabsReloaded", Strings.Format(Strings.TabsReloaded, string.Join(", ", lost)));
        }
        finally
        {
            _recovering = false;
        }
    }

    // Placement as it would be saved now. The hidden test window keeps a logical placement and never moves on screen.
    public SavedPlacement CurrentPlacement()
    {
        if (_beforeFullScreen is { } before) return before.Placement; // closed during a presentation (F29)
        var screens = NativeWindows.Screens();
        if (HiddenTestWindow)
            return WindowPlacement.CaptureForSave(_logicalPlacement.Maximized ? WindowStateKind.Maximized : WindowStateKind.Normal,
                _logicalPlacement.Bounds, WindowPlacement.ScreenOf(_logicalPlacement.Bounds, screens));
        var state = WindowState switch
        {
            // A minimized window that will come back maximized is saved as maximized (never as minimized).
            FormWindowState.Minimized => IsHandleCreated && NativeWindows.RestoresToMaximized(Handle) ? WindowStateKind.Maximized : WindowStateKind.Minimized,
            FormWindowState.Maximized => WindowStateKind.Maximized,
            _ => WindowStateKind.Normal,
        };
        var restore = NativeWindows.ToPixel(WindowState == FormWindowState.Normal ? Bounds : RestoreBounds);
        return WindowPlacement.CaptureForSave(state, restore, WindowPlacement.ScreenOf(restore, screens));
    }

    public void SetPlacement(PixelRect bounds, bool maximized)
    {
        _logicalPlacement = new Placement(bounds, maximized);
        if (HiddenTestWindow) return;
        WindowState = FormWindowState.Normal;
        Bounds = NativeWindows.ToRectangle(bounds);
        if (maximized) WindowState = FormWindowState.Maximized;
    }

    // F5: modified tabs are confirmed one by one first (Cancel stops everything); the close becomes certain only after.
    // Settings (placement, preferences, last pages) are saved only then; nothing may prevent the window from closing.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnFormClosing(e);
        if (e.Cancel) return;
        // An operation queued behind one that just ended counts too: it is not CurrentSave yet (F5).
        var nothingPending = !_tabs.Any(t => t.UnfinishedOperation is not null || t.Dirty || t.Inserting);
        if (!_closeConfirmed && !(e.CloseReason == CloseReason.WindowsShutDown && nothingPending))
        {
            // Saves in flight first, then unsaved changes; the close is retried once settled (F5). At Windows shutdown,
            // a blocked shutdown with a reason is better than a lost signature.
            e.Cancel = true;
            if (e.CloseReason == CloseReason.WindowsShutDown)
            {
                NativeWindows.BlockShutdown(Handle, Strings.ShutdownBlockReason);
                // Refused while still agreed to an earlier query: "Shut down anyway" may follow, before the agreement lapses.
                // The current session replaces the one written then; the agreement itself does not change (F20).
                if (_shutdown.Agreed) WriteCurrentSession();
            }
            if (!_confirmingClose) Ui.Run(ConfirmCloseAsync);
            return;
        }
        try
        {
            RememberLastPages(_tabs);
            // A new query, or any other close, while still agreed to an earlier query: the current session replaces the one
            // written then (F20).
            _shutdown.QueryAgain();
            WriteSession(); // F20: synchronous, after the confirmations
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("session save", ex);
        }
        // At a shutdown query (WM_QUERYENDSESSION) the window is not closing yet: it closes at WM_ENDSESSION(TRUE), which raises
        // FormClosed alone, and stays open, fully working, when the shutdown is cancelled (WM_ENDSESSION(FALSE)) (F5). Until
        // then, the session just written stays and no box is shown (F20): see ShutdownAgreement.
        if (e.CloseReason == CloseReason.WindowsShutDown)
            AgreeToShutdown();
        else
            _closing = true;
        try
        {
            _settings.SavePreferences(_preferences);
            _settings.SavePlacement(CurrentPlacement());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("settings save", ex);
        }
    }

    async Task ConfirmCloseAsync()
    {
        _confirmingClose = true;
        var close = false;
        try
        {
            if (!StopOcrToClose(_tabs)) return;
            if (!ConfirmMarksLost(_tabs)) return;
            // Repeated while operations are requested meanwhile, on any tab: see CloseConfirmation (F5).
            close = await CloseConfirmation.ConfirmAsync(new CloseWindow(this)).ConfigureAwait(true);
        }
        finally
        {
            _confirmingClose = false;
            if (IsHandleCreated) NativeWindows.UnblockShutdown(Handle);
            if (close && !IsDisposed)
            {
                _closeConfirmed = true;
                BeginInvoke(Close);
            } // not re-entrant
        }
    }

    // The window as its close confirmation sees it (F5).
    sealed class CloseWindow(MainForm form) : ICloseWindow<DocumentTab>
    {
        public IReadOnlyList<DocumentTab> Tabs => [.. form._tabs];

        public int OperationsRequested(DocumentTab tab) => tab.OperationsRequested;

        // The operations of the tabs busy now, those queued behind them included; at most one minute.
        public async Task WaitForOperationsAsync(IReadOnlyList<DocumentTab> tabs)
        {
            var busy = tabs.Where(t => t.UnfinishedOperation is not null).Select(MainForm.WaitForOperationsAsync).ToArray();
            if (busy.Length > 0) await Task.WhenAny(Task.WhenAll(busy), Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true);
        }

        public Task<bool> CheckModifiedAsync(DocumentTab tab) => tab.CheckModifiedAsync();

        public bool Dirty(DocumentTab tab) => tab.Dirty;

        public SaveChoice AskSaveChanges(DocumentTab tab)
        {
            form.ActivateTab(form._tabs.IndexOf(tab));
            return form._options.Prompt.AskSaveChanges(form, tab.Title);
        }

        public Task<bool> SaveAsync(DocumentTab tab) => form.SaveTabAsync(tab, saveAs: false);
    }

    // Stop accepting forwarded files and release the single-instance mutex before the process winds down (F1).
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing = true; // the close is final here, a shutdown included
        _options.InstanceHandle?.Dispose();
        base.OnFormClosed(e);
    }

    const int WM_ENDSESSION = 0x0016;

    // Checks, only after a yes to a shutdown query, whether the agreement lapsed without WM_ENDSESSION (F20).
    System.Windows.Forms.Timer? _shutdownTimer;

    void AgreeToShutdown()
    {
        _shutdown.Accept();
        if (_shutdownTimer is null)
        {
            _shutdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _shutdownTimer.Tick += (_, _) =>
            {
                if (IsDisposed || !_shutdown.Lapsed) return;
                Log.Write("no WM_ENDSESSION after the shutdown query: agreement ended");
                ResumeAfterShutdownQuery();
            };
        }
        _shutdownTimer.Start();
    }

    // WM_ENDSESSION(FALSE), or an agreement that lapsed: the shutdown the window agreed to did not happen. It works as before:
    // a recovery held back runs now (it writes the session once the tabs are back), otherwise the session catches up with the
    // changes of the meantime (F5, F20).
    void ResumeAfterShutdownQuery()
    {
        _shutdownTimer?.Stop();
        var agreed = _shutdown.Agreed;
        if (_shutdown.EndSession(ending: false))
            Ui.Run(RecoverEngineAsync);
        else if (agreed)
            ScheduleSessionWrite();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_ENDSESSION && m.WParam != 0)
        {
            // The session ends: the window closes, and the agreement no longer lapses (F20).
            _shutdown.EndSession(ending: true);
            _shutdownTimer?.Stop();
        }
        base.WndProc(ref m);
        if (m.Msg != WM_ENDSESSION || m.WParam != 0 || IsDisposed) return;
        ResumeAfterShutdownQuery();
    }

    async Task<CoreWebView2Environment?> CreateEnvironmentAsync()
    {
        try
        {
            var env = await WebViewFactory.CreateEnvironmentAsync(Path.Combine(_options.DataRoot, "WebView2"),
                LanguageSelector.BrowserLocale(_options.Language), _options.TestMode?.AdditionalBrowserArguments).ConfigureAwait(true);
            var exited = new TaskCompletionSource();
            env.BrowserProcessExited += (_, _) => exited.TrySetResult();
            _browserExited = exited;
            return env;
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Log.Error("webview2", ex);
            ShowError(Strings.ErrorWebView2Missing);
        }
        catch (WebView2TooOldException ex)
        {
            Log.Error("webview2", ex);
            ShowError(Strings.Format(Strings.ErrorWebView2TooOld, ex.Version, WebViewFactory.MinWebView2Version, Product.Name));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or IOException)
        {
            Log.Error("webview2", ex);
            ShowError(Strings.ErrorWebView2Failed);
        }
        return null;
    }

    // bridge.js is a function expression; the host appends its configuration call: language, F11 preferences,
    // the Graphite sheet for pdf.js (F18) and the markup annotation subtypes (F21).
    string BridgeScript()
    {
        _bridgeScript ??= File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "bridge", "bridge.js"));
        var config = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["lang"] = LanguageSelector.BrowserLocale(_options.Language),
            ["prefs"] = _preferences.Values().ToDictionary(p => p.Name, p => p.Value),
            ["dark"] = Graphite.Applied,
            ["themeCss"] = Graphite.Applied ? ThemeCss.Build() : "",
            ["markupSubtypes"] = MarkupScan.MarkupSubtypes, // the single list (F21)
            ["editTextLabel"] = Strings.ToolbarEditText, // the page shows no text of its own (F24)
            ["rotateRightLabel"] = Strings.PagesRotateRight, // F21: items added to pdf.js's "Manage" menu
            ["rotateLeftLabel"] = Strings.PagesRotateLeft,
            ["combineLabel"] = Strings.MenuCombine, // F25: an item added to pdf.js's "»" menu
            ["passwordLabel"] = Strings.MenuPassword, // F26: an item added to pdf.js's "»" menu
            ["ocrLabel"] = Strings.MenuOcr, // F27: an item added to pdf.js's "»" menu
            ["redactLabel"] = Strings.MenuRedact, // F28: an item added to pdf.js's "»" menu
        });
        return _bridgeScript + "(" + config + ");" + RibbonScript();
    }

    // fromSession: a tab of the last session (F20).
    static string OpenErrorText(DocumentOpenException ex, bool fromSession = false) => OpenErrorMessage.Text(ex.Error, ex.FilePath, fromSession);

    // No box after a yes to a shutdown query: it would hold the shutdown up (F20).
    void ShowError(string text)
    {
        if (IsDisposed) return;
        if (_shutdown.Agreed)
        {
            Log.Write("error box not shown: shutdown agreed");
            return;
        }
        _options.Prompt.ShowError(this, text);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _shutdownTimer?.Dispose();
            foreach (var t in _tabs) t.Dispose();
            _signMenu.Dispose();
            _pagesMenu.Dispose();
            _openLock.Dispose();
        }
        base.Dispose(disposing);
    }
}
