param(
    [string]$Version = '1.5.2-beta',
    [string]$DotnetPath = 'dotnet',
    [string]$NuGetSource = '',
    [string]$SdiIndexSourceDir = '',
    [string]$StageRoot = '',
    [string]$ManifestSigner = '',
    [string]$ReviewDirectory = '',
    [switch]$LocalPreview
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DistributionInventory.ps1')

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw 'Invalid release version.' }
if (!$LocalPreview -and (!$env:CVX_MANIFEST_PUBLIC_KEY -or !$ManifestSigner -or !(Test-Path -LiteralPath $ManifestSigner -PathType Leaf))) {
    throw 'Release requires a pinned public key and an authorized offline manifest signer. Use -LocalPreview only for unpublished builds.'
}
if (!$LocalPreview) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $root 'src/CoreVeyX.App/CoreVeyX.App.csproj') -Raw)
    if ($Version -cne $project.Project.PropertyGroup.InformationalVersion) {
        throw 'The release version must match the application version.'
    }
    if (!$ReviewDirectory -or !(Test-Path -LiteralPath (Join-Path $ReviewDirectory 'review.json') -PathType Leaf)) {
        throw 'Supply the distribution review directory before signing.'
    }
}
if ([string]::IsNullOrWhiteSpace($StageRoot)) {
    $StageRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("CoreVeyX_Pkg_" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
}
$StageRoot = Join-Path ([IO.Path]::GetFullPath($StageRoot)) ([guid]::NewGuid().ToString('N'))
$outDir = Join-Path $StageRoot 'candidate'
$stage = Join-Path $StageRoot 'stage'
$setupOut = Join-Path $StageRoot 'setup_pub'

$fullSha = (git -C $root rev-parse HEAD).Trim()
$shortSha = $fullSha.Substring(0, 7)

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

New-Item -ItemType Directory -Path $stage, $setupOut, $outDir -Force | Out-Null

$sourceArgs = @()
if (-not [string]::IsNullOrWhiteSpace($NuGetSource)) {
    $sourceArgs = @('--source', $NuGetSource)
}

Write-Output "=== 1. Publish CoreVeyX App, Worker, Updater (self-contained win-x64, v$Version+$shortSha) ==="
& $DotnetPath publish (Join-Path $root 'src\CoreVeyX.App\CoreVeyX.App.csproj') -c Release -r win-x64 --self-contained true @sourceArgs -m:1 -p:UseSharedCompilation=false -nr:false -p:InformationalVersion="$Version+$shortSha" -p:SourceRevisionId=$fullSha -o $stage
if ($LASTEXITCODE -ne 0) { throw "App publish failed ($LASTEXITCODE)" }

& $DotnetPath publish (Join-Path $root 'src\CoreVeyX.Worker\CoreVeyX.Worker.csproj') -c Release -r win-x64 --self-contained true @sourceArgs -m:1 -p:UseSharedCompilation=false -nr:false -p:InformationalVersion="$Version+$shortSha" -p:SourceRevisionId=$fullSha -o $stage
if ($LASTEXITCODE -ne 0) { throw "Worker publish failed ($LASTEXITCODE)" }

& $DotnetPath publish (Join-Path $root 'src\CoreVeyX.Updater\CoreVeyX.Updater.csproj') -p:PublishSingleFile=true "-p:DistributionManifestDirectory=$StageRoot" -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -c Release -r win-x64 --self-contained true @sourceArgs -m:1 -p:UseSharedCompilation=false -nr:false -p:InformationalVersion="$Version+$shortSha" -p:SourceRevisionId=$fullSha -o $stage
if ($LASTEXITCODE -ne 0) { throw "Updater publish failed ($LASTEXITCODE)" }

Get-ChildItem $stage -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Output '=== 2. Bundle 68 SDI Offline Indexes + Torrent + Manifest ==='
Add-Type -AssemblyName System.IO.Compression.FileSystem
$sdiDir = Join-Path $stage 'Data\SdiIndexes'
New-Item -ItemType Directory -Path $sdiDir -Force | Out-Null

if (-not [string]::IsNullOrWhiteSpace($SdiIndexSourceDir) -and (Test-Path $SdiIndexSourceDir)) {
    Copy-Item (Join-Path $SdiIndexSourceDir 'DP_*.bin') $sdiDir -Force
    if (Test-Path (Join-Path $SdiIndexSourceDir 'SDI_Update.torrent')) {
        Copy-Item (Join-Path $SdiIndexSourceDir 'SDI_Update.torrent') (Join-Path $sdiDir 'SDI_Update.torrent') -Force
    }
    if (Test-Path (Join-Path $SdiIndexSourceDir 'index_manifest.json')) {
        Copy-Item (Join-Path $SdiIndexSourceDir 'index_manifest.json') (Join-Path $sdiDir 'index_manifest.json') -Force
    }
}
else {
    throw "Supply a reviewed offline index directory with -SdiIndexSourceDir."
}

$binCount = (Get-ChildItem $sdiDir -Filter 'DP_*.bin').Count
if ($binCount -ne 68) { throw "Expected 68 DP_*.bin, got $binCount" }
if (-not (Test-Path (Join-Path $sdiDir 'SDI_Update.torrent'))) { throw 'Missing SDI_Update.torrent in Data\SdiIndexes' }
if (-not (Test-Path (Join-Path $sdiDir 'index_manifest.json'))) { throw 'Missing index_manifest.json in Data\SdiIndexes' }

$sevenZHash = (Get-FileHash (Join-Path $stage 'tools\7zip\7zr.exe') -Algorithm SHA256).Hash.ToLowerInvariant()

# Verify the same offline metadata and file hashes used by the running application.
$verifyDir = [IO.Directory]::CreateDirectory((Join-Path $StageRoot 'verifier')).FullName
foreach ($assembly in 'SharpCompress','CoreVeyX.Core','CoreVeyX.Infrastructure') {
    # Loading from a separate directory leaves the payload unlocked for Authenticode signing.
    $path = Join-Path $verifyDir "$assembly.dll"
    Copy-Item -LiteralPath (Join-Path $stage "$assembly.dll") -Destination $path
    [void][Reflection.Assembly]::LoadFrom($path)
}
$provider = [CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider]::new(
    (Join-Path $StageRoot 'empty-cache'),$null,$null,$null,$sdiDir)
$metadata = $provider.GetMetadataAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
if (!$metadata.IsAvailable -or $metadata.EntryCount -ne $binCount -or !$provider.OfficialCatalog -or
    $provider.OfficialCatalog.IndexFileCount -ne $binCount) {
    throw 'Invalid SDI bundle or torrent metadata.'
}

if (!$LocalPreview) {
    $policy = [CoreVeyX.Core.Updates.UpdateSecurityPolicy]::new()
    if ($policy.TrustedManifestPublicKeysSpkiBase64['coreveyx-release-v1'] -cne $env:CVX_MANIFEST_PUBLIC_KEY) {
        throw 'The compiled public key does not match the authorized release pin.'
    }
    & (Join-Path $PSScriptRoot 'sign-release.ps1') -TargetDirectory $stage -RequireTrusted
    foreach ($name in 'CoreVeyX.exe','CoreVeyX.Worker.exe','CoreVeyX.Updater.exe') {
        $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $stage $name)
        if ($sig.Status -ne 'Valid' -or !$sig.TimeStamperCertificate -or $sig.SignerCertificate.Subject -ne 'CN=Md. Arafat Islam') {
            throw "Untrusted or untimestamped publisher for $name"
        }
    }
}

