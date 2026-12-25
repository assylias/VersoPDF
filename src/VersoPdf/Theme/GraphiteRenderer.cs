using System.Drawing.Drawing2D;
using VersoPdf.Resilience;
using VersoPdf.Windowing;

namespace VersoPdf.Theme;

// F18: drop-down menus and context menus in Graphite, "Windows 11 without icons": MenuSurface, 1 px MenuBorder, 8 px corners and
// shadow (DWM), 4 px padding, items 30 px high, rounded hover inset, labels left-aligned, shortcuts right-aligned in Muted, an
// amber check column only in menus with a checked item. The menus are measured and laid out by StyleDropDown and drawn here at the
// same positions. Set for every strip by ToolStripManager.Renderer; the ribbon's strips have their own (F29).
public sealed class GraphiteRenderer : ToolStripProfessionalRenderer
{
    // Logical pixels (96 DPI), scaled to the strip's DPI.
    const int MenuPadding = 4;
    const int MenuItemHeight = 30;
    const int MenuSeparatorHeight = 9;
    const int SeparatorInset = 8;
    // Inside the hover rectangle: text from its left edge, shortcuts from its right edge.
    const int TextInset = 12;
    const int CheckColumn = 16;
    const int CheckGap = 8;
    const int ShortcutGap = 24;
    const int MenuMinWidth = 200;
    const int MenuMaxWidth = 640;
    const float MenuFontPixels = 12f; // 9 pt at 96 DPI
    const TextFormatFlags MeasureFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

    public GraphiteRenderer()
        : base(new GraphiteColorTable())
    {
        RoundedEdges = false;
    }

    // Pressed covers an open drop-down (ToolStripDropDownItem.Pressed); DropDown itself is not read: it would be created.
    static bool IsHot(ToolStripItem item) => item.Enabled && (item.Selected || item.Pressed);

    // ---- Drop-down menus: layout (padding, item height, columns) and the rounded corners of their window ----

