using VersoPdf.Ribbon;
using VersoPdf.Theme;

namespace VersoPdf.App;

// F21: the menu of a right click on a thumbnail. Its items are the ribbon's page commands (F29) with their states, run as the ribbon runs
// them, on the page the click showed (ribbon.js). Not the browser's menu, which stays off (S4).
public sealed partial class MainForm
{
    static readonly string[][] s_pagesMenuGroups = [["turnLeft", "turnRight"], ["cut", "copy", "paste", "delete"], ["insert", "extract"]];
    readonly ToolStripDropDownMenu _pagesMenu = new();
    Point _pagesMenuAt;

    // Test mode: how many times a right click opened the menu.
    public int PagesMenuOpens { get; private set; }

    // The menu is open (in a hidden test window: as if shown) until an item is chosen, it closes, or the page closes it.
    public bool PagesMenuOpen { get; private set; }

    // at: where the click was, device pixels in the tab's view.
    void ShowPagesMenu(DocumentTab tab, Point at)
    {
        if (!IsOpen(tab) || Current != tab) return;
        FillPagesMenu();
        _pagesMenuAt = at;
        PagesMenuOpens++;
        PagesMenuOpen = true;
        if (!HiddenTestWindow) _pagesMenu.Show(tab.Control, at);
    }

    void FillPagesMenu()
    {
        if (_pagesMenu.Items.Count == 0)
        {
            if (Graphite.Applied) GraphiteRenderer.StyleDropDown(_pagesMenu);
            _pagesMenu.Closed += (_, _) => PagesMenuOpen = false;
            foreach (var group in s_pagesMenuGroups)
            {
                if (_pagesMenu.Items.Count > 0) _pagesMenu.Items.Add(new ToolStripSeparator());
                foreach (var id in group)
                {
                    var item = new ToolStripMenuItem(RibbonCommands.Get(id).Label().Replace("&", "&&", StringComparison.Ordinal)) { Name = id };
                    item.Click += (_, _) =>
                    {
                        PagesMenuOpen = false;
                        ((IRibbonHost)this).Run(id);
                    };
                    _pagesMenu.Items.Add(item);
                }
            }
        }
        foreach (var item in _pagesMenu.Items.OfType<ToolStripMenuItem>())
        {
            var state = ((IRibbonHost)this).StateOf(item.Name!);
            item.Enabled = state.Enabled;
            item.Tag = state.Dimmed ? GraphiteRenderer.DimmedItem : null; // refused now: its click says why, as in the ribbon
        }
    }

    // A click, the wheel or Esc in the page (ribbon.js): the page has the mouse and the keys, which the menu never sees.
    void ClosePagesMenu()
    {
        PagesMenuOpen = false;
        if (_pagesMenu.Visible) _pagesMenu.Close(ToolStripDropDownCloseReason.AppClicked);
    }

    // Test mode: a click on an item of the pages menu.
    public bool ClickPagesMenu(string id)
    {
        FillPagesMenu();
        if (_pagesMenu.Items[id] is not ToolStripMenuItem { Enabled: true } item) return false;
        item.PerformClick();
        return true;
    }
}
