using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using VersoPdf.App;
using VersoPdf.Windowing;

namespace VersoPdf.TestMode;

// Control pipe for the E2E tests. Frames: 4-byte little-endian length + UTF-8 JSON, 64 KiB max, one request per connection.
public sealed class TestControlServer(string scope, MainForm form, ScriptedPrompt prompt, RecordingLauncher launcher, RecordingRecycleBin recycleBin) : IDisposable
{
    const int MaxFrame = 64 * 1024;
    readonly CancellationTokenSource _stop = new();

    public static string PipeName(string scope) => $"{Product.TestPipePrefix}{WindowsIdentity.GetCurrent().User!.Value}.{scope}";

    // Current user only, NETWORK explicitly denied (F1).
    public static NamedPipeServerStream CreatePipe(string scope)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(PipeName(scope), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public void Start() => _ = Task.Run(AcceptLoopAsync);

    async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var pipe = CreatePipe(scope);
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return;
            }
            _ = Task.Run(() => ServeAsync(pipe));
        }
    }

    async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var len = new byte[4];
            await pipe.ReadExactlyAsync(len, timeout.Token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(len);
            if (size is <= 0 or > MaxFrame) return;
            var body = new byte[size];
            await pipe.ReadExactlyAsync(body, timeout.Token).ConfigureAwait(false);
            var response = JsonSerializer.SerializeToUtf8Bytes(Execute(body));
            BinaryPrimitives.WriteInt32LittleEndian(len, response.Length);
            await pipe.WriteAsync(len, timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(response, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or EndOfStreamException) { }
    }

    JsonObject Execute(byte[] body)
    {
        try
        {
            var request = JsonNode.Parse(body)?.AsObject();
            if (request?["v"]?.GetValue<int>() != 1) return Error("bad version");
            switch (request["cmd"]?.GetValue<string>())
            {
                case "getState":
                    // A state seen by a test implies its settings are on disk (the application writes them in the background).
                    form.FlushSettings(TimeSpan.FromSeconds(5));
                    JsonObject? state = null;
                    if (!form.IsDisposed && form.IsHandleCreated)
                    {
                        try
                        {
                            state = form.Invoke(GetState);
                        }
                        catch (ObjectDisposedException) { } // the window was disposed while the state was being built
                        catch (InvalidOperationException) when (form.IsDisposed || form.Disposing || !form.IsHandleCreated) { }
                    }
                    // Again: a change made between the first flush and the snapshot (a prompt shown right after its settings change) is on disk too.
                    form.FlushSettings(TimeSpan.FromSeconds(5));
                    // The window is gone and the process is finishing its disk writes before exiting (F5).
                    state ??= new JsonObject { ["closing"] = true, ["pendingSaves"] = form.PendingWrites, ["windowCount"] = 0, ["tabs"] = new JsonArray() };
                    return new JsonObject { ["ok"] = true, ["state"] = state };
                case "inspectMenu":
                    {
                        var id = request["id"]?.GetValue<string>() ?? throw new FormatException("missing id");
                        var path = request["path"]?.GetValue<string>();
                        var menu = form.Invoke(() => MenuInspector.Inspect(form, id, path));
                        return new JsonObject { ["ok"] = true, ["menu"] = menu };
                    }
                case "inspectRibbonMenu":
                    {
                        var id = request["id"]?.GetValue<string>() ?? throw new FormatException("missing id");
                        var path = request["path"]?.GetValue<string>();
                        return new JsonObject { ["ok"] = true, ["menu"] = form.Invoke(() => MenuInspector.InspectRibbon(form, id, path)) };
                    }
                case "answerNextPrompt":
                    prompt.Enqueue(request["answer"]?.GetValue<string>() ?? ScriptedPrompt.Cancel);
                    return Ok();
                case "command":
                    return RunCommand(request["name"]?.GetValue<string>(), request);
                default:
                    return Error("unknown command");
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return Error(e.Message);
        }
    }

    // Test-only commands, each the effect of a user action (menu, shortcut, window button).
    JsonObject RunCommand(string? name, JsonObject args)
    {
        int Int(string key) => args[key]?.GetValue<int>() ?? throw new FormatException("missing " + key);
        Action? action = name switch
        {
            "open" => form.OpenWithDialog,
            "nextTab" => form.NextTab,
            "previousTab" => form.PreviousTab,
            "activateTab" => () => form.ActivateTab(Int("index")),
            "closeTab" => args.ContainsKey("index") ? () => form.CloseTab(Int("index")) : form.CloseActiveTab,
            // F2: a shortcut as the WebView2 gives it to the window ("Control, PageDown").
            "shortcut" => () =>
            {
                if (!Enum.TryParse<Keys>(args["keys"]?.GetValue<string>(), out var keys) || !form.PressShortcut(keys)) throw new FormatException("no such shortcut");
            },
            // F29: a command of the ribbon by id, or "tab:<id>"; an option of the tool in use (color, or the id of a slider); the size (Auto, Full, Line, Tabs).
            "ribbon" => () =>
            {
                if (!form.ClickRibbon(args["id"]?.GetValue<string>() ?? "")) throw new FormatException("no such enabled ribbon command");
            },
            "ribbonOption" => () => form.SetRibbonOption(args["id"]?.GetValue<string>() ?? "", args["value"]?.GetValue<string>() ?? ""),
            // The bars of a presentation: WebView2 grants full screen to the page of a window on a screen only, never in the hidden test window.
            "fullScreen" => () => form.SetFullScreen(args["on"]?.GetValue<bool>() ?? false),
            "ribbonSize" => () => form.SetRibbonSize(args["size"]?.GetValue<string>() ?? ""),
            "minimizeWindow" => () => form.WindowState = FormWindowState.Minimized,
            "save" => () => form.SaveActive(saveAs: false),
            "reload" => form.ReloadActive, // F30: the F5 key
            "saveAs" => () => form.SaveActive(saveAs: true),
            "flatten" => form.FlattenActive,
            "editText" => form.ToggleTextEdit, // F24
            "addSignature" => form.AddSignature,
            "insertSignature" => () => form.InsertSignature(Int("index")),
            "registerAssociations" => () => form.RegisterAssociations(),
            "dismissBanner" => () => form.Tabs[Int("index")].DismissBanner(),
            // F21: a button of a tab's banner by id (save, undoPages, flatten, dismiss; also reload, wait).
            "bannerAction" => () =>
            {
                if (!form.Tabs[Int("index")].ClickBanner(args["action"]?.GetValue<string>() ?? "")) throw new FormatException("no such banner button");
            },
            // F19: the dialog through IUserPrompt.ManageSignatures (answers queued before), the Sign button and its menu.
            "manageSignatures" => form.ManageSignatures,
            // F21: a click on an item of the pages menu (turnLeft, turnRight, cut, copy, paste, delete, insert, extract).
            "pagesMenu" => () =>
            {
                if (!form.ClickPagesMenu(args["id"]?.GetValue<string>() ?? "")) throw new FormatException("no such enabled pages menu item");
            },
            "signButton" => form.ClickSignButton,
            "signMenu" => () =>
            {
                if (!form.ClickSignMenu(args["id"]?.GetValue<string>() ?? "")) throw new FormatException("no such enabled sign menu item");
            },
            // F20: Ctrl+Shift+T, and a click on a Tools menu item (restoreSession, register, unregister).
            "reopenClosedTab" => form.ReopenClosedTab,
            "toolsMenu" => () =>
            {
                if (!form.ClickToolsMenu(args["id"]?.GetValue<string>() ?? "")) throw new FormatException("no such enabled tools menu item");
            },
            // F18: the client area as the window draws it, PNG at the test's path.
            "snapshot" => () => Snapshot(args["path"]?.GetValue<string>() ?? throw new FormatException("missing path")),
            // F15: a click on a File menu item (open, recent:<i>, clearRecent, save, saveAs, flatten, closeTab, exit).
            "menu" => () =>
            {
                if (!form.ClickFileMenu(args["id"]?.GetValue<string>() ?? "")) throw new FormatException("no such enabled menu item");
            },
            // E-CR-06: an exception escaping a UI handler (reaches Application.ThreadException).
            "throwInHandler" => () => form.BeginInvoke(() => throw new InvalidOperationException("test: throwInHandler")),
            "setPlacement" => () => form.SetPlacement(new PixelRect(Int("x"), Int("y"), Int("width"), Int("height")), args["maximized"]?.GetValue<bool>() ?? false),
            "closeWindow" => null,
            _ => throw new FormatException("unknown command name"),
        };
        if (form.IsDisposed || !form.IsHandleCreated) return Error("closing");
        try
        {
            if (action is null)
            {
                form.BeginInvoke(form.Close);
                return Ok();
            } // the reply must leave before the process exits
            form.Invoke(action);
        }
        catch (InvalidOperationException e) when (e is ObjectDisposedException || form.IsDisposed || form.Disposing || !form.IsHandleCreated)
        {
            return Error("closing");
        }
        return Ok();
    }

    static JsonObject Ok() => new() { ["ok"] = true };

    static JsonObject Error(string message) => new() { ["ok"] = false, ["error"] = message };

    // Runs on the UI thread.
    JsonObject GetState()
    {
        var tabs = new JsonArray();
        var served = new JsonArray();
        foreach (var t in form.Tabs.ToList())
        {
            tabs.Add(new JsonObject
            {
                ["path"] = t.Path, ["origin"] = t.Origin, ["state"] = t.State.ToString(), ["numPages"] = t.NumPages,
                ["fingerprint"] = t.Fingerprint, ["failureReason"] = t.FailureReason, ["rejectedMessages"] = t.RejectedMessages,
                ["reloads"] = t.Reloads, ["dirty"] = t.Dirty, ["previewOf"] = t.PreviewOf, ["referenceSha256"] = t.Document.Sha256,
                ["banner"] = t.Banner, ["bannerText"] = t.BannerText, ["changesLost"] = t.ChangesLost,
                ["webViewBackground"] = Hex(t.Control.DefaultBackgroundColor),
                // F21
                ["pagesAltered"] = t.PagesAltered,
                ["pagesTools"] = t.PagesTools is { } tools ? new JsonObject { ["level"] = tools.Level, ["reason"] = tools.Reason } : null,
                ["workingCopy"] = t.WorkingCopy is not null,
                // F24
                ["textMode"] = t.TextMode, ["textEditing"] = t.TextEditing, ["textChanged"] = t.TextChanged, ["textNotice"] = t.TextNoticeReason,
                // F28
                ["redactMode"] = t.RedactMode, ["marks"] = t.Marks, ["marksPending"] = t.MarksPending, ["redacting"] = t.Redacting,
                ["signed"] = t.Signed,
                ["signedPagesAcknowledged"] = t.SignedPagesAcknowledged,
                ["bannerButtons"] = new JsonArray([.. t.BannerButtons.Select(b => (JsonNode)JsonValue.Create(b))]),
                ["lastPage"] = t.LastPage,
                // F20, F21: a session tab not loaded yet; its WebView2 is created; the page applied the last pagesPolicy; the page is locked by an operation
                ["pending"] = t.IsPending,
                ["hasWebView2"] = t.Control.CoreWebView2 is not null,
                ["pagesPolicyApplied"] = t.PagesPolicyApplied,
                ["pagesBusy"] = t.PagesBusy,
                // F7, F19: a signature insertion has not been answered by the page yet
                ["inserting"] = t.Inserting,
            });
            foreach (var s in t.Server.Served)
                served.Add(new JsonObject { ["origin"] = t.Origin, ["method"] = s.Method, ["path"] = s.Path, ["status"] = s.Status, ["hasRange"] = s.HasRange });
        }
        var core = form.Tabs.Select(t => t.Control.CoreWebView2).FirstOrDefault(c => c is not null);
        var settings = core?.Settings;
        var allowDrop = form.Tabs.Count > 0 ? form.Tabs[0].Control.AllowExternalDrop : (bool?)null;
        var placement = form.CurrentPlacement();
        var actual = form.Bounds;
        var menu = new JsonArray([.. form.FileMenuState().Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id,
            ["text"] = i.Text,
            ["shortcut"] = i.Shortcut,
            ["enabled"] = i.Enabled,
        })]);
        return new JsonObject
        {
            ["windowTitle"] = form.Text, ["activeTab"] = form.ActiveTabIndex, ["pendingSaves"] = form.PendingSaves,
            ["signatures"] = new JsonArray([.. form.SignatureNames.Select(n => JsonValue.Create(n))]),
            ["browserPid"] = core is null ? 0 : (int)core.BrowserProcessId, ["settingsPath"] = form.SettingsPath,
            ["externalUrls"] = new JsonArray([.. launcher.Opened.Select(u => (JsonNode)JsonValue.Create(u))]),
            ["window"] = new JsonObject
            {
                ["placement"] = new JsonObject { ["x"] = placement.Bounds.X, ["y"] = placement.Bounds.Y, ["width"] = placement.Bounds.Width,
                    ["height"] = placement.Bounds.Height, ["maximized"] = placement.Maximized, ["dpi"] = placement.Dpi, ["monitor"] = placement.Monitor },
                ["actual"] = new JsonObject { ["x"] = actual.X, ["y"] = actual.Y, ["width"] = actual.Width, ["height"] = actual.Height,
                    ["minimized"] = form.WindowState == FormWindowState.Minimized },
                ["icon"] = new JsonObject { ["matchesAppIcon"] = MatchesAppIcon(form.Icon) },
            },
            ["recentFiles"] = new JsonArray([.. form.RecentFileList.Select(p => (JsonNode)JsonValue.Create(p))]),
            // F19
            ["signatureItems"] = new JsonArray([.. form.SignatureItems().Select(s => (JsonNode)new JsonObject
            {
                ["file"] = s.File,
                ["label"] = s.Label,
                ["isDefault"] = s.IsDefault,
            })]),
            ["signMenuOpens"] = form.SignMenuOpens,
            // F21: how many times a right click on a thumbnail opened the pages menu
            ["pagesMenuOpens"] = form.PagesMenuOpens,
            ["pagesMenuOpen"] = form.PagesMenuOpen,
            ["recycled"] = new JsonArray([.. recycleBin.Recycled.Select(p => (JsonNode)JsonValue.Create(p))]),
            // F20
            ["closedTabs"] = new JsonArray([.. form.ClosedTabList.Select(p => (JsonNode)JsonValue.Create(p))]),
            ["restoreSession"] = form.RestoreSession,
            ["toolsMenu"] = new JsonArray([.. form.ToolsMenuState().Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id,
                ["text"] = i.Text,
                ["checked"] = i.Checked,
                ["enabled"] = i.Enabled,
            })]),
            ["fileMenu"] = menu,
            // F29
            ["ribbon"] = Ribbon(form.ReportRibbon()),
            ["windowCount"] = Application.OpenForms.Cast<Form>().Count(f => f.Visible), ["tabs"] = tabs, ["servedRequests"] = served,
            ["prompts"] = new JsonArray([.. prompt.Shown.Select(p => (JsonNode)new JsonObject
            {
                ["kind"] = p.Kind,
                ["text"] = p.Text,
                ["code"] = p.Code,
                ["folder"] = p.Folder,
                ["purpose"] = p.Purpose,
            })]),
            ["browserSettings"] = settings is null ? null : new JsonObject
            {
                ["devToolsEnabled"] = settings.AreDevToolsEnabled, ["defaultContextMenusEnabled"] = settings.AreDefaultContextMenusEnabled,
                ["browserAcceleratorKeysEnabled"] = settings.AreBrowserAcceleratorKeysEnabled, ["statusBarEnabled"] = settings.IsStatusBarEnabled,
                ["zoomControlEnabled"] = settings.IsZoomControlEnabled, ["pinchZoomEnabled"] = settings.IsPinchZoomEnabled,
                ["swipeNavigationEnabled"] = settings.IsSwipeNavigationEnabled, ["generalAutofillEnabled"] = settings.IsGeneralAutofillEnabled,
                ["passwordAutosaveEnabled"] = settings.IsPasswordAutosaveEnabled, ["hostObjectsAllowed"] = settings.AreHostObjectsAllowed,
                ["allowExternalDrop"] = allowDrop,
            },
        };
    }

    static JsonObject Ribbon(RibbonReport r) => new JsonObject
    {
        ["tab"] = r.Tab,
        ["tabs"] = new JsonArray([.. r.Tabs.Select(t => (JsonNode)JsonValue.Create(t))]),
        ["oneLine"] = r.OneLine,
        ["groupsShown"] = r.GroupsShown,
        ["height"] = r.Height,
        ["fullScreen"] = r.FullScreen,
        ["items"] = new JsonArray([.. r.Items.Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id,
            ["text"] = i.Text,
            ["enabled"] = i.Enabled,
            ["on"] = i.On,
            ["dimmed"] = i.Dimmed,
            ["shown"] = i.Shown,
            ["x"] = i.Bounds.X,
            ["y"] = i.Bounds.Y,
            ["width"] = i.Bounds.Width,
            ["height"] = i.Bounds.Height,
            ["window"] = i.Window.ToInt64(),
        })]),
        ["status"] = new JsonObject([.. r.Status.Select(s => KeyValuePair.Create<string, JsonNode?>(s.Id, JsonValue.Create(s.Text)))]),
    };

    static string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    // The whole window drawn by DrawToBitmap (WM_PRINT, works off screen), cropped to the client area.
    void Snapshot(string path)
    {
        using var window = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(window, new Rectangle(Point.Empty, form.Size));
        var origin = form.PointToScreen(Point.Empty);
        var client = new Rectangle(origin.X - form.Left, origin.Y - form.Top, form.ClientSize.Width, form.ClientSize.Height);
        using var cropped = window.Clone(Rectangle.Intersect(client, new Rectangle(Point.Empty, window.Size)), window.PixelFormat);
        cropped.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    // F16: the window's 32 px image is the embedded icon's, pixel for pixel.
    static bool MatchesAppIcon(Icon? icon)
    {
        if (icon is null) return false;
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream(Product.IconResource);
        if (stream is null) return false;
        using var expectedIcon = new Icon(stream, 32, 32);
        using var actualIcon = new Icon(icon, 32, 32);
        using var expected = expectedIcon.ToBitmap();
        using var actual = actualIcon.ToBitmap();
        if (expected.Size != actual.Size) return false;
        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                if (expected.GetPixel(x, y) != actual.GetPixel(x, y)) return false;
            }
        }
        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
