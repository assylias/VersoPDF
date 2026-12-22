using System.Diagnostics;
using System.Reflection;
using VersoPdf.App;
using VersoPdf.Localization;
using VersoPdf.Web;
using VersoPdf.Theme;
using Xunit;

namespace VersoPdf.Tests;

// F22: the About text and the honest commit stamp.
public class AboutInfoTests
{
    const string Hash = "c23f017d53c2dbbf9f7780493ddb5d629b010dea";

    [Trait("Req", "F22")]
    [Theory] // U-F22-01
    [InlineData("0.7.1", "0.7.1", null, false)]
    [InlineData("0.7.1+" + Hash, "0.7.1", "c23f017", false)]
    [InlineData("0.7.1+" + Hash + ".dirty", "0.7.1", "c23f017", true)]
    [InlineData("0.7.1+C23F017D53C2", "0.7.1", "c23f017", false)]
    [InlineData("0.7.1+", "0.7.1", null, false)]
    [InlineData("0.7.1+not-a-hash", "0.7.1", null, false)]
    [InlineData("0.7.1+abc", "0.7.1", null, false)]
    [InlineData("0.7.1-beta.2+" + Hash + ".dirty", "0.7.1-beta.2", "c23f017", true)]
    [InlineData("", "?", null, false)]
    [InlineData(null, "?", null, false)]
    public void U_F22_01_the_informational_version_is_split_into_version_commit_and_dirty(string? input, string version, string? commit, bool dirty) =>
        Assert.Equal((version, commit, dirty), AboutInfo.ParseVersion(input));

    static AboutInfo Sample(string? commit = "c23f017", bool dirty = false, string? webView2 = "157.0.1.2") =>
        new("0.7.1", commit, dirty, @"C:\Apps\VersoPDF", "6.5.438", ".NET 11.0.0", webView2);

