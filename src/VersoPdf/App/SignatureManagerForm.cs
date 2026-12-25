using VersoPdf.Flatten;
using VersoPdf.Localization;
using VersoPdf.Signatures;
using VersoPdf.Theme;

namespace VersoPdf.App;

// F19: "Manage signatures". A list of labels (the default one tagged), no preview (the host never decodes an image).
// Every action goes through SignatureManager; the list is read again after each one and when the dialog comes back to the front.
// "Use" closes the dialog; the window then inserts the selected signature, as its Sign menu does.
public sealed class SignatureManagerForm : GraphiteDialog
{
    readonly SignatureManager _manager;
    readonly ListBox _list;
    readonly Button _use;
    readonly Button _setDefault;
    readonly Button _rename;
    readonly Button _delete;
    string? _defaultId;

    public SignatureManagerForm(SignatureManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
        Text = Strings.SignatureManagerTitle;
        KeyPreview = true;
        _list = new ListBox
        {
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = LogicalToDeviceUnits(30),
            Width = LogicalToDeviceUnits(320),
            Height = LogicalToDeviceUnits(240),
            IntegralHeight = false,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Graphite.Pick(Graphite.Field, SystemColors.Window),
            ForeColor = Graphite.Pick(Graphite.Text, SystemColors.WindowText),
            Margin = new Padding(3, 3, 12, 3),
        };
        _list.DrawItem += DrawItem;
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => Run(() => _manager.SetDefault(SelectedId));
        _use = ThemedButton(Strings.ButtonUse);
        _use.Click += (_, _) => Use();
        _setDefault = Command(Strings.ButtonSetDefault, () => _manager.SetDefault(SelectedId));
        _rename = Command(Strings.ButtonRename, () => _manager.Rename(this, SelectedId));
        _delete = Command(Strings.ButtonDelete, () => _manager.Delete(this, SelectedId));
        var create = Command(Strings.ButtonCreate, _manager.Create);
        var add = Command(Strings.ButtonAdd, _manager.Add);
        var folder = Command(Strings.ButtonOpenFolder, _manager.OpenFolder);
        var close = ThemedButton(Strings.ButtonClose);
        close.DialogResult = DialogResult.Cancel;
        CancelButton = close;
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
        };
        foreach (var b in new[] { _use, _setDefault, _rename, _delete, create, add, folder, close })
        {
            b.MinimumSize = new Size(LogicalToDeviceUnits(120), 0);
            buttons.Controls.Add(b);
        }
        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Dock = DockStyle.Fill,
        };
        layout.Controls.Add(_list, 0, 0);
        layout.Controls.Add(buttons, 1, 0);
        Controls.Add(layout);
        Fill(null);
    }

    string SelectedId => _list.SelectedItem is SignatureImage s ? s.Id : "";

    Button Command(string text, Action action)
    {
        var b = ThemedButton(text);
        b.Click += (_, _) => Run(action);
        return b;
    }

    void Use()
    {
        if (_manager.Use(SelectedId))
            DialogResult = DialogResult.OK;
        else
            Fill(null); // the file is gone, or signing became unavailable
    }

    // Runs an action, then shows the list again, keeping the selected file when it is still there.
    void Run(Action action)
    {
        var selected = _list.SelectedItem is SignatureImage s ? s.Id : null;
        action();
        Fill(selected);
    }

    void Fill(string? selectedId)
    {
        _manager.Refresh();
        _defaultId = _manager.EffectiveDefault?.Id;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var item in _manager.Items) _list.Items.Add(item);
        _list.EndUpdate();
        var index = _manager.Items.ToList().FindIndex(i => i.Id == selectedId);
        _list.SelectedIndex = index >= 0 ? index : _list.Items.Count > 0 ? 0 : -1;
        UpdateButtons();
    }

    void UpdateButtons()
    {
        var any = _list.SelectedIndex >= 0;
        _use.Enabled = any && _manager.CanUse;
        _setDefault.Enabled = any;
        _rename.Enabled = any;
        _delete.Enabled = any;
    }

    // Files added or removed by hand while the dialog is open.
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        Fill(_list.SelectedItem is SignatureImage s ? s.Id : null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnKeyDown(e);
        if (_list.SelectedIndex < 0) return;
        if (e.KeyCode == Keys.F2)
        {
            e.Handled = true;
            Run(() => _manager.Rename(this, SelectedId));
        }
        else if (e.KeyCode == Keys.Delete)
        {
            e.Handled = true;
            Run(() => _manager.Delete(this, SelectedId));
        }
    }

    // Label on the left, "Default" dimmed on the right of the effective default.
    void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count || _list.Items[e.Index] is not SignatureImage item) return;
        GraphiteDialog.DrawListItem(e, DisplayText.Sanitize(item.Label), _defaultId == item.Id ? Strings.SignatureDefaultTag : null);
    }
}
