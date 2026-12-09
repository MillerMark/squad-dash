# installer\build-installer.ps1
# Builds the SquadDash installer locally.
#
# Usage:
#   .\installer\build-installer.ps1              # auto-detects version from csproj + git commit count
#   .\installer\build-installer.ps1 -Version 1.0.0.819  # override version explicitly
#
# Prerequisites:
#   - .NET 10 SDK
#   - Node.js / npm (for npm ci)
#   - Inno Setup 6  (https://jrsoftware.org/isdl.php)
#
# NOTE: Node.js is a RUNTIME prerequisite for SquadDash — it is NOT bundled in
# the installer. SquadSdkProcess.cs calls `node runPrompt.js` from PATH.
# The WinGet manifest should declare Node.js as a dependency, or the README
# should document installing it first.

param(
    [string]$Version = "",
    [string]$StagingName = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root      = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $root "artifacts"
if ($StagingName) {
    if ($StagingName -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]*$') {
        throw "StagingName must be a simple directory name."
    }
    $artifacts = Join-Path $artifacts $StagingName
    if (Test-Path -LiteralPath $artifacts) {
        throw "Named staging directory already exists: $artifacts. Choose a fresh name."
    }
}
$logs      = Join-Path $artifacts "logs"

# Keep build output friendly to transcript renderers. MSBuild's terminal logger
# emits ANSI cursor updates that look great in a real console but can overwhelm
# captured terminals.
$env:NO_COLOR = "1"
$env:DOTNET_NOLOGO = "1"
$env:npm_config_audit = "false"
$env:npm_config_fund = "false"
$env:npm_config_progress = "false"
$dotnetLogOptions = @("--tl:off", "--verbosity", "minimal", "/nologo")

# Derive version from csproj + git commit count when not supplied
if (-not $Version) {
    $csproj      = Join-Path $root "SquadDash\SquadDash.csproj"
    $xml         = [xml](Get-Content $csproj -Raw)
    $prefix      = $xml.Project.PropertyGroup.VersionPrefix | Where-Object { $_ } | Select-Object -First 1
    $commitCount = git -C $root rev-list --count HEAD 2>$null
    if (-not $prefix)      { Write-Error "Could not read VersionPrefix from $csproj"; exit 1 }
    if (-not $commitCount) { Write-Error "Could not determine git commit count.";      exit 1 }
    $Version = "$prefix.$commitCount"
    Write-Host "Auto-detected version: $Version"
}

