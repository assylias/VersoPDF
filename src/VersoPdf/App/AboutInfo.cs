using System.Reflection;
using System.Runtime.InteropServices;
using VersoPdf.Bridge;
using VersoPdf.Localization;
using VersoPdf.Web;

namespace VersoPdf.App;

// F22: what the About dialog shows and what Copy puts on the clipboard. Built on click only (nothing at startup).
public sealed record AboutInfo(string Version, string? Commit, bool Dirty, string Folder, string Pdfjs, string Runtime, string? WebView2)
{
    // InformationalVersion is "<version>[+<hash>[.dirty]]" (Directory.Build.targets). Commit: the first 7 characters of a hex hash, else null.
    public static (string Version, string? Commit, bool Dirty) ParseVersion(string? informational)
    {
        var text = informational ?? "";
        var plus = text.IndexOf('+', StringComparison.Ordinal);
        var version = (plus < 0 ? text : text[..plus]).Trim();
        if (version.Length == 0) version = "?";
        if (plus < 0) return (version, null, false);
        var parts = text[(plus + 1)..].Split('.');
        var hash = parts[0];
        var isHash = hash.Length >= 7 && hash.All(Uri.IsHexDigit);
        return (version, isHash ? hash[..7].ToLowerInvariant() : null, isHash && parts.Skip(1).Contains("dirty", StringComparer.Ordinal));
    }

    public static AboutInfo Current()
    {
        var informational = typeof(AboutInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var (version, commit, dirty) = ParseVersion(informational);
        var folder = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        return new AboutInfo(version, commit, dirty, folder, BridgeValidator.PdfjsVersion, RuntimeInformation.FrameworkDescription, WebViewFactory.RuntimeVersion);
    }

    public string Title => Strings.Format(Strings.AboutTitle, Product.Name);

    public string Heading => $"{Product.Name} {Version}";

    // The lines below the heading, in the order shown.
    public IReadOnlyList<string> Details =>
    [
        Commit is null ? Strings.AboutBuildUnknown : Strings.Format(Dirty ? Strings.AboutBuildDirty : Strings.AboutBuild, Commit),
        Strings.Format(Strings.AboutFolder, Folder),
        Strings.Format(Strings.AboutPdfjs, Pdfjs),
        Strings.Format(Strings.AboutRuntime, Runtime),
        Strings.Format(Strings.AboutWebView2, WebView2 ?? Strings.AboutUnavailable),
    ];

    // The copyright holders (NOTICE) and the license. Not in Text: a bug report has no use for them.
    public static string Legal => string.Join(Environment.NewLine,
        [typeof(AboutInfo).Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "", Strings.AboutLicense]);

    // Plain text for the clipboard and bug reports.
    public string Text => string.Join(Environment.NewLine, [Heading, .. Details]);
}
