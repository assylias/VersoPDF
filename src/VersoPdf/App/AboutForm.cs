using System.Runtime.InteropServices;
using VersoPdf.Localization;
using VersoPdf.Resilience;
using VersoPdf.Theme;

namespace VersoPdf.App;

// F22: product, version, build, folder and component versions, copyright and license; Copy and OK (Esc closes). Built on click only.
public sealed class AboutForm : GraphiteDialog
{
    public AboutForm(AboutInfo info, Action<string>? copyText = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        Text = info.Title;
        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Fill,
        };
        var maxWidth = LogicalToDeviceUnits(520);
        layout.Controls.Add(new Label
        {
            Text = info.Heading,
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.4f, FontStyle.Bold),
            Margin = new Padding(3, 3, 3, 8),
        });
        layout.Controls.Add(new Label
        {
            Text = string.Join(Environment.NewLine, info.Details),
            AutoSize = true,
            MaximumSize = new Size(maxWidth, 0),
            UseMnemonic = false,
            Margin = new Padding(3, 3, 3, 12),
        });
        layout.Controls.Add(new Label
        {
            Text = AboutInfo.Legal,
            AutoSize = true,
            MaximumSize = new Size(maxWidth, 0),
            UseMnemonic = false,
            Margin = new Padding(3, 3, 3, 12),
        });
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill,
            WrapContents = false,
        };
        var ok = ThemedButton(Strings.ButtonOk);
        ok.DialogResult = DialogResult.OK;
        var copy = ThemedButton(Strings.ButtonCopy);
        var onCopy = copyText ?? CopyToClipboard;
        copy.Click += (_, _) => onCopy(info.Text);
        buttons.Controls.Add(ok);
        buttons.Controls.Add(copy);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = ok;
    }

    // The clipboard may be held by another process for a moment: SetDataObject retries; a failure is logged, never thrown.
    public static void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true, retryTimes: 5, retryDelay: 100);
        }
        catch (ExternalException e)
        {
            Log.Error("about copy", e);
        }
    }
}
