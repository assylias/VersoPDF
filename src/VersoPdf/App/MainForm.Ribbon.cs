using System.Globalization;
using VersoPdf.Bridge;
using VersoPdf.Flatten;
using VersoPdf.Localization;
using VersoPdf.Resilience;
using VersoPdf.Ribbon;
using VersoPdf.Windowing;

namespace VersoPdf.App;

public sealed record RibbonItemReport(string Id, string Text, bool Enabled, bool On, bool Dimmed, bool Shown, Rectangle Bounds, IntPtr Window);

public sealed record RibbonReport(string Tab, IReadOnlyList<string> Tabs, bool OneLine, bool GroupsShown, int Height, bool FullScreen, IReadOnlyList<RibbonItemReport> Items, IReadOnlyList<(string Id, string Text)> Status);

// F29: the ribbon. Every command is one the window or the page already has.
public sealed partial class MainForm : IRibbonHost
{
    // pdf.js: AnnotationEditorParamsType.
    const int TextSize = 11;
    const int TextColor = 12;
    const int InkColor = 21;
    const int InkThickness = 22;
    const int InkOpacity = 23;
    const int HighlightColor = 31;
    const int HighlightThickness = 32;
    const int HighlightShowAll = 34;

    const int ThumbnailsView = 1;
    const int OutlineView = 2;
    const int AttachmentsView = 3;
    const int LayersView = 4;

    // The colours pdf.js offers for a highlight, and those of a pen or a text.
    static readonly string[] s_highlightColors = ["#ffff98", "#53ffbc", "#80ebff", "#ffcbe6", "#ff4f5f"];
    static readonly string[] s_inkColors = ["#000000", "#c62828", "#1565c0", "#2e7d32", "#ef6c00"];

    static readonly Dictionary<Keys, string> s_tabKeys = new()
    {
        [Keys.H] = RibbonCommands.Home,
        [Keys.C] = "comment",
        [Keys.E] = "edit",
        [Keys.P] = "pages",
        [Keys.R] = "protect",
        [Keys.V] = "view",
    };

    RibbonBar _ribbon = null!; // built in BuildLayout
    RibbonStatus _status = null!;
    // Options pdf.js has and that are not preferences (F11): for this run.
    int _highlightThickness = 12;
    int _inkOpacity = 100;
    bool _highlightsShown = true;
    string? _ribbonScript;

    void BuildRibbon()
    {
        _ribbon = new RibbonBar(this, _settings.LoadRibbonSize());
        _status = new RibbonStatus(this);
        _status.Height = _status.NeededHeight;
        _ribbon.FileRequested += (_, _) => ShowRibbonFileMenu();
        _ribbon.FocusDocument += (_, _) => FocusDocument();
        _ribbon.SignMenuRequested += (owner, at) => ShowRibbonSignMenu((Control)owner!, at);
        _ribbon.SizeChosen += (_, size) => _settings.SaveRibbonSize(size);
        _ribbon.TabShown += (_, id) =>
        {
            // The page commands act on what the panel shows.
            if (id == "pages" && Current is { ViewState: { } view } tab && view.Side != ThumbnailsView) tab.RunInPage("showSide", ThumbnailsView);
        };
        _status.Finished += (_, _) => FocusDocument();
        _status.PageChosen += (_, page) => Current?.RunInPage("page", page);
        _status.ZoomChosen += (_, zoom) => Current?.RunInPage("zoom", zoom);
    }

    DocumentTab? Current => _active >= 0 && _active < _tabs.Count ? _tabs[_active] : null;

    void AttachRibbon(DocumentTab tab)
    {
        tab.ViewStateChanged += (_, _) =>
        {
            if (ReferenceEquals(tab, Current)) UpdateRibbon();
        };
        tab.PageFocused += (_, _) => _ribbon.EndPeek();
        tab.FullScreenChanged += (_, on) =>
        {
            if (on ? ReferenceEquals(tab, Current) : ReferenceEquals(tab, _presenting)) SetFullScreen(on);
        };
    }