$manifests = @('CoreVeyX.deps.json','CoreVeyX.Worker.deps.json' | ForEach-Object { Join-Path $stage $_ })
$manifests += Join-Path $StageRoot 'CoreVeyX.Updater.deps.json'
$shipped = Get-DistributionLibraries $manifests
Write-DistributionNotices $stage $root $shipped $Version $ReviewDirectory -LocalPreview:$LocalPreview

Write-Output '=== 3. Build Embedded Setup Payload & Single-File CoreVeyX.Setup.exe ==='
$payloadZip = Join-Path $StageRoot 'CoreVeyX-payload.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

& $DotnetPath publish (Join-Path $root 'installer\CoreVeyX.Setup\CoreVeyX.Setup.csproj') -c Release -r win-x64 --self-contained true @sourceArgs -m:1 -p:UseSharedCompilation=false -nr:false -p:PublishSingleFile=true "-p:DistributionManifestDirectory=$StageRoot" -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:InformationalVersion="$Version+$shortSha" -p:SourceRevisionId=$fullSha "-p:InstallerPayload=$payloadZip" -o $setupOut
if ($LASTEXITCODE -ne 0) { throw "Setup publish failed ($LASTEXITCODE)" }

$setupBuilt = Join-Path $setupOut 'CoreVeyX.Setup.exe'
if (-not (Test-Path $setupBuilt)) { throw "Missing $setupBuilt" }

