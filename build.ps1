# Build script. Windows PowerShell 5.1 compatible.
param(
    [Parameter(Position = 0)]
    [ValidateSet('restore', 'build', 'test', 'publish', 'package', 'test-e2e', 'test-all', 'run', 'clean')]
    [string]$Command = 'build',
    [Parameter(Position = 1)]
    [string]$File,
    # restore: take the pinned qpdf files from this folder (hashes still checked) instead of the downloaded zip.
    [string]$QpdfDir,
    # test-e2e: show the app windows (the E2E harness adds --test-visible when VERSOPDF_E2E_VISIBLE=1).
    [switch]$Visible,
    # test-e2e: also run the delivered-exe tests, which use the real user settings (saved, restored and checked; opt-in).
    [switch]$Production,
    # package, test-all: package even if the known-vulnerability check cannot be done (no network, API error); a warning says so (D2).
    [switch]$AllowUncheckedDependencies
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$Artifacts = Join-Path $Root 'artifacts'
# Single source of truth: ProductName in Directory.Build.props. $Slug is the .NET-cased name of the solution, projects and folders.
$Product = ([xml](Get-Content (Join-Path $Root 'Directory.Build.props') -Raw)).Project.PropertyGroup.ProductName | Where-Object { $_ } | Select-Object -First 1
$Slug = 'VersoPdf'
if (-not $Product -or $Product.ToLowerInvariant() -ne $Slug.ToLowerInvariant()) { throw "ProductName '$Product' in Directory.Build.props does not match the project name '$Slug'" }
$Solution = Join-Path $Root "$Slug.slnx"
$Deps = Get-Content (Join-Path $Root 'deps.json') -Raw | ConvertFrom-Json
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $Root 'eng\DependencyCheck.ps1')