# ---------------------------------------------------------------------------
# 1. Clean staging directories
# ---------------------------------------------------------------------------
if (-not $StagingName) {
    Remove-Item $artifacts -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Force "$artifacts\publish\launcher" | Out-Null
New-Item -ItemType Directory -Force "$artifacts\publish\app"      | Out-Null
New-Item -ItemType Directory -Force "$artifacts\publish\sdk"      | Out-Null
New-Item -ItemType Directory -Force $logs                         | Out-Null

# ---------------------------------------------------------------------------
# 2. Publish launcher  (SquadDash.exe — the thin wrapper that opens the app)
# ---------------------------------------------------------------------------
Write-Host "`n▶ Publishing launcher..."
dotnet publish "$root\SquadDashLauncher\SquadDashLauncher.csproj" `
    -c Release -r win-x64 --no-self-contained `
    -p:EnableRunSlotDeployment=false `
    -p:VersionPrefix=$Version `
    -o "$artifacts\publish\launcher" `
    @dotnetLogOptions `
    *>&1 | Tee-Object -FilePath "$logs\publish-launcher.log"

if ($LASTEXITCODE -ne 0) { Write-Error "Launcher publish failed."; exit 1 }

# ---------------------------------------------------------------------------
# 3. Publish app payload  (SquadDash.App.exe + all DLLs / assets)
#
#    Explicitly disable run-slot deployment even if an inherited property changes.
# ---------------------------------------------------------------------------
Write-Host "`n▶ Publishing app payload..."
dotnet publish "$root\SquadDash\SquadDash.csproj" `
    -c Release -r win-x64 --no-self-contained `
    -p:EnableRunSlotDeployment=false `
    -p:VersionPrefix=$Version `
    -o "$artifacts\publish\app" `
    @dotnetLogOptions `
    *>&1 | Tee-Object -FilePath "$logs\publish-app.log"

if ($LASTEXITCODE -ne 0) { Write-Error "App publish failed."; exit 1 }

# ---------------------------------------------------------------------------
# 4. Bundle Squad.SDK (production deps only — omit devDependencies)
# ---------------------------------------------------------------------------
Write-Host "`n▶ Bundling Squad.SDK..."

function Assert-SdkPatchSet {
    param([string]$SdkPath, [switch]$CheckInstalled)

    # Node handles the lock's empty root key without requiring PowerShell 7's -AsHashtable.
    $validate = @'
const fs = require('node:fs');
const path = require('node:path');
const sdk = process.argv[1];
const readJson = file => JSON.parse(fs.readFileSync(file, 'utf8'));
const lock = readJson(path.join(sdk, 'package-lock.json'));
const required = {
    '@bradygaster/squad-sdk': '0.9.5-insider.1',
    '@github/copilot-sdk': '0.1.32'
};
const expected = Object.entries(required).map(([name, version]) =>
    name.replaceAll('/', '+') + '+' + version + '.patch').sort();
const actual = fs.readdirSync(path.join(sdk, 'patches'))
    .filter(name => name.endsWith('.patch')).sort();
if (JSON.stringify(actual) !== JSON.stringify(expected))
    throw new Error('Required SDK patch set is missing or has unexpected versions in ' + sdk);
for (const [name, version] of Object.entries(required)) {
    if (lock.packages['node_modules/' + name]?.version !== version)
        throw new Error('SDK patch version mismatch for ' + name + ' in package-lock.json');
}
if (process.argv[2] === 'True') {
    for (const name of [...Object.keys(required), 'patch-package']) {
        const installed = readJson(path.join(sdk, 'node_modules', name, 'package.json'));
        if (installed.version !== lock.packages['node_modules/' + name]?.version)
            throw new Error('Installed SDK package ' + name + ' does not match package-lock.json');
    }
}
'@
    node --input-type=commonjs -e $validate $SdkPath $CheckInstalled.IsPresent
    if ($LASTEXITCODE -ne 0) { throw "SDK patch/version validation failed in $SdkPath." }
}

$sdkSource = Join-Path $root "Squad.SDK"
$sdkBuild = Join-Path $artifacts "sdk-build"
$sdkPayload = Join-Path $artifacts "publish\sdk"
Assert-SdkPatchSet -SdkPath $sdkSource
New-Item -ItemType Directory -Force $sdkBuild | Out-Null
# Build from source in isolation; never prune or overwrite the developer's node_modules.
Copy-Item "$sdkSource\*.ts" -Destination $sdkBuild
Copy-Item "$sdkSource\tsconfig.json" -Destination $sdkBuild
foreach ($destination in @($sdkBuild, $sdkPayload)) {
    Copy-Item "$sdkSource\package.json", "$sdkSource\package-lock.json" -Destination $destination
    Copy-Item "$sdkSource\patches" -Destination $destination -Recurse
}

Push-Location $sdkBuild
try {
    npm ci --include=dev --ignore-scripts=false --engine-strict *>&1 | Tee-Object -FilePath "$logs\npm-ci-sdk-build.log"
    if ($LASTEXITCODE -ne 0) { throw "SDK build npm ci (including required patches) failed." }
    Assert-SdkPatchSet -SdkPath $sdkBuild -CheckInstalled

    npm run build *>&1 | Tee-Object -FilePath "$logs\npm-build-sdk.log"
    if ($LASTEXITCODE -ne 0) { throw "SDK npm run build failed." }

    Get-ChildItem -File -Filter "*.js" | Copy-Item -Destination $sdkPayload
    Get-ChildItem -LiteralPath $sdkSource -File -Filter "*.mjs" |
        Where-Object { $_.Name -notlike "*.test.mjs" -and $_.Name -ne "offline-test-guard.mjs" } |
        Copy-Item -Destination $sdkPayload
}
finally {
    Pop-Location
}

# Install fresh production dependencies with the retained lock and required patches.
Push-Location $sdkPayload
try {
    npm ci --omit=dev --ignore-scripts=false --engine-strict *>&1 | Tee-Object -FilePath "$logs\npm-ci-sdk-production.log"
    if ($LASTEXITCODE -ne 0) { throw "SDK production npm ci (including required patches) failed." }
    Assert-SdkPatchSet -SdkPath $sdkPayload -CheckInstalled
}
finally {
    Pop-Location
}

# ---------------------------------------------------------------------------
# 5. Compile installer with Inno Setup 6
# ---------------------------------------------------------------------------
$iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) {
    Write-Error "Inno Setup 6 not found at '$iscc'. Install it from https://jrsoftware.org/isdl.php"
    exit 1
}

Write-Host "`n▶ Compiling installer..."
& $iscc /DAppVersion=$Version "/DArtifactsDirectory=$artifacts" "$root\installer\SquadDash.iss" *>&1 | Tee-Object -FilePath "$logs\inno-setup.log"
if ($LASTEXITCODE -ne 0) { Write-Error "ISCC compilation failed."; exit 1 }

# ---------------------------------------------------------------------------
# 6. Report result
# ---------------------------------------------------------------------------
$output = "$artifacts\SquadDash-$Version-Setup.exe"
if (Test-Path $output) {
    # Get-FileHash requires PowerShell 4+; fall back to .NET SHA256 if unavailable
    if (Get-Command Get-FileHash -ErrorAction SilentlyContinue) {
        $hash = (Get-FileHash $output -Algorithm SHA256).Hash
    } else {
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        $stream = [System.IO.File]::OpenRead($output)
        try   { $bytes = $sha256.ComputeHash($stream) }
        finally { $stream.Dispose(); $sha256.Dispose() }
        $hash = ($bytes | ForEach-Object { $_.ToString("X2") }) -join ""
    }
    Write-Host ""
    Write-Host "✅ Installer built: $output"
    Write-Host "   SHA256: $hash"
} else {
    Write-Error "Installer not found at expected path: $output"
    exit 1
}