if (!$LocalPreview) {
    & (Join-Path $PSScriptRoot 'sign-release.ps1') -TargetDirectory $setupOut -SetupExecutablePath $setupBuilt -RequireTrusted
    $setupSig = Get-AuthenticodeSignature -LiteralPath $setupBuilt
    if ($setupSig.SignerCertificate.Subject -ne $sig.SignerCertificate.Subject) { throw "Installer publisher mismatch." }
}

$setupPrimary = Join-Path $outDir "CoreVeyX-Setup-$Version-win-x64.exe"
Copy-Item $setupBuilt $setupPrimary -Force

Write-Output '=== 4. Build Portable Edition ZIP ==='
Set-Content -Path (Join-Path $stage 'portable.mode') -Value "CoreVey X $Version Portable Mode" -Encoding UTF8
$portablePrimary = Join-Path $outDir "CoreVeyX-$Version-win-x64-portable.zip"
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $portablePrimary, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Output '=== 5. Generate SBOM, Licenses, Build Provenance & SHA256SUMS ==='
Copy-Item (Join-Path $root 'THIRD_PARTY_LICENSES.txt') (Join-Path $outDir 'THIRD_PARTY_LICENSES.txt') -Force

$nowUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
$sdkVer = (& $DotnetPath --version).Trim()
$sbomDest = Join-Path $outDir "SBOM-$Version.cdx.json"
$manifests += Join-Path $StageRoot 'CoreVeyX.Setup.deps.json'
$complete = Get-DistributionLibraries $manifests
Assert-InventoryPairs @($shipped.Keys | Where-Object { $shipped[$_].kind -ne 'project' }) @($complete.Keys | Where-Object { $complete[$_].kind -ne 'project' })
Write-DistributionBom $stage $manifests @($setupPrimary,$portablePrimary) $Version $sbomDest
Copy-Item -LiteralPath (Join-Path $stage 'THIRD_PARTY_NOTICES.md') -Destination $outDir
Copy-Item -LiteralPath (Join-Path $stage 'ThirdParty\review-inputs.sha256') -Destination $outDir

$setupSha = (Get-FileHash $setupPrimary -Algorithm SHA256).Hash.ToLowerInvariant()
$portableSha = (Get-FileHash $portablePrimary -Algorithm SHA256).Hash.ToLowerInvariant()

$prov = [ordered]@{
    product = 'CoreVey X'
    version = $Version
    tag = "v$Version"
    releaseType = if ($LocalPreview) { 'Local preview' } else { 'Signed candidate' }
    repository = 'https://github.com/arafatislam41/CoreVey-X'
    branch = (git -C $root branch --show-current)
    sourceCommit = $fullSha
    binaryBuildCommit = $fullSha
    builtAtUtc = $nowUtc
    sdk = $sdkVer
    runtimeIdentifier = 'win-x64'
    signingStatus = if ($LocalPreview) { 'Unpublished preview' } else { 'Trusted and timestamped' }
    offlineSdiDatabase = [ordered]@{
        revision = $metadata.IndexVersion
        indexFileCount = $binCount
        canonicalPath = 'Data/SdiIndexes/'
        bundledInInstaller = $true
        bundledInPortable = $true
    }
    bundled7Zip = [ordered]@{
        path = 'tools/7zip/7zr.exe'
        version = '26.04'
        license = 'Public Domain'
        sha256 = $sevenZHash
    }
    artifacts = @(
        [ordered]@{ name = (Split-Path $setupPrimary -Leaf); bytes = (Get-Item $setupPrimary).Length; sha256 = $setupSha },
        [ordered]@{ name = (Split-Path $portablePrimary -Leaf); bytes = (Get-Item $portablePrimary).Length; sha256 = $portableSha }
    )
}
$prov | ConvertTo-Json -Depth 10 | Set-Content -Path (Join-Path $outDir 'BUILD_PROVENANCE.json') -Encoding UTF8