function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    Write-Host "> $Exe $($Arguments -join ' ')"
    # PS 5.1 turns native stderr into error records; rely on the exit code instead.
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Exe @Arguments } finally { $ErrorActionPreference = $saved }
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE" }
}

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Get-BytesSha256([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { -join ($sha.ComputeHash($Bytes) | ForEach-Object { $_.ToString('x2') }) } finally { $sha.Dispose() }
}

function Reset-Dir([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    New-Item -ItemType Directory -Path $Path | Out-Null
}

# A pinned zip from deps.json, kept in .cache: downloaded once, its SHA-256 checked on every use (a mismatch deletes it).
function Get-PinnedZip([string]$Url, [string]$Sha256, [string]$What) {
    $cache = Join-Path $Root '.cache'
    New-Item -ItemType Directory -Force -Path $cache | Out-Null
    $zipPath = Join-Path $cache ([IO.Path]::GetFileName(([Uri]$Url).AbsolutePath))
    if (-not (Test-Path -LiteralPath $zipPath)) {
        Write-Host "Downloading $Url"
        # PS 5.1 may default to TLS 1.0; add 1.2 without removing anything else (TLS 1.3 stays allowed).
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $tmp = "$zipPath.download"
        # The PS 5.1 progress bar slows large downloads many times over.
        $savedProgress = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try { Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing } finally { $ProgressPreference = $savedProgress }
        Move-Item -LiteralPath $tmp -Destination $zipPath -Force
    }
    $actual = Get-Sha256 $zipPath
    if ($actual -ne $Sha256) {
        Remove-Item -LiteralPath $zipPath -Force
        throw "$What zip SHA-256 mismatch: expected $Sha256, got $actual (cached file deleted)"
    }
    Write-Host "$What zip SHA-256 OK"
    $zipPath
}

# The pinned files of a dependency (deps.json: zipDir, files {name: SHA-256}), from its zip or from -SourceDir, each hash checked, into $Dest.
function Restore-PinnedFiles($Dep, [string]$What, [string]$Dest, [string]$SourceDir) {
    Reset-Dir $Dest
    $zip = if ($SourceDir) { $null } else { [IO.Compression.ZipFile]::OpenRead((Get-PinnedZip $Dep.url $Dep.sha256 $What)) }
    try {
        foreach ($prop in $Dep.files.PSObject.Properties) {
            if ($zip) {
                $entry = $zip.GetEntry("$($Dep.zipDir)/$($prop.Name)")
                if (-not $entry) { throw "$What file missing from the zip: $($Dep.zipDir)/$($prop.Name)" }
                $s = $entry.Open()
                $ms = New-Object IO.MemoryStream
                try { $s.CopyTo($ms) } finally { $s.Dispose() }
                $bytes = $ms.ToArray()
            }
            else {
                $f = Join-Path $SourceDir $prop.Name
                if (-not (Test-Path -LiteralPath $f)) { throw "$What file missing: $f" }
                $bytes = [IO.File]::ReadAllBytes($f)
            }
            $actual = Get-BytesSha256 $bytes
            if ($actual -ne $prop.Value) { throw "$What SHA-256 mismatch for $($prop.Name): expected $($prop.Value), got $actual" }
            [IO.File]::WriteAllBytes((Join-Path $Dest $prop.Name), $bytes)
        }
    } finally { if ($zip) { $zip.Dispose() } }
}

# PDF scripting engine (sandbox + QuickJS): never shipped, so scripting fails closed (404) whatever the options say.
$ScriptingFiles = @('build/pdf.sandbox.mjs', 'web/wasm/quickjs-eval.js', 'web/wasm/quickjs-eval.wasm', 'web/wasm/LICENSE_QUICKJS', 'web/wasm/LICENSE_PDFJS_QUICKJS')

# Shipped pdf.js files (S7) = zip minus source maps, debugger, sample PDF, scripting engine and unshipped locales.
function Test-PdfjsEntry([string]$Name, [string[]]$Languages) {
    if ($Name.EndsWith('/')) { return $false }
    if ($ScriptingFiles -ccontains $Name) { return $false }
    if ($Name.EndsWith('.map') -or $Name.EndsWith('.pdf')) { return $false }
    if ((Split-Path $Name -Leaf).StartsWith('debugger.')) { return $false }
    if ($Name.StartsWith('web/locale/')) {
        if ($Name -ceq 'web/locale/locale.json') { return $true }
        foreach ($l in $Languages) { if ($Name.StartsWith("web/locale/$l/")) { return $true } }
        return $false
    }
    return $true
}

function Restore-Pdfjs {
    $p = $Deps.pdfjs
    $zipPath = Get-PinnedZip $p.url $p.sha256 "pdf.js $($p.version)"

    $web = Join-Path $Artifacts 'web'
    Reset-Dir $web
    $webPrefix = [IO.Path]::GetFullPath($web).TrimEnd('\') + '\'
    $files = New-Object System.Collections.Generic.List[object]
    $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        foreach ($e in $zip.Entries) {
            if (-not (Test-PdfjsEntry $e.FullName $p.languages)) { continue }
            $rel = 'pdfjs/' + $e.FullName
            $dest = [IO.Path]::GetFullPath((Join-Path $web ($rel -replace '/', '\')))
            if (-not $dest.StartsWith($webPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "zip entry escapes artifacts/web: $($e.FullName)" }
            New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
            $s = $e.Open()
            $ms = New-Object IO.MemoryStream
            try { $s.CopyTo($ms) } finally { $s.Dispose() }
            $bytes = $ms.ToArray()
            [IO.File]::WriteAllBytes($dest, $bytes)
            $files.Add([ordered]@{ path = $rel; sha256 = (Get-BytesSha256 $bytes); size = $bytes.Length })
        }
    } finally { $zip.Dispose() }
    $sorted = @($files | Sort-Object { $_.path } -CaseSensitive)
    $manifest = [ordered]@{ version = $p.version; zipSha256 = $p.sha256; files = $sorted }
    [IO.File]::WriteAllText((Join-Path $web 'manifest.json'), ($manifest | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding $false))
    Write-Host "Extracted $($files.Count) pdf.js files to artifacts/web with manifest.json"
}

function Restore-Qpdf {
    Restore-PinnedFiles $Deps.qpdf "qpdf $($Deps.qpdf.version)" (Join-Path $Artifacts 'qpdf') $QpdfDir
    Write-Host "qpdf $($Deps.qpdf.version) restored to artifacts/qpdf (hashes OK)"
}

# mutool: test oracle only (AGPL), never shipped; restored by the test commands when missing or changed.
function Restore-Mutool {
    $exe = Join-Path $Artifacts 'mutool\mutool.exe'
    if ((Test-Path -LiteralPath $exe) -and (Get-Sha256 $exe) -eq $Deps.mutool.files.'mutool.exe') { return }
    Restore-PinnedFiles $Deps.mutool "MuPDF $($Deps.mutool.version)" (Join-Path $Artifacts 'mutool')
    Write-Host "mutool $($Deps.mutool.version) restored to artifacts/mutool (hash OK)"
}

function Invoke-Restore {
    Invoke-Native dotnet @('restore', $Solution, '--locked-mode')
    Restore-Pdfjs
    Restore-Qpdf
}

function Assert-Restored {
    if (-not (Test-Path (Join-Path $Artifacts 'web\manifest.json')) -or -not (Test-Path (Join-Path $Artifacts 'qpdf\qpdf.exe'))) {
        throw 'artifacts/web or artifacts/qpdf missing: run ./build.ps1 restore'
    }
    # publish copies artifacts/qpdf: it must be the qpdf deps.json pins, not one restored before a version change.
    foreach ($prop in $Deps.qpdf.files.PSObject.Properties) {
        $f = Join-Path $Artifacts "qpdf\$($prop.Name)"
        if (-not (Test-Path -LiteralPath $f) -or (Get-Sha256 $f) -ne $prop.Value) {
            throw "artifacts/qpdf/$($prop.Name) is not the file pinned for qpdf $($Deps.qpdf.version) in deps.json: run ./build.ps1 restore"
        }
    }
}

function Invoke-Publish {
    Assert-Restored
    $app = Join-Path $Artifacts 'app'
    Reset-Dir $app
    Invoke-Native dotnet @('publish', (Join-Path $Root "src\$Slug\$Slug.csproj"), '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-p:RestoreLockedMode=true', '-p:PublishReadyToRun=true', '-p:DebugType=none', '-p:PublishReferencesDocumentationFiles=false', '-o', $app)
    Copy-Item -Recurse (Join-Path $Artifacts 'web') (Join-Path $app 'web')
    Copy-Item -Recurse (Join-Path $Artifacts 'qpdf') (Join-Path $app 'qpdf')
    if (Get-ChildItem -LiteralPath $app -Recurse -Filter "$Product.TestMode*") { throw "$Product.TestMode found in artifacts/app" }
    if (Get-ChildItem -LiteralPath $app -File -Recurse | Where-Object { $_.Extension -in '.pdb', '.xml' }) { throw 'symbols or XML docs in artifacts/app' }
    # Case-insensitive: the project folder is $Slug.TestMode, the assembly $Product.TestMode.
    if ((Get-Content (Join-Path $app "$Product.deps.json") -Raw).IndexOf("$Product.TestMode", [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "$Product.deps.json mentions $Product.TestMode" }
    Assert-ShippedSignatures
    Assert-ShippedLicenses
    Write-Host "Published to artifacts/app"
}

# D3: the license and notice texts of VersoPDF and of every shipped component. qpdf\: also what qpdf30.dll has built in (ARCHITECTURE.md).
$LicenseFiles = @(
    'LICENSE'
    'NOTICE'
    'licenses/dotnet/LICENSE.TXT'
    'licenses/dotnet/THIRD-PARTY-NOTICES.TXT'
    'licenses/qpdf/LICENSE.txt'
    'licenses/qpdf/NOTICE.md'
    'licenses/qpdf/libjpeg-turbo-LICENSE.md'
    'licenses/qpdf/libjpeg-turbo-README.ijg'
    'licenses/qpdf/openssl-LICENSE.txt'
    'licenses/qpdf/zlib-LICENSE.txt'
    'licenses/webview2/LICENSE.txt'
    'licenses/webview2/NOTICE.txt'
    'licenses/windowsdesktop/LICENSE'
    'web/pdfjs/LICENSE'
)

function Assert-ShippedLicenses {
    $app = Join-Path $Artifacts 'app'
    $bad = @($LicenseFiles | Where-Object {
        $f = Join-Path $app $_
        -not (Test-Path -LiteralPath $f -PathType Leaf) -or (Get-Item -LiteralPath $f).Length -eq 0
    })
    if ($bad.Count -gt 0) { throw "license files missing or empty in artifacts/app: $($bad -join ', ')" }
}

# Every shipped Microsoft binary must carry a valid Microsoft Authenticode signature. Not checked: the product exe and dll (ours, unsigned) and qpdf\ (hash-pinned by deps.json).
# The two WebView2 managed wrappers are unsigned in the NuGet package; exact names only, covered by the contentHash of the locked package (RestoreLockedMode).
function Assert-ShippedSignatures {
    $app = [IO.Path]::GetFullPath((Join-Path $Artifacts 'app')).TrimEnd('\') + '\'
    $unsignedNuGet = @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll')
    $lock = Get-Content (Join-Path $Root "src\$Slug\packages.lock.json") -Raw | ConvertFrom-Json
    $locked = @($lock.dependencies.PSObject.Properties | ForEach-Object { $_.Value.PSObject.Properties } |
        Where-Object { $_.Name -eq 'Microsoft.Web.WebView2' -and $_.Value.contentHash })
    $bad = @()
    foreach ($f in Get-ChildItem -LiteralPath $app -Recurse -File | Where-Object { $_.Extension -in '.dll', '.exe' }) {
        $rel = $f.FullName.Substring($app.Length)
        if ($rel -like 'qpdf\*' -or $rel -in "$Product.exe", "$Product.dll") { continue }
        if ($rel -in $unsignedNuGet) {
            if ($locked.Count -eq 0) { $bad += "$rel (WebView2 package not hash-locked)" }
            continue
        }
        $sig = Get-AuthenticodeSignature -LiteralPath $f.FullName
        if ($sig.Status -ne 'Valid' -or -not $sig.SignerCertificate -or -not $sig.SignerCertificate.Subject.Contains('O=Microsoft Corporation')) { $bad += "$rel ($($sig.Status))" }
    }
    if ($bad.Count -gt 0) { throw "shipped files without a valid Microsoft signature: $($bad -join ', ')" }
    Write-Host "Authenticode: every shipped .dll/.exe is signed by Microsoft Corporation (exempt: $Product.*, qpdf\ hash-pinned, $($unsignedNuGet -join ', ') from the hash-locked WebView2 package)"
}

# Self-contained package: prints the bundled runtime and compares it with the local install (warning only); returns its version for the security check (D2).
function Write-BundledRuntimeInfo {
    $cfg = Get-Content (Join-Path $Artifacts "app\$Product.runtimeconfig.json") -Raw | ConvertFrom-Json
    if (-not $cfg.runtimeOptions.includedFrameworks) { throw "$Product.runtimeconfig.json has no includedFrameworks: the package is not self-contained" }
    $bundled = @($cfg.runtimeOptions.includedFrameworks)
    Write-Host ("Bundled .NET runtime: " + (($bundled | ForEach-Object { "$($_.name) $($_.version)" }) -join ', '))
    $desktop = $bundled | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' } | Select-Object -First 1
    if (-not $desktop) { throw 'Microsoft.WindowsDesktop.App is not bundled' }
    $have = [version](($desktop.version -split '[-+]')[0])
    $major = $have.Major

    # Local comparison: dotnet --list-runtimes (output captured, exit code checked like Invoke-Native).
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $lines = @(& dotnet --list-runtimes) } finally { $ErrorActionPreference = $saved }
    if ($LASTEXITCODE -ne 0) { throw "dotnet --list-runtimes failed with exit code $LASTEXITCODE" }
    $newest = $null
    foreach ($line in $lines) {
        if ($line -match "^Microsoft\.WindowsDesktop\.App ($major\.\d+\.\d+)\s") {
            $v = [version]$Matches[1]
            if (-not $newest -or $v -gt $newest) { $newest = $v }
        }
    }
    if (-not $newest) { Write-Host "No local Microsoft.WindowsDesktop.App $major.x found; the security check compares it with Microsoft's releases." }
    elseif ($have -lt $newest) { Write-Warning "The bundled runtime ($have) is behind the locally installed patch ($newest): update the .NET SDK, then re-package." }
    else { Write-Host "Bundled runtime $have is not older than the locally installed Microsoft.WindowsDesktop.App $newest (local install only; see the security check)." }
    return $desktop.version
}

# pdf.js and qpdf as published in artifacts/app, checked against deps.json so that the security check (D2) sees what ships.
function Get-ShippedDependencies {
    $app = Join-Path $Artifacts 'app'
    $manifest = Get-Content (Join-Path $app 'web\manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.version -ne $Deps.pdfjs.version -or $manifest.zipSha256 -ne $Deps.pdfjs.sha256) {
        throw "artifacts/app ships pdf.js $($manifest.version), deps.json pins $($Deps.pdfjs.version): run ./build.ps1 restore"
    }
    # Every file under web/pdfjs is in the manifest with its hash, and every manifest entry is there (S7).
    $pdfjs = [IO.Path]::GetFullPath((Join-Path $app 'web\pdfjs')).TrimEnd('\') + '\'
    $onDisk = @{}
    if (Test-Path -LiteralPath $pdfjs) {
        foreach ($f in Get-ChildItem -LiteralPath $pdfjs -Recurse -File) { $onDisk['pdfjs/' + $f.FullName.Substring($pdfjs.Length).Replace('\', '/')] = $f.FullName }
    }
    $listed = @{}
    foreach ($entry in $manifest.files) {
        $listed[$entry.path] = $true
        $f = $onDisk[$entry.path]
        if (-not $f -or (Get-Sha256 $f) -ne $entry.sha256) { throw "artifacts/app/web/$($entry.path) is missing or differs from manifest.json: run ./build.ps1 restore, then publish" }
    }
    foreach ($path in $onDisk.Keys) {
        if (-not $listed.ContainsKey($path)) { throw "artifacts/app/web/$path is not in manifest.json: run ./build.ps1 restore, then publish" }
    }
    Write-Host "pdf.js: the $($listed.Count) published files match manifest.json"
    foreach ($prop in $Deps.qpdf.files.PSObject.Properties) {
        $f = Join-Path $app "qpdf\$($prop.Name)"
        if (-not (Test-Path -LiteralPath $f) -or (Get-Sha256 $f) -ne $prop.Value) {
            throw "artifacts/app/qpdf/$($prop.Name) is not the file pinned for qpdf $($Deps.qpdf.version) in deps.json: run ./build.ps1 restore"
        }
    }
    @(
        [pscustomobject]@{ Name = 'pdf.js'; Version = $Deps.pdfjs.version; Url = $Deps.pdfjs.url }
        [pscustomobject]@{ Name = 'qpdf'; Version = $Deps.qpdf.version; Url = $Deps.qpdf.url }
    )
}

# Release zip: the published folder (Invoke-Publish already refuses the test-mode DLL), checked again inside the zip.
# No zip while a shipped dependency has a known vulnerability (D2).
function Invoke-Package {
    Invoke-Publish
    $version = ([xml](Get-Content (Join-Path $Root "src\$Slug\$Slug.csproj") -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $zip = Join-Path $Artifacts "$Product-$version.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    $runtime = Write-BundledRuntimeInfo
    $check = Invoke-DependencySecurityCheck -Dependencies (Get-ShippedDependencies) -Dotnet $runtime
    Assert-DependencySecurity $check -AllowUnchecked:$AllowUncheckedDependencies
    # Entry names with '/' (ZIP specification): .NET Framework's CreateFromDirectory writes '\', which other tools misread.
    $app = [IO.Path]::GetFullPath((Join-Path $Artifacts 'app')).TrimEnd('\') + '\'
    $out = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem -LiteralPath $app -Recurse -File | Sort-Object FullName) {
            $name = $f.FullName.Substring($app.Length).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($out, $f.FullName, $name, [IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally { $out.Dispose() }
    $z = [IO.Compression.ZipFile]::OpenRead($zip)
    try { $bad = @($z.Entries | Where-Object { $_.FullName -match 'TestMode' -or ($_.Name -like '*deps.json' -and (New-Object IO.StreamReader($_.Open())).ReadToEnd().IndexOf('TestMode', [StringComparison]::OrdinalIgnoreCase) -ge 0) }) }
    finally { $z.Dispose() }
    if ($bad.Count -gt 0) { Remove-Item -LiteralPath $zip -Force; throw "test-mode content in the package: $($bad.FullName -join ', ')" }
    $z = [IO.Compression.ZipFile]::OpenRead($zip)
    try { $backslash = @($z.Entries | Where-Object { $_.FullName.Contains('\') }) }
    finally { $z.Dispose() }
    if ($backslash.Count -gt 0) { Remove-Item -LiteralPath $zip -Force; throw "zip entry names with '\': $($backslash[0].FullName)" }
    Write-Host "Package: $zip"
    Write-Host "SHA-256: $(Get-Sha256 $zip)"
}
function Invoke-TestE2E {
    Reset-Dir (Join-Path $Artifacts 'e2e-failures')
    Invoke-Publish
    Restore-Mutool
    $e2e = Join-Path $Artifacts 'e2e-app'
    Reset-Dir $e2e
    Copy-Item -Path (Join-Path $Artifacts 'app\*') -Destination $e2e -Recurse
    $tmOut = Join-Path $Artifacts 'testmode-bin'
    Invoke-Native dotnet @('build', (Join-Path $Root "src\$Slug.TestMode\$Slug.TestMode.csproj"), '-c', 'Release', '-o', $tmOut)
    Copy-Item -LiteralPath (Join-Path $tmOut "$Product.TestMode.dll") -Destination $e2e
    $before = Get-MemoryState
    Write-Host ("Memory before E2E: commit {0:N0} %, csrss GPU commit {1:N0} MB" -f $before.CommitPct, $before.CsrssGpuMB)
    if ($before.CommitPct -gt 80) { throw "Commit charge at $([math]::Round($before.CommitPct)) % (> 80 %): E2E not started. Sign out or restart to free it." }
    $env:VERSOPDF_E2E_VISIBLE = if ($Visible) { '1' } else { $null }
    $env:VERSOPDF_E2E_PRODUCTION = if ($Production) { '1' } else { $null }
    # Tests run in parallel (tests\VersoPdf.E2E\Parallelism.cs); the summary lists the slowest ones to keep the suite fast.
    try { Invoke-Native dotnet @('test', '--project', (Join-Path $Root "tests\$Slug.E2E\$Slug.E2E.csproj"), '-c', 'Release', '--show-slowest-tests', '10') }
    finally {
        $env:VERSOPDF_E2E_VISIBLE = $null; $env:VERSOPDF_E2E_PRODUCTION = $null; Stop-E2EInstances
        $after = Get-MemoryState
        $delta = $after.CsrssGpuMB - $before.CsrssGpuMB
        Write-Host ("Memory after E2E: commit {0:N0} %, csrss GPU commit {1:N0} MB ({2:+0;-0} MB, freed only at sign-out)" -f $after.CommitPct, $after.CsrssGpuMB, $delta)
        if ($delta -gt 400) { Write-Warning "csrss GPU commit grew by $([math]::Round($delta)) MB during the run: a test probably kills the app before its WebView2 processes" }
    }
}

# Commit charge in % and the GPU memory committed for this session's csrss.exe, which keeps what a badly killed window leaks.
function Get-MemoryState {
    $session = (Get-Process -Id $PID).SessionId
    $csrss = (Get-Process csrss | Where-Object SessionId -eq $session).Id
    $category = New-Object Diagnostics.PerformanceCounterCategory('GPU Process Memory')
    $gpu = 0
    foreach ($instance in $category.GetInstanceNames() | Where-Object { $_ -like "pid_${csrss}_*" }) {
        $counter = New-Object Diagnostics.PerformanceCounter('GPU Process Memory', 'Total Committed', $instance, $true)
        try { $gpu += $counter.NextValue() } finally { $counter.Dispose() }
    }
    $commit = New-Object Diagnostics.PerformanceCounter('Memory', '% Committed Bytes In Use', '', $true)
    try { $pct = $commit.NextValue() } finally { $commit.Dispose() }
    [pscustomobject]@{ CommitPct = $pct; CsrssGpuMB = $gpu / 1MB }
}

# Kills app instances started by the E2E run (from artifacts\e2e-app or artifacts\app) that a failed test left behind.
function Stop-E2EInstances {
    $dirs = @((Join-Path $Artifacts 'e2e-app\'), (Join-Path $Artifacts 'app\'))
    $left = @(Get-CimInstance Win32_Process -Filter "Name='$Product.exe'" | Where-Object {
        $p = $_.ExecutablePath; $p -and ($dirs | Where-Object { $p.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }) })
    # taskkill /T ends the WebView2 children before the app: the reverse order leaks session GPU memory.
    foreach ($p in $left) { & taskkill.exe /F /T /PID $p.ProcessId 2>&1 | Out-Null }
    if ($left.Count -gt 0) { Write-Host "Killed $($left.Count) leftover $Product instance(s) after the E2E run"; Start-Sleep -Seconds 2 }
    # Data roots and generated inputs of hosts that were never disposed.
    Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter "$($Product.ToLowerInvariant())-e2e-*" -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
}

# Unit tests, then integration tests (real qpdf from the published copy, mutool from deps.json); both run, then the failures are reported.
function Invoke-Tests {
    Assert-Restored
    # The integration tests run the published qpdf: publish again when it is missing or is not the one deps.json pins.
    $stale = @($Deps.qpdf.files.PSObject.Properties | Where-Object {
        $f = Join-Path $Artifacts "app\qpdf\$($_.Name)"
        -not (Test-Path -LiteralPath $f) -or (Get-Sha256 $f) -ne $_.Value
    })
    if ($stale.Count -gt 0) { Invoke-Publish }
    Restore-Mutool
    $failed = @()
    foreach ($p in "$Slug.Tests", "$Slug.IntegrationTests") {
        try { Invoke-Native dotnet @('test', '--project', (Join-Path $Root "tests\$p\$p.csproj"), '-c', 'Release') } catch { $failed += $p }
    }
    if ($failed.Count -gt 0) { throw "test failures in: $($failed -join ', ')" }
}

# Dot-sourced (tests of the functions above): define them and run no command.
if ($MyInvocation.InvocationName -eq '.') { return }

switch ($Command) {
    'restore' { Invoke-Restore }
    'build' { Invoke-Native dotnet @('build', $Solution, '-c', 'Release') }
    'test' { Invoke-Tests }
    'publish' { Invoke-Publish }
    'package' { Invoke-Package }
    'test-e2e' { Invoke-TestE2E }
    'test-all' {
        Invoke-Tests
        # The zip exists before the E2E run, so the package checks there are not skipped.
        Invoke-Package
        Invoke-TestE2E
    }
    'run' {
        $exe = Join-Path $Artifacts "app\$Product.exe"
        if (-not (Test-Path $exe)) { throw 'artifacts/app missing: run ./build.ps1 publish' }
        if ($File) { & $exe $File } else { & $exe }
    }
    'clean' {
        foreach ($d in @($Artifacts) + @(Get-ChildItem -Path (Join-Path $Root 'src'), (Join-Path $Root 'tests') -Directory -Recurse -Include bin, obj | ForEach-Object FullName)) {
            if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force }
        }
    }
}