    // The Windows 11 look that drawing alone cannot give; called by the application on every drop-down menu (Sign, the tab list,
    // the ribbon's size and "more" menus, the tool search). Idempotent; follows items added later (menus rebuilt when they open).
    public static void StyleDropDown(ToolStripDropDownMenu menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        menu.ItemAdded -= OnMenuItemsChanged;
        menu.ItemAdded += OnMenuItemsChanged;
        menu.ItemRemoved -= OnMenuItemsChanged;
        menu.ItemRemoved += OnMenuItemsChanged;
        menu.Opening -= OnMenuOpening;
        menu.Opening += OnMenuOpening;
        menu.HandleCreated -= OnMenuHandleCreated;
        menu.HandleCreated += OnMenuHandleCreated;
        menu.DropShadowEnabled = true;
        s_styled.AddOrUpdate(menu, menu);
        Restyle(menu);
        if (menu.IsHandleCreated) RoundCorners(menu);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolStripDropDownMenu, object> s_styled = [];

    // The optional columns of a menu; the sizing and the drawing share them.
    readonly record struct MenuColumns(bool Check);

    static MenuColumns ColumnsOf(ToolStrip menu) =>
        new(menu.Items.OfType<ToolStripMenuItem>().Any(i => i.Checked || i.CheckOnClick));

    // Menu coordinates, device pixels: where labels start, where labels and shortcuts end.
    static int LabelLeft(ToolStrip menu, MenuColumns columns) =>
        Scale(menu, MenuPadding + TextInset + (columns.Check ? CheckColumn + CheckGap : 0));

    static int ContentRight(ToolStrip menu) => menu.Width - Scale(menu, MenuPadding + TextInset);

    // The menu font: Segoe UI Variable Text (Windows 11) or Segoe UI, 9 pt, in device pixels for the menu's DPI.
    static readonly Dictionary<int, Font> s_menuFonts = [];
    static readonly Lazy<string> s_menuFamily = new(() =>
    {
        using var installed = new System.Drawing.Text.InstalledFontCollection();
        return installed.Families.Any(f => f.Name == "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    });

    internal static string MenuFamily => s_menuFamily.Value;

    static Font MenuFont(int dpi)
    {
        lock (s_menuFonts)
        {
            if (!s_menuFonts.TryGetValue(dpi, out var font))
            {
                font = new Font(s_menuFamily.Value, MenuFontPixels * dpi / 96f, FontStyle.Regular, GraphicsUnit.Pixel);
                s_menuFonts[dpi] = font;
            }
            return font;
        }
    }

    // WinForms sizes a drop-down from its texts alone and clips items made wider (measured, F18): the menu is laid out
    // here instead, at its current DPI (again at each opening: it may open on another monitor). Items get a fixed size (AutoSize
    // off), the menu a fixed width; the 4 px above and below are margins of the first and last items.
    static void Restyle(ToolStripDropDownMenu menu)
    {
        menu.ShowImageMargin = false;
        menu.ShowCheckMargin = false;
        menu.Font = MenuFont(menu.DeviceDpi);
        var columns = ColumnsOf(menu);
        var labels = 0;
        var shortcuts = 0;
        foreach (var item in menu.Items.OfType<ToolStripMenuItem>())
        {
            labels = Math.Max(labels, TextRenderer.MeasureText(item.Text ?? "", menu.Font, Size.Empty, MeasureFlags).Width);
            if (!string.IsNullOrEmpty(item.ShortcutKeyDisplayString))
                shortcuts = Math.Max(shortcuts, TextRenderer.MeasureText(item.ShortcutKeyDisplayString, menu.Font, Size.Empty, MeasureFlags).Width);
        }
        var width = LabelLeft(menu, columns) + labels + Scale(menu, MenuPadding + TextInset);
        if (shortcuts > 0) width += Scale(menu, ShortcutGap) + shortcuts;
        width = Math.Clamp(width, Scale(menu, MenuMinWidth), Scale(menu, MenuMaxWidth));
        menu.MinimumSize = new Size(width, 0);
        menu.MaximumSize = new Size(width, 0);

        const int border = 1;
        var pad = Scale(menu, MenuPadding);
        var items = menu.Items.Cast<ToolStripItem>().ToList();
        for (var i = 0; i < items.Count; i++)
        {
            var top = i == 0 ? Math.Max(0, border + pad - menu.Padding.Top) : 0;
            var bottom = i == items.Count - 1 ? Math.Max(0, border + pad - menu.Padding.Bottom) : 0;
            items[i].Margin = new Padding(0, top, 0, bottom);
            items[i].Padding = Padding.Empty;
            items[i].AutoSize = false;
            items[i].Size = new Size(width - border, Scale(menu, items[i] is ToolStripSeparator ? MenuSeparatorHeight : MenuItemHeight));
        }
    }

    static void OnMenuItemsChanged(object? sender, ToolStripItemEventArgs e)
    {
        if (sender is ToolStripDropDownMenu menu) Restyle(menu);
    }

    static void OnMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is ToolStripDropDownMenu menu) Restyle(menu);
    }

    static void OnMenuHandleCreated(object? sender, EventArgs e)
    {
        if (sender is Control menu) RoundCorners(menu);
    }

    // Windows 11: 8 px rounded corners and the border colour drawn by DWM. Refused on Windows 10: square corners, logged.
    static void RoundCorners(Control menu)
    {
        var failed = NativeWindows.UseRoundedPopup(menu.Handle, Graphite.ToColorRef(Graphite.MenuBorder));
        if (failed.Count > 0) Log.Write("menu corners not set: " + string.Join(", ", failed));
    }

    // ---- Backgrounds ----

    // Only menus are drawn here (F29).
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        using var brush = new SolidBrush(Graphite.MenuSurface);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    // Drop-downs get a 1 px MenuBorder (the colour DWM draws on Windows 11).
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.ToolStrip is not ToolStripDropDown) return;
        using var pen = new Pen(Graphite.MenuBorder);
        var r = new Rectangle(Point.Empty, e.ToolStrip.Size);
        e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    // The image and check columns, when shown (menus not styled by StyleDropDown), have the menu's own colour.
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        using var brush = new SolidBrush(Graphite.MenuSurface);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    // Menu entries: a rounded Hover rectangle 4 px from the menu's left and right edges, then the check mark of a checked entry.
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var item = e.Item;
        if (IsHot(item))
        {
            var (left, right) = InsideMenu(item, MenuPadding);
            FillRounded(e.Graphics, new Rectangle(left, 0, right - left, item.Height), Graphite.Hover, Scale(item, Graphite.Radius));
        }
        if (item is ToolStripMenuItem { Checked: true } && IsStyledMenu(item.Owner))
        {
            var x = Scale(item, MenuPadding + TextInset) - item.Bounds.X;
            var size = Scale(item, CheckColumn);
            DrawCheck(e.Graphics, new Rectangle(x, (item.Height - size) / 2, size, size));
        }
    }

    // A menu laid out by StyleDropDown (its own columns), as opposed to a plain ToolStripDropDownMenu.
    static bool IsStyledMenu(ToolStrip? owner) => owner is ToolStripDropDownMenu menu && s_styled.TryGetValue(menu, out _);

    // In item coordinates: from `logical` px after the menu's left edge to `logical` px before its right edge.
    static (int Left, int Right) InsideMenu(ToolStripItem item, int logical)
    {
        var inset = Scale(item, logical);
        var width = item.Owner?.Width ?? item.Width;
        return (inset - item.Bounds.X, width - inset - item.Bounds.X);
    }

    // ---- Text, separators, checks ----