$manifestName = "update-manifest-$Version.sig.json"
if (!$LocalPreview) {
    # The offline signer receives a JSON request and returns the application's signed envelope.
    # No private manifest key is read by this script. Check its output against the compiled pin.
    $baseUrl = "https://github.com/arafatislam41/CoreVey-X/releases/download/v$Version"
    function New-ReleaseDescriptor([string]$Path, [string]$Kind) {
        $file = Get-Item -LiteralPath $Path
        [ordered]@{ FileName=$file.Name; PackageKind=$Kind; SizeBytes=$file.Length
            DownloadUrl="$baseUrl/$($file.Name)"; Architecture='win-x64'
            Sha256=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
            ExpectedPublisherSubject=$policy.ExpectedAuthenticodePublisherSubject }
    }
    $request = [ordered]@{
        SchemaVersion=1; ProductName='CoreVey X'; Version=$Version; Architecture='win-x64'
        Channel=if ($Version.Contains('-')) { 1 } else { 0 }
        PublishedAtUtc=$nowUtc; ReleaseUrl="https://github.com/arafatislam41/CoreVey-X/releases/tag/v$Version"
        InstallerAsset=New-ReleaseDescriptor $setupPrimary 'installer'
        PortableAsset=New-ReleaseDescriptor $portablePrimary 'portable'
    }
    $requestFile = Join-Path $StageRoot 'manifest-request.json'
    $request | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $requestFile -Encoding utf8NoBOM -NoNewline
    $envelope = Join-Path $outDir $manifestName
    & $ManifestSigner $requestFile $envelope
    if (!$? -or !(Test-Path -LiteralPath $envelope)) { throw 'Manifest signing failed.' }
    $result = [CoreVeyX.Core.Updates.UpdateManifestVerifier]::VerifySignedEnvelope(
        [IO.File]::ReadAllText($envelope), [CoreVeyX.Core.Updates.SemanticVersion]::Parse('1.4.1-beta'),
        [CoreVeyX.Core.Updates.UpdateChannel]::Beta, $policy)
    if (!$result.IsValid -or $result.Manifest.ProductName -cne $request.ProductName -or
        $result.Manifest.Version -cne $Version -or [int]$result.Manifest.Channel -ne $request.Channel) {
        throw "Signed manifest failed release verification. $($result.Reason)"
    }
    foreach ($artifact in $prov.artifacts) {
        if ((Get-FileHash -LiteralPath (Join-Path $outDir $artifact.name)).Hash -ne $artifact.sha256) {
            throw "Changed package bytes after signing for $($artifact.name)"
        }
    }
    foreach ($kind in 'InstallerAsset','PortableAsset') {
        $asset = $result.Manifest.$kind
        foreach ($field in 'FileName','DownloadUrl','SizeBytes','Sha256','ExpectedPublisherSubject') {
            if ($asset.$field -cne ($request[$kind][$field])) { throw "Signed $kind mismatch in $field" }
        }
    }
}

$notes = Join-Path $root "docs/releases/v$Version.md"
if (Test-Path -LiteralPath $notes -PathType Leaf) {
    Copy-Item -LiteralPath $notes -Destination (Join-Path $outDir "RELEASE_NOTES_v$Version.md")
}
$filesToHash = @(
    $manifestName,
    "CoreVeyX-Setup-$Version-win-x64.exe",
    "CoreVeyX-$Version-win-x64-portable.zip",
    "SBOM-$Version.cdx.json",
    "RELEASE_NOTES_v$Version.md",
    'THIRD_PARTY_LICENSES.txt',
    'THIRD_PARTY_NOTICES.md',
    'review-inputs.sha256',
    'BUILD_PROVENANCE.json',
    'MIGRATION_GUIDE.md'
)
$lines = foreach ($f in $filesToHash) {
    $fp = Join-Path $outDir $f
    if (Test-Path -LiteralPath $fp) {
        $h = (Get-FileHash $fp -Algorithm SHA256).Hash.ToLowerInvariant()
        "$h  $f"
    }
}
$lines | Set-Content -Path (Join-Path $outDir "SHA256SUMS-$Version.txt") -Encoding UTF8

Write-Output "=== Candidate artifacts in $outDir. No release published. ==="
Get-ChildItem $outDir | Select-Object Name, Length | Format-Table -AutoSize
Write-Output '=== SHA256SUMS ==='
Get-Content (Join-Path $outDir "SHA256SUMS-$Version.txt")