    [Trait("Req", "F22")]
    [Fact] // U-F22-02
    public void U_F22_02_the_text_has_the_product_the_version_the_commit_the_folder_and_the_components_one_per_line()
    {
        var lines = Sample().Text.Split(Environment.NewLine);
        Assert.Equal(6, lines.Length);
        Assert.Equal(Product.Name + " 0.7.1", lines[0]);
        Assert.Contains("c23f017", lines[1]);
        Assert.Contains(@"C:\Apps\VersoPDF", lines[2]);
        Assert.Contains("6.5.438", lines[3]);
        Assert.Contains(".NET 11.0.0", lines[4]);
        Assert.Contains("157.0.1.2", lines[5]);
        Assert.DoesNotContain(".dirty", Sample().Text);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-03
    public void U_F22_03_a_dirty_build_says_so_and_an_unknown_commit_claims_none()
    {
        Assert.Contains(Strings.Format(Strings.AboutBuildDirty, "c23f017"), Sample(dirty: true).Text);
        Assert.NotEqual(Strings.AboutBuild, Strings.AboutBuildDirty);
        var unknown = Sample(commit: null).Text;
        Assert.Contains(Strings.AboutBuildUnknown, unknown);
        Assert.DoesNotContain("c23f017", unknown);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-04
    public void U_F22_04_a_webview2_version_not_known_yet_is_shown_as_such()
    {
        var text = Sample(webView2: null).Text;
        Assert.Contains(Strings.AboutUnavailable, text);
        Assert.DoesNotContain("null", text, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-05
    public void U_F22_05_the_current_info_reads_this_assembly_and_the_pinned_pdfjs()
    {
        var info = AboutInfo.Current();
        var informational = typeof(AboutInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(AboutInfo.ParseVersion(informational).Version, info.Version);
        Assert.Equal(VersoPdf.Bridge.BridgeValidator.PdfjsVersion, info.Pdfjs);
        Assert.Equal(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, info.Runtime);
        Assert.Equal(WebViewFactory.RuntimeVersion, info.WebView2);
        Assert.Equal(Path.GetDirectoryName(Environment.ProcessPath), info.Folder);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-06
    public void U_F22_06_the_product_version_is_0_7_1_or_later_in_the_project_file()
    {
        var csproj = File.ReadAllText(RepoPaths.Combine("src", "VersoPdf", "VersoPdf.csproj"));
        var version = System.Text.RegularExpressions.Regex.Match(csproj, "<Version>([^<]+)</Version>").Groups[1].Value;
        Assert.True(Version.Parse(version) >= new Version(0, 7, 1), version);
    }
}

// F22: Directory.Build.targets stamps the commit honestly. Each case builds nothing: it evaluates the SDK target that
// appends "+<hash>" to InformationalVersion, in a throw-away git repository that has a copy of the real targets file.
public class CommitStampTests
{
    const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><Version>1.2.3</Version></PropertyGroup></Project>";

    static string Dotnet
    {
        get
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files", "dotnet", "dotnet.exe");
            return File.Exists(path) ? path : "dotnet";
        }
    }

    static (int Exit, string Out) Run(string exe, string dir, string[] args, string? path = null)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (path is not null) psi.Environment["PATH"] = path;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(120_000), exe + " " + string.Join(' ', args) + " timed out");
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    static void Git(string dir, params string[] args)
    {
        var (exit, output) = Run("git", dir, ["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        Assert.True(exit == 0, "git " + string.Join(' ', args) + ": " + output);
    }

    // A committed project in a fresh repository, with a copy of the real targets file.
    static TempDir NewRepo()
    {
        var dir = new TempDir();
        File.Copy(RepoPaths.Combine("Directory.Build.targets"), dir.File("Directory.Build.targets"));
        File.WriteAllText(dir.File("p.csproj"), Project);
        File.WriteAllText(dir.File("a.txt"), "a");
        Git(dir.Path, "init", "-q");
        Git(dir.Path, "add", ".");
        Git(dir.Path, "commit", "-q", "-m", "init");
        return dir;
    }

    static string Head(TempDir dir) => Run("git", dir.Path, ["rev-parse", "HEAD"]).Out.Trim();

    static string InformationalVersion(TempDir dir, string? path = null)
    {
        var (exit, output) = Run(Dotnet, dir.Path, ["msbuild", "p.csproj", "-t:AddSourceRevisionToInformationalVersion", "-getProperty:InformationalVersion", "-nologo"], path);
        Assert.True(exit == 0, output);
        return output.Trim();
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-07
    public void U_F22_07_a_clean_tree_carries_the_head_hash_alone()
    {
        using var dir = NewRepo();
        Assert.Equal("1.2.3+" + Head(dir), InformationalVersion(dir));
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-08
    public void U_F22_08_a_modified_tracked_file_or_a_new_file_marks_the_hash_dirty()
    {
        using var dir = NewRepo();
        File.WriteAllText(dir.File("a.txt"), "changed");
        Assert.Equal("1.2.3+" + Head(dir) + ".dirty", InformationalVersion(dir));
        Git(dir.Path, "checkout", "--", "a.txt");
        Assert.Equal("1.2.3+" + Head(dir), InformationalVersion(dir));
        File.WriteAllText(dir.File("new.txt"), "untracked");
        Assert.Equal("1.2.3+" + Head(dir) + ".dirty", InformationalVersion(dir));
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-09
    public void U_F22_09_without_git_no_hash_is_claimed_and_the_build_does_not_fail()
    {
        using var dir = NewRepo();
        File.WriteAllText(dir.File("a.txt"), "changed");
        // A PATH with the .NET SDK and Windows only: git is not found.
        var sdk = Path.GetDirectoryName(Dotnet);
        var path = string.IsNullOrEmpty(sdk) ? Environment.SystemDirectory : sdk + ";" + Environment.SystemDirectory;
        Assert.Equal("1.2.3", InformationalVersion(dir, path));
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-10
    public void U_F22_10_outside_a_repository_the_version_has_no_hash()
    {
        using var dir = new TempDir();
        File.Copy(RepoPaths.Combine("Directory.Build.targets"), dir.File("Directory.Build.targets"));
        File.WriteAllText(dir.File("p.csproj"), Project);
        Assert.Equal("1.2.3", InformationalVersion(dir));
    }
}

// F22: the real dialog, built but never shown.
public class AboutFormTests
{
    static AboutInfo Sample() => new("0.7.1", "c23f017", true, @"C:\Apps\VersoPDF", "6.5.438", ".NET 11.0.0", "157.0.1.2");

    static IEnumerable<Control> All(Control root) => root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(All(c)));

    [Trait("Req", "F22")]
    [Fact] // U-F22-11
    public void U_F22_11_the_dialog_shows_every_line_in_the_theme_and_closes_with_Esc_and_Enter()
    {
        var result = GraphiteRendererTests.Sta(() =>
        {
            var info = Sample();
            using var form = new AboutForm(info);
            _ = form.Handle;
            var labels = All(form).OfType<Label>().Select(l => l.Text).ToList();
            var buttons = All(form).OfType<Button>().ToList();
            return (form.Text, labels, Buttons: buttons.Select(b => b.Text).ToList(), Accept: (form.AcceptButton as Button)?.Text, Cancel: (form.CancelButton as Button)?.Text,
                Back: form.BackColor, Modal: !form.ShowInTaskbar);
        });
        var info = Sample();
        Assert.Equal(info.Title, result.Text);
        Assert.Contains(info.Heading, result.labels);
        Assert.Contains(string.Join(Environment.NewLine, info.Details), result.labels);
        Assert.Equal([Strings.ButtonOk, Strings.ButtonCopy], result.Buttons);
        Assert.Equal(Strings.ButtonOk, result.Accept);
        Assert.Equal(Strings.ButtonOk, result.Cancel);
        VersoPdf.Theme.Graphite.Applied = true;
        Assert.Equal(VersoPdf.Theme.Graphite.PdfBar, result.Back);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-12
    public void U_F22_12_Copy_sends_the_whole_text_to_the_copy_action()
    {
        var info = Sample();
        var received = GraphiteRendererTests.Sta(() =>
        {
            var texts = new List<string>();
            using var form = new AboutForm(info, texts.Add);
            _ = form.Handle;
            // PerformClick does nothing on a control that is not shown; raise the click itself.
            typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(All(form).OfType<Button>().Single(b => b.Text == Strings.ButtonCopy), [EventArgs.Empty]);
            return texts;
        });
        Assert.Equal([info.Text], received);
    }

    // The holders named in NOTICE, the text that every redistribution carries.
    static string NoticeHolders()
    {
        var line = Assert.Single(File.ReadAllLines(RepoPaths.Combine("NOTICE")), l => l.StartsWith("Copyright ", StringComparison.Ordinal));
        return line["Copyright ".Length..];
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-13: the dialog names the copyright holders and the license, apart from the lines that Copy puts in a bug report
    public void U_F22_13_the_dialog_shows_the_copyright_holders_and_the_license()
    {
        var labels = GraphiteRendererTests.Sta(() =>
        {
            using var form = new AboutForm(Sample());
            _ = form.Handle;
            return All(form).OfType<Label>().Select(l => l.Text).ToList();
        });
        var label = Assert.Single(labels, t => t.Contains('©', StringComparison.Ordinal));
        Assert.Contains("Assylias and RAM AI", label, StringComparison.Ordinal);
        Assert.Contains("Apache License 2.0", label, StringComparison.Ordinal);
        Assert.DoesNotContain("©", Sample().Text, StringComparison.Ordinal);
    }

    [Trait("Req", "F22")]
    [Fact] // U-F22-14: the copyright of the assembly (also the file properties of the exe) names the same holders and year as NOTICE
    public void U_F22_14_the_assembly_copyright_is_the_one_of_the_notice_file() =>
        Assert.Equal("© " + NoticeHolders(), typeof(AboutForm).Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright);
}