    // A presentation has the whole screen: the window without its bars nor its frame, then as it was. WebView2 only says that the page wants it.
    (FormBorderStyle Frame, FormWindowState State, SavedPlacement Placement)? _beforeFullScreen;

    DocumentTab? _presenting;

    public bool FullScreen => _beforeFullScreen is not null;

    // The bars never stay away without a presentation: its tab was closed, failed, or is not the one shown any more.
    void CheckFullScreen()
    {
        if (!FullScreen || _presenting is { State: not TabState.Failed } tab && ReferenceEquals(tab, Current)) return;
        if (_presenting is { } gone && _tabs.Contains(gone)) gone.RunInPage("leaveFullScreen");
        SetFullScreen(false);
    }

    public void SetFullScreen(bool on)
    {
        if (on == FullScreen) return;
        SuspendLayout();
        if (on) _beforeFullScreen = (FormBorderStyle, WindowState, CurrentPlacement());
        _presenting = on ? Current : null;
        foreach (var bar in new Control[] { _ribbon, _strip, _status }) bar.Visible = !on;
        if (!HiddenTestWindow)
        {
            // Maximized from normal only: Windows keeps the task bar over a window that loses its frame while maximized.
            if (on)
            {
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
            }
            else if (_beforeFullScreen is { } before)
            {
                WindowState = FormWindowState.Normal;
                FormBorderStyle = before.Frame;
                WindowState = before.State;
            }
        }
        if (!on) _beforeFullScreen = null;
        ResumeLayout();
    }

    void UpdateRibbon()
    {
        if (IsDisposed) return;
        CheckFullScreen();
        var tab = Current;
        _ribbon.RefreshItems(tab is { } t && CanSave(t), tab is { RedactMode: true });
        var view = tab?.ViewState;
        _status.RefreshItems(new RibbonStatusState(view?.Page, view?.Pages ?? 0, view?.Zoom ?? 100, tab is { Dirty: true } ? Strings.RibbonNotSaved : ""));
    }

    static bool CanSave(DocumentTab tab) => tab.Dirty || tab.TextChanged || tab.PreviewOf is not null; // F31: a preview is saved where the user says

    void FocusDocument()
    {
        if (Current is { } tab) tab.Control.Focus();
        else ActiveControl = null;
    }

    // ---- What each command shows ----