    // Menu entries: the label in its column, the shortcut (second text of the item) right-aligned in Muted, both where
    // StyleDropDown sized the menu for them (not where the base layout puts them). Disabled text in Muted: the base class
    // would use a system grey.
    // The Tag of a menu entry refused now, whose click says why (a page command of F21): drawn as disabled, still clickable.
    public static readonly object DimmedItem = new();

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var item = e.Item;
        var shortcut = item is ToolStripMenuItem menuItem && !string.IsNullOrEmpty(menuItem.ShortcutKeyDisplayString) && e.Text == menuItem.ShortcutKeyDisplayString;
        var color = shortcut || !item.Enabled || item.Tag == DimmedItem ? Graphite.Muted : Graphite.BarText;
        if (!IsStyledMenu(item.Owner))
        {
            var plain = e.TextFormat;
            if (shortcut) plain = (plain & ~TextFormatFlags.Left) | TextFormatFlags.Right;
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, plain);
            return;
        }
        var menu = item.Owner!;
        var columns = ColumnsOf(menu);
        var format = (e.TextFormat & (TextFormatFlags.HidePrefix | TextFormatFlags.NoPrefix)) | MeasureFlags | TextFormatFlags.VerticalCenter;
        Rectangle area;
        if (shortcut)
        {
            area = new Rectangle(0, 0, ContentRight(menu) - item.Bounds.X, item.Height);
            format |= TextFormatFlags.Right;
        }
        else
        {
            var left = LabelLeft(menu, columns) - item.Bounds.X;
            var right = ContentRight(menu) - item.Bounds.X;
            area = new Rectangle(left, 0, Math.Max(0, right - left), item.Height);
            format |= TextFormatFlags.Left | TextFormatFlags.EndEllipsis;
        }
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, area, color, format);
    }

    // Hover colour, 8 px from the menu edges.
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        using var pen = new Pen(Graphite.Hover);
        var (left, right) = InsideMenu(e.Item, SeparatorInset);
        var y = e.Item.Height / 2;
        e.Graphics.DrawLine(pen, left, y, right - 1, y);
    }

    // A ticked entry (the tab list): an accent check mark, no box. In styled menus it is drawn with the item background, in the
    // menu's own check column.
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (IsStyledMenu(e.Item?.Owner)) return;
        DrawCheck(e.Graphics, e.ImageRectangle);
    }

    static void DrawCheck(Graphics g, Rectangle r)
    {
        var s = Math.Min(r.Width, r.Height) / 2f;
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Graphite.Accent, Math.Max(1.5f, s / 4f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new PointF(cx - s * 0.7f, cy), new PointF(cx - s * 0.2f, cy + s * 0.5f), new PointF(cx + s * 0.7f, cy - s * 0.5f)]);
        g.SmoothingMode = smoothing;
    }

    static int Scale(ToolStripItem item, int logical) => (int)Math.Round(logical * (item.Owner?.DeviceDpi ?? 96) / 96.0);

    static int Scale(Control control, int logical) => (int)Math.Round(logical * control.DeviceDpi / 96.0);

    static void FillRounded(Graphics g, Rectangle r, Color color, int radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var brush = new SolidBrush(color);
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            using var path = Rounded(r, Math.Min(radius, Math.Min(r.Width, r.Height) / 2));
            g.FillPath(brush, path);
        }
        finally
        {
            g.SmoothingMode = smoothing;
        }
    }

    internal static GraphicsPath Rounded(Rectangle r, int radius, bool bottom = true)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        if (bottom)
        {
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        }
        else
        {
            path.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        }
        path.CloseFigure();
        return path;
    }
}

// What the professional renderer still reads for the parts drawn by the base class (gradients, borders).
sealed class GraphiteColorTable : ProfessionalColorTable
{
    public GraphiteColorTable()
    {
        UseSystemColors = false;
    }

    public override Color ToolStripGradientBegin => Graphite.Bar;
    public override Color ToolStripGradientMiddle => Graphite.Bar;
    public override Color ToolStripGradientEnd => Graphite.Bar;
    public override Color ToolStripDropDownBackground => Graphite.MenuSurface;
    public override Color ToolStripBorder => Graphite.Bar;
    public override Color MenuBorder => Graphite.MenuBorder;
    public override Color MenuItemBorder => Graphite.Hover;
    public override Color MenuItemSelected => Graphite.Hover;
    public override Color MenuItemSelectedGradientBegin => Graphite.Hover;
    public override Color MenuItemSelectedGradientEnd => Graphite.Hover;
    public override Color MenuItemPressedGradientBegin => Graphite.Hover;
    public override Color MenuItemPressedGradientMiddle => Graphite.Hover;
    public override Color MenuItemPressedGradientEnd => Graphite.Hover;
    public override Color ImageMarginGradientBegin => Graphite.MenuSurface;
    public override Color ImageMarginGradientMiddle => Graphite.MenuSurface;
    public override Color ImageMarginGradientEnd => Graphite.MenuSurface;
    public override Color SeparatorDark => Graphite.Separator;
    public override Color SeparatorLight => Graphite.Separator;
    public override Color CheckBackground => Graphite.MenuSurface;
    public override Color CheckSelectedBackground => Graphite.Hover;
    public override Color CheckPressedBackground => Graphite.Hover;
    public override Color ButtonSelectedHighlight => Graphite.Hover;
    public override Color ButtonSelectedBorder => Graphite.Hover;
    public override Color ButtonPressedBorder => Graphite.Hover;
    public override Color ButtonCheckedHighlight => Graphite.Hover;
}
