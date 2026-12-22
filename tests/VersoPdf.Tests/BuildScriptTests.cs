using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace VersoPdf.Tests;

// build.ps1, dot-sourced in Windows PowerShell 5.1 (functions defined, no command run), with $Artifacts and $Deps pointed at
// the test's own folder and fake pins. Invoke-Native is replaced by a function that fails, so no dotnet command ever runs.
// Network requests go through a replaced Invoke-DependencyRequest that answers from files written by the test.
public sealed class BuildScriptTests : IDisposable
{
    static readonly string Script = RepoPaths.Combine("build.ps1");
    static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    string Artifacts => Path.Combine(_dir.Path, "artifacts");

    sealed record Run(int ExitCode, string Output);

    static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // Fake pins: qpdf = two files with the given contents; pdf.js = version 6.5.438 and a zip hash.
    static string DepsJson(string qpdfVersion, string exeContent, string dllContent) => $$"""
        {
          "pdfjs": {"version": "6.5.438", "url": "https://github.com/mozilla/pdf.js/releases/download/v6.5.438/pdfjs-6.5.438-dist.zip", "sha256": "{{new string('a', 64)}}", "languages": ["en-US"]},
          "qpdf": {"version": "{{qpdfVersion}}", "url": "https://github.com/qpdf/qpdf/releases/download/v{{qpdfVersion}}/qpdf-{{qpdfVersion}}-msvc64.zip", "sha256": "{{new string('b', 64)}}", "zipDir": "x/bin",
                   "files": {"qpdf.exe": "{{Sha256(Encoding.UTF8.GetBytes(exeContent))}}", "qpdf30.dll": "{{Sha256(Encoding.UTF8.GetBytes(dllContent))}}" }
                  }
        }
        """;

    // A restored artifacts folder: artifacts/qpdf with the given files and a pdf.js manifest.
    void MakeRestored(string folder, string exeContent, string dllContent)
    {
        Write(Path.Combine(folder, "qpdf", "qpdf.exe"), exeContent);
        Write(Path.Combine(folder, "qpdf", "qpdf30.dll"), dllContent);
        Write(Path.Combine(folder, "web", "manifest.json"), """{"version": "6.5.438", "files": []}""");
    }

    // A published pdf.js: files under app/web/pdfjs and a manifest listing them with their hashes.
    void MakePublishedPdfjs(Dictionary<string, string> listed, Dictionary<string, string> onDisk)
    {
        var web = Path.Combine(Artifacts, "app", "web");
        foreach (var (rel, content) in onDisk)
            Write(Path.Combine(web, rel.Replace('/', Path.DirectorySeparatorChar)), content);
        var files = string.Join(",", listed.Select(f => $$"""{"path": "{{f.Key}}", "sha256": "{{Sha256(Encoding.UTF8.GetBytes(f.Value))}}", "size": {{f.Value.Length}}}"""));
        Write(Path.Combine(web, "manifest.json"), $$"""{"version": "6.5.438", "zipSha256": "{{new string('a', 64)}}", "files": [{{files}}]}""");
    }