    RibbonItemState IRibbonHost.StateOf(string id)
    {
        var tab = Current;
        if (id is "open" or "about" or "exit" or "register" or "unregister" or "signs") return new RibbonItemState(true);
        if (id == "restoreSession") return new RibbonItemState(true, RestoreSession);
        if (id == "clearRecent") return new RibbonItemState(_recent.Items.Count > 0);
        if (tab is null) return new RibbonItemState(false);
        if (id == "closeTab") return new RibbonItemState(true);
        if (id == "reload") return new RibbonItemState(tab.State is TabState.Ready or TabState.Failed); // F30: a tab that failed may be read again
        // A page loading again (after an edit) keeps the ribbon as it was: a command waits for it.
        if (tab.State == TabState.Failed || tab.ViewState is not { } view) return new RibbonItemState(false);
        var marking = tab.RedactMode;
        var locked = tab.PagesChangesUnsaved || tab.PagesBusy;
        var level = tab.PagesTools?.Level ?? "none";
        RibbonItemState Tool(bool on) => new(!marking, on, locked);
        return id switch
        {
            "save" => new(CanSave(tab)),
            "saveAs" or "flatten" or "find" or "properties" or "present" or "viewLeft" or "viewRight" or "fitWidth" or "fitPage" or "zoomIn" or "zoomOut" or "combine" or "password"
                => new(true, id == "fitWidth" && view.Fit == "page-width" || id == "fitPage" && view.Fit == "page-fit"),
            "print" => new(true, Dimmed: marking), // refused with the reason
            "select" => new(true, view is { Tool: "none", Hand: false } && !tab.TextMode && !marking),
            "hand" => new(!marking, view is { Tool: "none", Hand: true } && !tab.TextMode),
            "highlight" or "comment" or "text" or "draw" or "image" => Tool(view.Tool == id),
            "showAll" => new(view.Tool is "highlight" or "comment", _highlightsShown), // pdf.js shows or hides them with this tool only
            "edit" => new(!marking, tab.TextMode),
            "ocr" => new(!marking && !tab.OcrRunning),
            "sign" => new(!locked),
            "redact" => new(true, marking),
            "redactSave" => new(tab.Marks > 0 && !tab.Redacting),
            "redactStop" => new(!tab.Redacting),
            "insert" or "delete" or "cut" or "copy" => new(true, Dimmed: level != "full"),
            "turnLeft" or "turnRight" or "extract" => new(true, Dimmed: level == "none"),
            "paste" => new(view.Paste),
            "pages" => new(true, view.Side == ThumbnailsView),
            "outline" => new((view.Views & 1) != 0, view.Side == OutlineView),
            "attachments" => new((view.Views & 2) != 0, view.Side == AttachmentsView),
            "layers" => new((view.Views & 4) != 0, view.Side == LayersView),
            "continuous" => new(true, view.Scroll == 0),
            "sideways" => new(true, view.Scroll == 1),
            "grid" => new(true, view.Scroll == 2),
            "single" => new(true, view.Scroll == 3),
            "onePage" => new(true, view.Spread == 0),
            "twoPages" => new(true, view.Spread == 1),
            "twoCover" => new(true, view.Spread == 2),
            "undo" => new(view.Undo),
            "redo" => new(view.Redo),
            "firstPage" or "previousPage" => new(view.Page > 1),
            "nextPage" or "lastPage" => new(view.Page < view.Pages),
            _ => new(false),
        };
    }

    (string Title, string Text) IRibbonHost.InfoOf(string id)
    {
        if (id == "redact")
        {
            var marks = Current?.Marks ?? 0;
            return (marks switch
            {
                0 => Strings.RibbonMarksNone,
                1 => Strings.RibbonMarksOne,
                _ => Strings.Format(Strings.RibbonMarksMany, marks),
            }, Strings.RibbonMarksHint);
        }
        var view = Current?.ViewState;
        if (view is null) return ("", "");
        return (view.Ticked > 1 ? Strings.Format(Strings.RibbonActsOnTicked, view.Ticked)
            : Strings.Format(Strings.RibbonActsOnPage, view.Ticked == 1 ? view.TickedPage : view.Page), Strings.RibbonActsOn);
    }

    RibbonOptions? IRibbonHost.Options => Current?.ViewState?.Tool switch
    {
        "highlight" or "comment" => new RibbonOptions("highlight", Strings.RibbonOptionsHighlight, [.. s_highlightColors.Select(ColorTranslator.FromHtml)], AnyColor: false,
            ColorOf(_preferences.HighlightColor, s_highlightColors[0]), [new RibbonSlider("highlightThickness", Strings.RibbonThickness, 8, 24, _highlightThickness)], "showAll"),
        "text" => new RibbonOptions("text", Strings.RibbonOptionsText, [.. s_inkColors.Select(ColorTranslator.FromHtml)], AnyColor: true,
            ColorOf(_preferences.FreeTextColor, s_inkColors[0]), [new RibbonSlider("textSize", Strings.RibbonTextSize, 6, 72, _preferences.FreeTextSize ?? 10)], null),
        "draw" => new RibbonOptions("draw", Strings.RibbonOptionsDraw, [.. s_inkColors.Select(ColorTranslator.FromHtml)], AnyColor: true, ColorOf(_preferences.InkColor, s_inkColors[0]),
            [new RibbonSlider("inkThickness", Strings.RibbonThickness, 1, 20, _preferences.InkThickness ?? 1), new RibbonSlider("inkOpacity", Strings.RibbonOpacity, 5, 100, _inkOpacity)], null),
        _ => null,
    };

