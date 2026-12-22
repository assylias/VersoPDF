using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace VersoPdf.Tests;

// update.ps1, run with Windows PowerShell 5.1 against folders under the test's own temporary root. The rules come from the
// script's own contract: it replaces a folder only if it holds an installation of the app, refuses personal and system
// folders, deletes the old version once the new one is in place, and creates a per-user Start-menu shortcut.
// The Start-menu shortcut is never written: every run defines a New-Object function that stands in for the WScript.Shell
// COM object (it records the shortcut, or fails as a blocked COM server would). A run that installs and records nothing
// means the script created the shortcut some other way: the test fails.
public sealed class UpdateScriptTests : IDisposable
{
    static readonly string Script = RepoPaths.Combine("update.ps1");
    static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    readonly TempDir _dir = new();
    readonly List<Process> _processes = [];

    public void Dispose()
    {
        foreach (var p in _processes)
        {
            try
            {
                if (!p.HasExited) p.Kill();
                p.WaitForExit(10_000);
            }
            catch (InvalidOperationException) { }
            p.Dispose();
        }
        _dir.Dispose();
    }

    string Install => Path.Combine(_dir.Path, "inst");
    string Previous => Install + ".previous";
    string ShortcutRecord => Path.Combine(_dir.Path, "shortcut.txt");

    sealed record Run(int ExitCode, string Output);