    Run RunBuild(string depsJson, string body, Dictionary<string, string>? responses = null)
    {
        var depsFile = _dir.File("deps.json");
        File.WriteAllText(depsFile, depsJson);
        var map = new StringBuilder().AppendLine("$responses = [ordered]@{}");
        var i = 0;
        foreach (var (pattern, content) in responses ?? [])
        {
            var file = _dir.File($"response-{i}.json");
            i++;
            File.WriteAllText(file, content);
            map.AppendLine($"$responses[{Quote(pattern)}] = {Quote(file)}");
        }
        var command = new StringBuilder()
            .AppendLine("$ErrorActionPreference = 'Stop'")
            .AppendLine("try {")
            .AppendLine("  & {")
            .AppendLine($"    . {Quote(Script)}")
            .AppendLine($"    $Artifacts = {Quote(Artifacts)}")
            .AppendLine($"    $Deps = Get-Content {Quote(depsFile)} -Raw | ConvertFrom-Json")
            .AppendLine("    function Invoke-Native([string]$Exe, [string[]]$Arguments) { throw \"UNEXPECTED native command: $Exe $($Arguments -join ' ')\" }")
            .Append(map)
            .AppendLine("    function Invoke-DependencyRequest([string]$Uri) {")
            .AppendLine("      foreach ($k in $responses.Keys) { if ($Uri -like $k) { return [pscustomobject]@{ Content = [IO.File]::ReadAllText($responses[$k]); Link = '' } } }")
            .AppendLine("      throw \"GET $Uri failed: unable to connect to the remote server\"")
            .AppendLine("    }")
            .AppendLine(body)
            .AppendLine("  } *>&1 | ForEach-Object {")
            .AppendLine("    if ($_ -is [System.Management.Automation.WarningRecord]) { 'WARNING: ' + $_.Message }")
            .AppendLine("    elseif ($_ -is [System.Management.Automation.ErrorRecord]) { 'ERROR: ' + $_.Exception.Message }")
            .AppendLine("    else { \"$_\" }")
            .AppendLine("  }")
            .AppendLine("  exit 0")
            .AppendLine("} catch {")
            .AppendLine("  'THROWN: ' + $_.Exception.Message")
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
            Assert.Fail("PowerShell did not finish in 120 s");
        }
        return new Run(p.ExitCode, stdout.Result + stderr.Result);
    }

    [Trait("Req", "D2")]
    [Theory] // U-D2-21: artifacts/qpdf that is not the qpdf pinned in deps.json stops test and publish before anything runs ("run restore")
    [InlineData("Assert-Restored")]
    [InlineData("Invoke-Publish")]
    [InlineData("Invoke-Tests")]
    public void U_D2_21_a_restored_qpdf_that_differs_from_deps_json_stops_test_and_publish(string step)
    {
        MakeRestored(Artifacts, "old qpdf exe", "old qpdf dll");
        var r = RunBuild(DepsJson("12.4.3", "new qpdf exe", "old qpdf dll"), step + "\n'STEP DONE'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("THROWN: ", r.Output, StringComparison.Ordinal);
        Assert.Contains("qpdf.exe", r.Output, StringComparison.Ordinal);
        Assert.Contains("run ./build.ps1 restore", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("UNEXPECTED native command", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("STEP DONE", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D2")]
    [Fact] // U-D2-22: a restored qpdf that matches deps.json passes the check
    public void U_D2_22_a_restored_qpdf_that_matches_deps_json_passes()
    {
        MakeRestored(Artifacts, "qpdf exe", "qpdf dll");
        var r = RunBuild(DepsJson("12.4.3", "qpdf exe", "qpdf dll"), "Assert-Restored\n'STEP DONE'");
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Contains("STEP DONE", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D2")]
    [Theory] // U-D2-23: the published pdf.js files are checked against the manifest: a changed, missing or unlisted file stops the package
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("unlisted")]
    public void U_D2_23_published_pdfjs_files_that_differ_from_the_manifest_stop_the_package(string defect)
    {
        MakeRestored(Path.Combine(Artifacts, "app"), "qpdf exe", "qpdf dll");
        var listed = new Dictionary<string, string> { ["pdfjs/build/pdf.mjs"] = "pdf", ["pdfjs/web/viewer.html"] = "viewer" };
        var onDisk = new Dictionary<string, string>(listed);
        if (defect == "changed") onDisk["pdfjs/build/pdf.mjs"] = "pdf, changed";
        if (defect == "missing") onDisk.Remove("pdfjs/web/viewer.html");
        if (defect == "unlisted") onDisk["pdfjs/web/extra.js"] = "extra";
        MakePublishedPdfjs(listed, onDisk);
        var r = RunBuild(DepsJson("12.4.3", "qpdf exe", "qpdf dll"), "$d = Get-ShippedDependencies\n'SHIPPED ' + (($d | ForEach-Object { $_.Name + ' ' + $_.Version }) -join ', ')");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("THROWN: ", r.Output, StringComparison.Ordinal);
        Assert.Contains("run ./build.ps1 restore", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("SHIPPED", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D2")]
    [Fact] // U-D2-24: published pdf.js and qpdf that match the manifest and deps.json are what the check examines
    public void U_D2_24_matching_published_files_give_the_pinned_versions()
    {
        MakeRestored(Path.Combine(Artifacts, "app"), "qpdf exe", "qpdf dll");
        var listed = new Dictionary<string, string> { ["pdfjs/build/pdf.mjs"] = "pdf", ["pdfjs/web/viewer.html"] = "viewer" };
        MakePublishedPdfjs(listed, listed);
        var r = RunBuild(DepsJson("12.4.3", "qpdf exe", "qpdf dll"), "$d = Get-ShippedDependencies\n'SHIPPED ' + (($d | ForEach-Object { $_.Name + ' ' + $_.Version }) -join ', ')");
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Contains("SHIPPED pdf.js 6.5.438, qpdf 12.4.3", r.Output, StringComparison.Ordinal);
    }

    // Invoke-Package with publish, the runtime probe and the published-files check replaced; the check runs on the fake network.
    Run RunPackage(string qpdfVersion, Dictionary<string, string> responses)
    {
        Write(Path.Combine(Artifacts, "app", "VersoPDF.exe"), "app");
        // A zip of the current version left by an earlier run: a refusal must not leave it behind.
        var version = System.Xml.Linq.XDocument.Load(RepoPaths.Combine("src", "VersoPdf", "VersoPdf.csproj")).Descendants("Version").First().Value;
        Write(Path.Combine(Artifacts, $"{Product.Name}-{version}.zip"), "stale zip");
        var body = "function Invoke-Publish { 'PUBLISH (replaced)' }\n"
                   + "function Write-BundledRuntimeInfo { '11.0.1' }\n"
                   + "function Get-ShippedDependencies { @([pscustomobject]@{ Name = 'pdf.js'; Version = '6.5.438'; Url = $Deps.pdfjs.url }, [pscustomobject]@{ Name = 'qpdf'; Version = $Deps.qpdf.version; Url = $Deps.qpdf.url }) }\n"
                   + "Invoke-Package\n"
                   + "'PACKAGE DONE'";
        return RunBuild(DepsJson(qpdfVersion, "exe", "dll"), body, responses);
    }

    static Dictionary<string, string> Network(bool qpdfAffected) => new()
    {
        ["https://api.github.com/repos/qpdf/qpdf/security-advisories*"] = qpdfAffected
            ? """[{"ghsa_id": "GHSA-fake-pack-0001", "html_url": "https://github.com/qpdf/qpdf/security/advisories/GHSA-fake-pack-0001", "summary": "fabricated", "severity": "high", "state": "published", "withdrawn_at": null, "vulnerabilities": [{"package": {"ecosystem": "other", "name": "qpdf"}, "vulnerable_version_range": "< 12.4.3", "patched_versions": "12.4.3"}]}]"""
            : "[]",
        ["https://api.github.com/repos/qpdf/qpdf/releases/latest"] = """{"tag_name": "v12.4.3"}""",
        ["https://api.github.com/repos/mozilla/pdf.js/security-advisories*"] = "[]",
        ["https://api.github.com/repos/mozilla/pdf.js/releases/latest"] = """{"tag_name": "v6.5.438"}""",
        ["https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json"] = """{"channel-version": "11.0", "latest-runtime": "11.0.1", "latest-sdk": "11.0.101", "support-phase": "active", "releases": [{"release-date": "2026-12-08", "security": true, "runtime": {"version": "11.0.1"}, "cve-list": []}]}""",
    };

    [Trait("Req", "D2")]
    [Fact] // U-D2-25: Invoke-Package runs the check before the zip: a known vulnerability leaves no zip, not even an earlier one
    public void U_D2_25_package_refused_for_a_known_vulnerability_leaves_no_zip()
    {
        var r = RunPackage("12.4.2", Network(qpdfAffected: true));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("PUBLISH (replaced)", r.Output, StringComparison.Ordinal);
        Assert.Contains("GHSA-fake-pack-0001 affects this version", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("PACKAGE DONE", r.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Artifacts, "*.zip"));
    }

    [Trait("Req", "D2")]
    [Fact] // U-D2-26: Invoke-Package without network (no switch) is refused and leaves no zip
    public void U_D2_26_package_refused_without_network_leaves_no_zip()
    {
        var r = RunPackage("12.4.3", []);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("Security check not done for:", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("PACKAGE DONE", r.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Artifacts, "*.zip"));
    }

    [Trait("Req", "D2")]
    [Fact] // U-D2-27: with nothing known against the shipped versions, Invoke-Package makes the zip
    public void U_D2_27_package_with_no_known_vulnerability_makes_the_zip()
    {
        var r = RunPackage("12.4.3", Network(qpdfAffected: false));
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Contains("PACKAGE DONE", r.Output, StringComparison.Ordinal);
        var zip = Assert.Single(Directory.GetFiles(Artifacts, "*.zip"));
        using var z = ZipFile.OpenRead(zip);
        Assert.Contains(z.Entries, e => e.FullName == "VersoPDF.exe");
    }

    static readonly string[] LicenseFiles =
    [
        "LICENSE",
        "NOTICE",
        "licenses/dotnet/LICENSE.TXT",
        "licenses/dotnet/THIRD-PARTY-NOTICES.TXT",
        "licenses/qpdf/LICENSE.txt",
        "licenses/qpdf/NOTICE.md",
        "licenses/qpdf/libjpeg-turbo-LICENSE.md",
        "licenses/qpdf/libjpeg-turbo-README.ijg",
        "licenses/qpdf/openssl-LICENSE.txt",
        "licenses/qpdf/zlib-LICENSE.txt",
        "licenses/webview2/LICENSE.txt",
        "licenses/webview2/NOTICE.txt",
        "licenses/windowsdesktop/LICENSE",
        "web/pdfjs/LICENSE",
    ];

    // The check of Invoke-Publish on a published folder without one of the files, or with that file empty.
    Run RunLicenseCheck(string? missing, string? empty = null)
    {
        foreach (var f in LicenseFiles.Where(f => f != missing))
            Write(Path.Combine(Artifacts, "app", f.Replace('/', Path.DirectorySeparatorChar)), f == empty ? "" : "text");
        return RunBuild(DepsJson("12.4.3", "exe", "dll"), "Assert-ShippedLicenses\n'CHECK DONE'");
    }

    [Trait("Req", "D3")]
    [Fact] // U-D3-01: a published folder with the license of VersoPDF and of every shipped component is accepted
    public void U_D3_01_a_published_folder_with_every_license_file_is_accepted()
    {
        var r = RunLicenseCheck(missing: null);
        Assert.True(r.ExitCode == 0, r.Output);
        Assert.Contains("CHECK DONE", r.Output, StringComparison.Ordinal);
    }

    [Trait("Req", "D3")]
    [Fact] // U-D3-02: one missing or empty license file stops the publication, and the message names it
    public void U_D3_02_a_missing_or_empty_license_file_is_refused_by_name()
    {
        var r = RunLicenseCheck(missing: "licenses/qpdf/NOTICE.md", empty: "NOTICE");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("license files missing or empty in artifacts/app: NOTICE, licenses/qpdf/NOTICE.md", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("CHECK DONE", r.Output, StringComparison.Ordinal);
    }
}