    static Color ColorOf(string? preference, string fallback) => ColorTranslator.FromHtml(preference ?? fallback);

    // The options of a tool when it is turned on: this page may have been loaded before the user changed them in another tab.
    List<object[]> OptionsOf(string tool) => tool switch
    {
        "highlight" or "comment" => [[HighlightColor, _preferences.HighlightColor ?? s_highlightColors[0]], [HighlightThickness, _highlightThickness]],
        "text" => [[TextColor, _preferences.FreeTextColor ?? s_inkColors[0]], [TextSize, _preferences.FreeTextSize ?? 10]],
        "draw" => [[InkColor, _preferences.InkColor ?? s_inkColors[0]], [InkThickness, _preferences.InkThickness ?? 1], [InkOpacity, _inkOpacity / 100.0]],
        _ => [],
    };

    // With an annotation selected, its own colour or size changes, not the default of the tool (F11).
    void SetOption(int type, object value, Action remember)
    {
        if (Current is not { ViewState: { } view } tab) return;
        if (!view.Selected) remember();
        tab.RunInPage("option", type, value);
        UpdateRibbon();
    }

    void IRibbonHost.SetColor(Color color)
    {
        var css = Theme.Graphite.ToCss(color);
        switch (Current?.ViewState?.Tool)
        {
            case "highlight" or "comment":
                SetOption(HighlightColor, css, () => _preferences = _preferences with { HighlightColor = css });
                break;
            case "text":
                SetOption(TextColor, css, () => _preferences = _preferences with { FreeTextColor = css });
                break;
            case "draw":
                SetOption(InkColor, css, () => _preferences = _preferences with { InkColor = css });
                break;
        }
    }

    void IRibbonHost.SetSlider(string id, int value)
    {
        switch (id)
        {
            case "highlightThickness":
                SetOption(HighlightThickness, value, () => _highlightThickness = value);
                break;
            case "textSize":
                SetOption(TextSize, value, () => _preferences = _preferences with { FreeTextSize = value });
                break;
            case "inkThickness":
                SetOption(InkThickness, value, () => _preferences = _preferences with { InkThickness = value });
                break;
            case "inkOpacity":
                SetOption(InkOpacity, value / 100.0, () => _inkOpacity = value);
                break;
        }
    }

    // ---- What each command does ----

    void IRibbonHost.Run(string id)
    {
        var keyboard = _ribbon.ContainsFocus;
        _ribbon.EndPeek();
        if (keyboard || id == "find") FocusDocument();
        if (!((IRibbonHost)this).StateOf(id).Enabled) return; // the search lists what cannot be used now too
        if (RunInWindow(id) || Current is not { } tab) return;
        Ui.Run(() => RunInDocumentAsync(tab, id));
    }

    // The page's own commands: ribbon.js, with pdf.js's numbers.
    async Task RunInDocumentAsync(DocumentTab tab, string id)
    {
        // A tool of the page ends the editing of text first, what was typed is applied (F24); when it cannot be, its banner says why.
        if (tab.TextMode && id is "select" or "hand" or "highlight" or "comment" or "text" or "draw" or "image")
        {
            await StopTextEditAsync(tab).ConfigureAwait(true);
            if (tab.TextMode) return;
        }
        // Just after an edit the page is loaded again: the command waits for it instead of being lost.
        if (tab.State == TabState.Loading && !await tab.WaitReadyAsync(ReloadWaitTimeout).ConfigureAwait(true)) return;
        if (!IsOpen(tab)) return;
        switch (id)
        {
            case "image" or "present":
                await tab.RunInPageAsClickAsync(id).ConfigureAwait(true);
                break;
            case "showAll":
                _highlightsShown = !_highlightsShown;
                tab.RunInPage("option", HighlightShowAll, _highlightsShown);
                UpdateRibbon();
                break;
            default:
                var (command, value) = s_inPage.GetValueOrDefault(id, (id, 0));
                tab.RunInPage(command, value, options: OptionsOf(id));
                break;
        }
    }