    // An installation as the package lays it out: the exe, DLLs, a package folder; marker = the content of every file.
    static void MakeInstall(string dir, string marker, params string[] extra)
    {
        Directory.CreateDirectory(Path.Combine(dir, "web"));
        foreach (var f in new[] { Product.ExeName, "a.dll", "z.dll", Path.Combine("web", "viewer.html") }.Concat(extra))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, f))!);
            File.WriteAllText(Path.Combine(dir, f), marker);
        }
    }

    // A release zip with the given marker in every file; withExe false gives a zip the script must reject before any change.
    string MakeZip(string marker, bool withExe = true, params string[] extra)
    {
        var content = Path.Combine(_dir.Path, "zip-content-" + marker);
        MakeInstall(content, marker, extra);
        if (!withExe) File.Delete(Path.Combine(content, Product.ExeName));
        var zip = Path.Combine(_dir.Path, $"{Product.Name}-{marker}.zip");
        ZipFile.CreateFromDirectory(content, zip);
        return zip;
    }

    static string Sha256(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    // blockCom: New-Object -ComObject fails as it does when the COM server is blocked by policy.
    // prelude: PowerShell run before the script, to stand in for one of the commands it calls.
    Run RunScript(string zip, string target, bool blockCom = false, string prelude = "")
    {
        var record = Quote(ShortcutRecord);
        var shortcut = blockCom
            ? "throw 'Retrieving the COM class factory failed (test: WScript.Shell blocked)'"
            : "$shell = [pscustomobject]@{}\n"
              + "$shell | Add-Member -MemberType ScriptMethod -Name CreateShortcut -Value {\n"
              + "  param($path)\n"
              + "  $link = [pscustomobject]@{ FullName = $path; TargetPath = ''; WorkingDirectory = '' }\n"
              + "  $link | Add-Member -MemberType ScriptMethod -Name Save -Value { Set-Content -LiteralPath " + record + " -Value $this.TargetPath, $this.WorkingDirectory }\n"
              + "  $link\n"
              + "}\n"
              + "return $shell";
        var command = new StringBuilder()
            .AppendLine(prelude)
            .AppendLine("function New-Object {")
            .AppendLine("  [CmdletBinding()]")
            .AppendLine("  param([Parameter(Position = 0)][string]$TypeName, [Parameter(Position = 1)][object[]]$ArgumentList, [string]$ComObject, [hashtable]$Property, [switch]$Strict)")
            .AppendLine("  if ($ComObject) {")
            .AppendLine(shortcut)
            .AppendLine("  }")
            .AppendLine("  Microsoft.PowerShell.Utility\\New-Object @PSBoundParameters")
            .AppendLine("}")
            // Every stream as plain text lines (warnings and errors marked), the script's exit code kept.
            .AppendLine("$ProgressPreference = 'SilentlyContinue'")
            .AppendLine("$global:LASTEXITCODE = 0")
            .AppendLine("try {")
            .AppendLine($"  & {Quote(Script)} {Quote(zip)} -Sha256 {Sha256(zip)} -Target {Quote(target)} *>&1 | ForEach-Object {{")
            .AppendLine("    if ($_ -is [System.Management.Automation.WarningRecord]) { 'WARNING: ' + $_.Message }")
            .AppendLine("    elseif ($_ -is [System.Management.Automation.ErrorRecord]) { 'ERROR: ' + $_.Exception.Message }")
            .AppendLine("    else { \"$_\" }")
            .AppendLine("  }")
            .AppendLine("  exit $LASTEXITCODE")
            .AppendLine("} catch {")
            .AppendLine("  'ERROR: ' + $_.Exception.Message")
            .AppendLine("  exit 1")
            .AppendLine("}")
            .ToString();
        var psi = new ProcessStartInfo(PowerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir.Path,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        if (!p.WaitForExit(120_000))
        {
            p.Kill();
            Assert.Fail("update.ps1 did not finish in 120 s");
        }
        var run = new Run(p.ExitCode, stdout.Result + stderr.Result);
        if (run.ExitCode == 0 && !blockCom)
            Assert.True(File.Exists(ShortcutRecord), "installed without going through New-Object -ComObject WScript.Shell: " + run.Output);
        return run;
    }

    static string Read(string dir, string file) => File.ReadAllText(Path.Combine(dir, file));

    [Trait("Req", "D1")]
    [Theory] // U-UPD-01: a personal folder written with a trailing separator is refused as a protected folder, like without it
    [InlineData("Desktop", false)]
    [InlineData("Desktop", true)]
    [InlineData("UserProfile", true)]
    [InlineData("MyDocuments", true)]
    public void U_UPD_01_a_protected_folder_with_a_trailing_separator_is_refused_as_protected(string folder, bool trailing)
    {
        var path = Environment.GetFolderPath(Enum.Parse<Environment.SpecialFolder>(folder)).TrimEnd('\\');
        // The zip has no exe: even if the target were not refused, the script stops before changing anything.
        var r = RunScript(MakeZip("new", withExe: false), trailing ? path + "\\" : path);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("(or contains) the folder", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D1")]
    [Theory] // U-UPD-02: the app running from the target is detected whatever the spelling of -Target
    [InlineData(false)]
    [InlineData(true)]
    public void U_UPD_02_the_app_running_from_the_target_stops_the_update_with_a_trailing_separator_too(bool trailing)
    {
        MakeInstall(Install, "old");
        // A stand-in for the running app: a system exe copied under the product's exe name, inside the installation.
        var exe = Path.Combine(Install, Product.ExeName);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe, overwrite: true);
        var running = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            ArgumentList = { "-n", "120", "127.0.0.1" },
        })!;
        _processes.Add(running);
        var r = RunScript(MakeZip("new", withExe: false), trailing ? Install + "\\" : Install);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("is running from", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-03: -Target with a trailing separator updates the installation; no old version is left, next to it or inside
    public void U_UPD_03_an_update_with_a_trailing_separator_installs_and_leaves_no_old_version()
    {
        MakeInstall(Install, "old");
        var r = RunScript(MakeZip("new"), Install + "\\");
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Equal("new", Read(Install, Product.ExeName));
        Assert.False(Directory.Exists(Previous), "the old version was kept in .previous");
        Assert.False(Directory.Exists(Path.Combine(Install, ".previous")), "the old version was put inside the target");
        Assert.Empty(Directory.GetDirectories(_dir.Path, "inst.new-*"));
        Assert.Empty(Directory.GetDirectories(Install, ".new-*"));
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-04: the rollback copy is never lost: when the swap fails, the existing .previous is still there, unchanged
    public void U_UPD_04_a_failed_swap_keeps_the_existing_previous_version()
    {
        MakeInstall(Install, "current");
        MakeInstall(Previous, "previous", "only-in-previous.dll");
        using var locked = new FileStream(Path.Combine(Install, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read); // a file in use
        var r = RunScript(MakeZip("new"), Install);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Equal("previous", Read(Previous, Product.ExeName));
        Assert.True(File.Exists(Path.Combine(Previous, "only-in-previous.dll")), "the previous version was deleted before the swap");
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-05: a failed swap leaves the installed version whole in the target (nothing moved out of it)
    public void U_UPD_05_a_failed_swap_leaves_the_installed_version_complete()
    {
        MakeInstall(Install, "current");
        using var locked = new FileStream(Path.Combine(Install, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read); // a file in use
        var r = RunScript(MakeZip("new"), Install);
        Assert.NotEqual(0, r.ExitCode);
        foreach (var f in new[] { Product.ExeName, "a.dll", "z.dll", Path.Combine("web", "viewer.html") })
        {
            Assert.True(File.Exists(Path.Combine(Install, f)), f + " is no longer in the installation after a failed update");
            Assert.Equal("current", Read(Install, f));
        }
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-06: the licence files the package ships (LICENSE, NOTICE, licenses/) are part of an installation
    public void U_UPD_06_an_installation_with_the_licence_files_is_updated()
    {
        string[] licences = ["LICENSE", "NOTICE", Path.Combine("licenses", "qpdf.txt")];
        MakeInstall(Install, "old", licences);
        MakeInstall(Previous, "older", licences);
        var r = RunScript(MakeZip("new", withExe: true, licences), Install);
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Equal("new", Read(Install, Product.ExeName));
        Assert.Equal("new", Read(Install, "LICENSE"));
        Assert.False(Directory.Exists(Previous), "a .previous is left after the update");
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-08: the plain case (and a check of this harness): update, no .previous left, shortcut on the new exe
    public void U_UPD_08_an_update_installs_leaves_no_previous_version_and_points_the_shortcut_at_the_exe()
    {
        MakeInstall(Install, "old");
        var r = RunScript(MakeZip("new"), Install);
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Equal("new", Read(Install, Product.ExeName));
        Assert.False(Directory.Exists(Previous), "the old version was kept in .previous");
        Assert.Equal(Path.Combine(Install, Product.ExeName), File.ReadAllLines(ShortcutRecord)[0]);
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-07: the shortcut is a convenience: when it cannot be created, the installation still succeeds, with a warning
    public void U_UPD_07_a_shortcut_that_cannot_be_created_is_a_warning_and_the_update_succeeds()
    {
        MakeInstall(Install, "old");
        var r = RunScript(MakeZip("new"), Install, blockCom: true);
        Assert.Equal("new", Read(Install, Product.ExeName));
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Contains("WARNING", r.Output, StringComparison.Ordinal);
    }

    // The user's real Start-menu shortcut: its last write time (null when absent), to show that a run did not touch it.
    static DateTime? RealShortcutStamp()
    {
        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Product.Name + ".lnk");
        return File.Exists(shortcut) ? File.GetLastWriteTimeUtc(shortcut) : null;
    }

    void AssertNothingChanged(string currentMarker, string previousMarker)
    {
        foreach (var f in new[] { "a.dll", "z.dll", Path.Combine("web", "viewer.html") })
        {
            Assert.Equal(currentMarker, Read(Install, f));
            Assert.Equal(previousMarker, Read(Previous, f));
        }
        Assert.True(File.Exists(Path.Combine(Previous, "only-in-previous.dll")), "the previous version lost a file");
        Assert.Empty(Directory.GetDirectories(_dir.Path, "inst.previous-old-*"));
        Assert.Empty(Directory.GetDirectories(_dir.Path, "inst.new-*"));
        Assert.False(File.Exists(ShortcutRecord), "a shortcut was written by a failed update");
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-09: a file in use in .previous stops the update before any change, and the message says nothing was changed
    public void U_UPD_09_a_locked_file_in_the_previous_version_stops_the_update_with_a_truthful_message()
    {
        var shortcutBefore = RealShortcutStamp();
        MakeInstall(Install, "current");
        MakeInstall(Previous, "previous", "only-in-previous.dll");
        Run r;
        using (new FileStream(Path.Combine(Previous, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read)) // a file in use
            r = RunScript(MakeZip("new"), Install);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("nothing was changed", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be undone", r.Output, StringComparison.Ordinal);
        Assert.Equal("current", Read(Install, Product.ExeName));
        Assert.Equal("previous", Read(Previous, Product.ExeName));
        AssertNothingChanged("current", "previous");
        Assert.Equal(shortcutBefore, RealShortcutStamp());
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-10: the app running from .previous stops the update before any change, like the app running from the target
    public void U_UPD_10_the_app_running_from_the_previous_version_stops_the_update()
    {
        var shortcutBefore = RealShortcutStamp();
        MakeInstall(Install, "current");
        MakeInstall(Previous, "previous", "only-in-previous.dll");
        // A stand-in for the running app: a system exe copied under the product's exe name, inside .previous.
        var exe = Path.Combine(Previous, Product.ExeName);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe, overwrite: true);
        var running = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            ArgumentList = { "-n", "120", "127.0.0.1" },
        })!;
        _processes.Add(running);
        var r = RunScript(MakeZip("new"), Install);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("is running from " + Previous, r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be undone", r.Output, StringComparison.Ordinal);
        Assert.Equal("current", Read(Install, Product.ExeName));
        AssertNothingChanged("current", "previous");
        Assert.Equal(shortcutBefore, RealShortcutStamp());
    }

    // Every folder of the installation, under any name: the target, .previous, a staging folder, an old version set aside.
    string[] InstallFolders() => Directory.GetDirectories(_dir.Path, "inst*");

    [Trait("Req", "D1")]
    [Fact] // U-UPD-11: after a successful update, the target holds only the new version and the old one is gone, under any name
    public void U_UPD_11_a_successful_update_deletes_the_old_version()
    {
        MakeInstall(Install, "old", "only-in-old.dll");
        var r = RunScript(MakeZip("new"), Install);
        Assert.True(r.ExitCode == 0, r.Output);
        foreach (var f in new[] { Product.ExeName, "a.dll", "z.dll", Path.Combine("web", "viewer.html") })
            Assert.Equal("new", Read(Install, f));
        Assert.False(File.Exists(Path.Combine(Install, "only-in-old.dll")), "a file of the old version is left in the target");
        Assert.Equal([Install], InstallFolders());
        Assert.DoesNotContain("WARNING", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D1")]
    [Theory] // U-UPD-12: when the new version cannot take the target's place, every folder already moved is put back
    [InlineData(false)]
    [InlineData(true)] // with the .previous of an earlier release
    public void U_UPD_12_a_swap_that_fails_after_the_old_version_was_moved_puts_it_back(bool withPrevious)
    {
        string[] files = [Product.ExeName, "a.dll", "z.dll", "only-in-current.dll", Path.Combine("web", "viewer.html")];
        MakeInstall(Install, "current", "only-in-current.dll");
        if (withPrevious) MakeInstall(Previous, "previous", "only-in-previous.dll");
        // A file of the extracted version is opened once the script has unblocked it: that folder can no longer be renamed,
        // so the last rename fails. Delete sharing lets the script remove the extracted folder afterwards.
        const string HoldStagedFile = """
            function Unblock-File {
              process { $_ | Microsoft.PowerShell.Utility\Unblock-File; if ($_.Name -eq 'z.dll') { $file = $_.FullName } }
              end { $global:held = [IO.File]::Open($file, 'Open', 'Read', 'ReadWrite, Delete'); Write-Host 'TEST: staged file held' }
            }
            """;
        var r = RunScript(MakeZip("new"), Install, prelude: HoldStagedFile);
        Assert.Contains("TEST: staged file held", r.Output, StringComparison.Ordinal);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("nothing was changed", r.Output, StringComparison.Ordinal);
        foreach (var f in files)
            Assert.Equal("current", Read(Install, f));
        if (withPrevious) AssertNothingChanged("current", "previous");
        Assert.Equal(withPrevious ? [Install, Previous] : [Install], InstallFolders().Order(StringComparer.Ordinal));
        Assert.False(File.Exists(ShortcutRecord), "a shortcut was written by a failed update");
    }

    [Trait("Req", "D1")]
    [Fact] // U-UPD-13: an old version that cannot be deleted does not fail the update: a warning names the leftover folder
    public void U_UPD_13_an_old_version_that_cannot_be_deleted_is_a_warning_that_names_the_folder()
    {
        MakeInstall(Install, "old");
        // The folder can be renamed but one of its files cannot be deleted, as with a file taken into use after the swap.
        var user = WindowsIdentity.GetCurrent().User!;
        var web = new DirectoryInfo(Path.Combine(Install, "web"));
        var keepChildren = new FileSystemAccessRule(user, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var keepFile = new FileSystemAccessRule(user, FileSystemRights.Delete, AccessControlType.Deny);
        var webRules = web.GetAccessControl();
        webRules.AddAccessRule(keepChildren);
        web.SetAccessControl(webRules);
        var viewer = new FileInfo(Path.Combine(web.FullName, "viewer.html"));
        var viewerRules = viewer.GetAccessControl();
        viewerRules.AddAccessRule(keepFile);
        viewer.SetAccessControl(viewerRules);
        try
        {
            var r = RunScript(MakeZip("new"), Install);
            Assert.True(r.ExitCode == 0, r.Output);
            foreach (var f in new[] { Product.ExeName, "a.dll", "z.dll", Path.Combine("web", "viewer.html") })
                Assert.Equal("new", Read(Install, f));
            var leftover = Assert.Single(InstallFolders(), d => d != Install);
            Assert.NotEqual(Previous, leftover);
            var warning = Assert.Single(r.Output.Split('\n'), l => l.StartsWith("WARNING", StringComparison.Ordinal));
            Assert.Contains(leftover, warning, StringComparison.Ordinal);
            // The leftover does not stop the next update.
            r = RunScript(MakeZip("newer"), Install);
            Assert.True(r.ExitCode == 0, r.Output);
            Assert.Equal("newer", Read(Install, Product.ExeName));
        }
        finally
        {
            foreach (var file in Directory.GetFiles(_dir.Path, "viewer.html", SearchOption.AllDirectories).Select(f => new FileInfo(f)))
            {
                var fileRules = file.GetAccessControl();
                fileRules.RemoveAccessRuleSpecific(keepFile);
                file.SetAccessControl(fileRules);
                var parent = file.Directory!;
                var parentRules = parent.GetAccessControl();
                parentRules.RemoveAccessRuleSpecific(keepChildren);
                parent.SetAccessControl(parentRules);
            }
        }
    }

    [Trait("Req", "D1")]
    [Theory] // U-UPD-14: the .previous an earlier release left is deleted after a successful update, also when only it is there
    [InlineData(true)]
    [InlineData(false)]
    public void U_UPD_14_the_previous_version_left_by_an_earlier_release_is_deleted_after_success(bool installed)
    {
        if (installed) MakeInstall(Install, "old");
        MakeInstall(Previous, "older", "only-in-previous.dll");
        var r = RunScript(MakeZip("new"), Install);
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Equal("new", Read(Install, Product.ExeName));
        Assert.Equal([Install], InstallFolders());
    }
}
