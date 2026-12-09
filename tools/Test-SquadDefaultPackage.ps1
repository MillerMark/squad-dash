param(
    [Parameter(Mandatory)][string]$PackageDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$assemblyPath = Join-Path $package "publish\app\SquadDash.App.dll"
$assembly = [Reflection.Assembly]::LoadFile($assemblyPath)
$configuration = $assembly.GetCustomAttributesData() |
    Where-Object { $_.AttributeType.FullName -eq "System.Reflection.AssemblyConfigurationAttribute" }
if ($configuration.ConstructorArguments[0].Value -ne "Release") {
    throw "Package mismatch: a Release application assembly is required."
}
$stream = $assembly.GetManifestResourceStream("SquadDash.Assets.squad-acquisition-evidence.v1.json")
if ($null -eq $stream) { throw "Package mismatch: acquisition resource is missing." }
$bytes = [IO.MemoryStream]::new()
try { $stream.CopyTo($bytes) } finally { $stream.Dispose() }
$resourceBytes = $bytes.ToArray()
$bytes.Dispose()
$resource = [Text.Encoding]::UTF8.GetString($resourceBytes) | ConvertFrom-Json
$resourceHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($resourceBytes)).ToLowerInvariant()
$sourceHash = (Get-FileHash "$root\SquadDash\Assets\squad-acquisition-evidence.v1.json").Hash.ToLowerInvariant()
if ($resourceHash -ne $sourceHash -or $resource.npm.approvedVersion -ne "2.0.0" -or
    $resource.npm.packages[0].integrity -ne "sha512-0P2i1QTGeLl4VRCtqGFBZQPwKOba5cxT6B+sK+zTb7iSHSOtv6XKa8hAbhshgGN+Xt0i0y5J8XBTQqJ8EFmMEA==" -or
    $null -ne $resource.winget.approvedVersion) {
    throw "Package mismatch: embedded acquisition policy is not the qualified exact npm 2.0.0 policy."
}
$policy = $assembly.GetType("SquadDash.SquadAcquisitionPolicy", $true)
if ($policy.GetProperty("NpmVersion").GetValue($null) -ne "2.0.0" -or
    $assembly.GetType("SquadDash.SquadRuntimeCompatibility", $true).GetField("BaselineCliVersion").GetRawConstantValue() -ne "0.12.0") {
    throw "Package mismatch: compiled acquisition default and legacy baseline are not independent."
}
$sdk = Join-Path $package "publish\sdk"
$manifest = Get-Content "$sdk\package.json" -Raw | ConvertFrom-Json
$lock = Get-Content "$sdk\package-lock.json" -Raw | ConvertFrom-Json -AsHashtable
$installed = Get-Content "$sdk\node_modules\@bradygaster\squad-sdk\package.json" -Raw | ConvertFrom-Json
if ($manifest.dependencies.'@bradygaster/squad-sdk' -ne "0.9.5-insider.1" -or
    $installed.version -ne "0.9.5-insider.1" -or
    $lock.packages.'node_modules/@bradygaster/squad-sdk'.version -ne "0.9.5-insider.1") {
    throw "Package mismatch: embedded SDK must remain 0.9.5-insider.1."
}
$requiredPatches = @{
    "@bradygaster+squad-sdk+0.9.5-insider.1.patch" = "cb3a452fba2d27c6a837f541a1548815621e69d16671856f1874cbdedd1e3017"
    "@github+copilot-sdk+0.1.32.patch" = "8139868852d9253eba840ce017a6736f80f5c50a97ec5066ae2f3a5a4a2e3f03"
}
$actualPatches = @(Get-ChildItem "$sdk\patches" -Filter "*.patch" -File)
if ($actualPatches.Count -ne $requiredPatches.Count) { throw "Package mismatch: unexpected patch set." }
foreach ($patch in $actualPatches) {
    $normalized = [Text.Encoding]::UTF8.GetBytes(([IO.File]::ReadAllText($patch.FullName)).Replace("`r`n", "`n"))
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($normalized)).ToLowerInvariant()
    if ($hash -ne $requiredPatches[$patch.Name]) { throw "Package mismatch: patch $($patch.Name)." }
}
# Compare the patched runtime files, not just the retained patch filenames.
$patchedFiles = @(
    "node_modules\@bradygaster\squad-sdk\dist\remote\bridge.d.ts",
    "node_modules\@bradygaster\squad-sdk\dist\remote\bridge.js",
    "node_modules\@bradygaster\squad-sdk\dist\remote\types.d.ts",
    "node_modules\@github\copilot-sdk\dist\session.d.ts",
    "node_modules\@github\copilot-sdk\dist\session.js"
)
foreach ($file in @("package.json", "package-lock.json") + $patchedFiles) {
    if ((Get-FileHash (Join-Path $sdk $file)).Hash -ne
        (Get-FileHash (Join-Path "$root\Squad.SDK" $file)).Hash) {
        throw "Package mismatch: SDK payload $file differs from the qualified source."
    }
}
$installers = @(Get-ChildItem -LiteralPath $package -Filter "*-Setup.exe" -File)
if ($installers.Count -ne 1) { throw "Package mismatch: exactly one final installer is required." }
$files = @($assemblyPath, $installers[0].FullName,
    (Join-Path $package "publish\launcher\SquadDash.exe"),
    "$sdk\package.json", "$sdk\package-lock.json",
    "$sdk\node_modules\@bradygaster\squad-sdk\package.json",
    "$sdk\runPrompt.js", "$sdk\squadService.js", "$sdk\steeringProtocol.js", "$sdk\ollamaCompatProxy.mjs")
$files += $actualPatches.FullName
$files += $patchedFiles | ForEach-Object { Join-Path $sdk $_ }
[ordered]@{
    schemaVersion = 1
    qualificationProducer = "SQUADCOMPAT-20261124-011"
    configuration = "Release"
    qualified = $true
    packageDirectory = $package
    acquisitionVersion = $resource.npm.approvedVersion
    acquisitionResourceSha256 = $resourceHash
    embeddedSdkVersion = $installed.version
    patchHashesNormalizedLf = $requiredPatches
    artifacts = @($files | ForEach-Object {
        [ordered]@{ path = [IO.Path]::GetRelativePath($root, $_); sha256 = (Get-FileHash $_).Hash.ToLowerInvariant() }
    })
} | ConvertTo-Json -Depth 8