    static readonly Dictionary<string, (string Command, int Value)> s_inPage = new(StringComparer.Ordinal)
    {
        ["pages"] = ("side", ThumbnailsView),
        ["outline"] = ("side", OutlineView),
        ["attachments"] = ("side", AttachmentsView),
        ["layers"] = ("side", LayersView),
        ["continuous"] = ("scroll", 0),
        ["sideways"] = ("scroll", 1),
        ["grid"] = ("scroll", 2),
        ["single"] = ("scroll", 3),
        ["onePage"] = ("spread", 0),
        ["twoPages"] = ("spread", 1),
        ["twoCover"] = ("spread", 2),
        ["fitPage"] = ("fit", 2),
        ["fitWidth"] = ("fit", 3),
    };

    // The commands the window does itself. False: the page's.
    bool RunInWindow(string id)
    {
        var tab = Current;
        Action? act = id switch
        {
            "open" => OpenWithDialog,
            "save" => () => SaveActive(saveAs: false),
            "saveAs" => () => SaveActive(saveAs: true),
            "flatten" => FlattenActive,
            "closeTab" => CloseActiveTab,
            "sign" => () => Ui.Run(SignButtonAsync),
            "signs" => ManageSignatures,
            "edit" => ToggleTextEdit,
            "combine" => () => tab?.RequestCombine(),
            "password" => () => tab?.RequestPassword(),
            "ocr" => () => tab?.RequestOcr(),
            "redact" => () =>
            {
                if (tab is { RedactMode: true }) _ribbon.ShowTab(RibbonCommands.RedactTab);
                else tab?.RequestRedact();
            },
            "redactSave" => () => tab?.RequestRedactedCopy(),
            "redactStop" => () => tab?.StopRedact(),
            "restoreSession" => () => SetRestoreSession(!RestoreSession),
            "register" => () => RegisterAssociations(register: true),
            "unregister" => () => RegisterAssociations(register: false),
            "clearRecent" => () => ChangeRecent(r => r.Clear()),
            "reload" => ReloadActive,
            "about" => ShowAbout,
            "exit" => Close,
            _ => null,
        };
        if (act is null) return false;
        act();
        return true;
    }

    // ---- Menus. The hidden test window never shows one. ----

    void ShowRibbonFileMenu()
    {
        if (HiddenTestWindow) return;
        _ribbon.EndPeek();
        var menu = NewFileMenu();
        _ribbon.FileOpen = true;
        menu.Closed += (_, _) =>
        {
            _ribbon.FileOpen = false;
            BeginInvoke(menu.Dispose);
        };
        menu.Show(_ribbon.FileMenuOwner, _ribbon.FileMenuAt);
    }

    RibbonFileMenu NewFileMenu()
    {
        var paths = RecentFileList.ToList();
        return new RibbonFileMenu(this, [.. paths.Select(p => (DisplayText.Sanitize(Path.GetFileName(p)), DisplayText.Sanitize(Path.GetDirectoryName(p) ?? "", DisplayText.MaxPathElements)))],
            index => Ui.Run(() => OpenRecentAsync(paths[index])), Screen.FromControl(this).WorkingArea.Height);
    }

    // Test mode: a menu of the ribbon, not shown, and where it opens (file, sign; pages: the right click on a thumbnail, F21).
    public (ToolStripDropDown Menu, Control Owner, Point At) RibbonMenu(string id)
    {
        if (id == "file") return (NewFileMenu(), _ribbon.FileMenuOwner, _ribbon.FileMenuAt);
        if (id == "pages")
        {
            FillPagesMenu();
            return (_pagesMenu, (Control?)Current?.Control ?? this, _pagesMenuAt);
        }
        FillSignMenu();
        return (_signMenu, _ribbon, _ribbon.SignMenuAt);
    }

    void ShowRibbonSignMenu(Control owner, Point at)
    {
        FillSignMenu();
        Ui.Run(RefreshSignaturesAsync);
        if (!HiddenTestWindow) _signMenu.Show(owner, at);
    }

    // ---- Keys (TryShortcut): Ctrl+F1 the size, Alt+Q the search, Alt and a letter a tab. ----

    Action? RibbonShortcut(Keys keys)
    {
        if (keys == (Keys.Control | Keys.F1)) return _ribbon.ToggleSize;
        if (keys == (Keys.Alt | Keys.Q)) return _ribbon.BeginSearch;
        if ((keys & Keys.Modifiers) == Keys.Alt && s_tabKeys.TryGetValue(keys & Keys.KeyCode, out var id)) return () => _ribbon.FocusTab(id);
        return null;
    }

    // Read when the first document opens.
    string RibbonScript() => _ribbonScript ??= "\n" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "bridge", "ribbon.js")) + "();";

    // ---- Test mode ----

    // The File menu by the ids of the old one, and the commands that were in Tools.
    IReadOnlyList<FileMenuItemState> RibbonFileMenuState() =>
        [.. RibbonFileMenu.Commands.Select(RibbonCommands.Get).Select(c => new FileMenuItemState(c.Id, c.Label(), c.Shortcut?.Invoke() ?? "", ((IRibbonHost)this).StateOf(c.Id).Enabled))];

    IReadOnlyList<ToolsMenuItemState> RibbonToolsState() =>
        [.. new[] { RestoreSessionId, "register", "unregister", AboutId }.Select(id =>
        {
            var state = ((IRibbonHost)this).StateOf(id);
            return new ToolsMenuItemState(id, RibbonCommands.Get(id).Label(), state.On, state.Enabled);
        })];

    bool ClickRibbonFileMenu(string id)
    {
        using var menu = NewFileMenu();
        if (menu.Items[id] is not { Enabled: true } item) return false;
        item.PerformClick();
        return true;
    }

    public bool ClickRibbon(string id)
    {
        if (RibbonCommands.Tabs.Any(t => "tab:" + t.Id == id))
        {
            _ribbon.ShowTab(id["tab:".Length..]);
            return true;
        }
        if (RibbonCommands.All.All(c => c.Id != id) || !((IRibbonHost)this).StateOf(id).Enabled) return false;
        ((IRibbonHost)this).Run(id);
        return true;
    }

    public void SetRibbonOption(string id, string value)
    {
        if (id == "color") ((IRibbonHost)this).SetColor(ColorTranslator.FromHtml(value));
        else ((IRibbonHost)this).SetSlider(id, int.Parse(value, CultureInfo.InvariantCulture));
    }

    public void SetRibbonSize(string size)
    {
        _ribbon.SizeNow = Enum.Parse<RibbonSize>(size);
    }

    public RibbonReport ReportRibbon()
    {
        var bottom = _status.Items.OfType<RibbonButton>().Select(i => ((ToolStripItem)i, i.Bounds.Right <= _status.Width));
        var items = bottom.Concat(_ribbon.ItemsNow()).Select(i => (Item: i.Item1, Shown: i.Item2)).Select(i => new RibbonItemReport(i.Item.Name ?? "", i.Item.Text ?? "", i.Item.Enabled, i.Item is ToolStripButton { Checked: true },
            i.Item is RibbonButton { Dimmed: true }, i.Shown, i.Item.Bounds, i.Item.Owner is { IsHandleCreated: true } owner ? owner.Handle : IntPtr.Zero)).ToList();
        return new RibbonReport(_ribbon.Tab, [.. _ribbon.TabsShown], _ribbon.OneLine, _ribbon.GroupsShown, _ribbon.Height, FullScreen && !_ribbon.Visible && !_strip.Visible && !_status.Visible, items,
            [.. _status.Items.Cast<ToolStripItem>().Where(i => i.Name is "pageCount" or "message" or "zoomPercent").Select(i => (i.Name!, i.Text ?? ""))]);
    }
}
