#Requires -Version 7.0
# Run with PowerShell 7 (pwsh). Windows PowerShell 5.1 lacks the JSON and UTF-8 options used here.
[CmdletBinding()]
param([string]$Results = (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))))

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DistributionInventory.ps1')
$root = Split-Path -Parent $PSScriptRoot
$fixture = [IO.Directory]::CreateDirectory((Join-Path $Results ('inventory-' + [guid]::NewGuid().ToString('N')))).FullName
$stage = [IO.Directory]::CreateDirectory((Join-Path $fixture 'payload')).FullName
$cache = Join-Path $fixture 'packages'
$review = [IO.Directory]::CreateDirectory((Join-Path $fixture 'review')).FullName
function Assert-InventoryRejected([scriptblock]$Action, [string]$Message) {
    try { & $Action } catch { if ($_.Exception.Message -match $Message) { return }; throw }
    throw "Expected rejection for $Message"
}
$expected = @('SharpCompress/0.50.12','MonoTorrent/3.0.2','Mono.Nat/3.0.0','ReusableTasks/4.0.0',
    'runtimepack.Example/10.0.15','CoreVeyX/1.5.0','CoreVeyX.Worker/1.5.0','CoreVeyX.Updater/1.5.0','CoreVeyX.Setup/1.5.0')
$manifests = foreach ($pair in $expected) {
    $id, $version = $pair.Split('/')
    $kind = if ($id -like 'CoreVeyX*') { 'project' } elseif ($id -like 'runtimepack.*') { 'runtimepack' } else { 'package' }
    $folder = if ($id -like '*.Setup' -or $id -like '*.Updater') { $fixture } else { $stage }
    $path = Join-Path $folder "$id.deps.json"
    @{libraries=@{$pair=@{type=$kind}}} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    if ($kind -ne 'project') {
        $id = $id -replace '^runtimepack\.',''
        $dir = [IO.Directory]::CreateDirectory((Join-Path $cache "$id\$version")).FullName
        "<package><metadata><id>$id</id><version>$version</version><license type='file'>LICENSE.txt</license></metadata></package>" |
            Set-Content -LiteralPath (Join-Path $dir "$id.nuspec")
        'Synthetic text' | Set-Content -LiteralPath (Join-Path $dir 'LICENSE.txt')
    }
    $path
}
$files = @('Assets/Fonts/OFL.txt','tools/7zip/7zr.exe','tools/7zip/LICENSE.txt','tools/smartmontools/smartctl.exe',
    'tools/smartmontools/COPYING.txt','tools/smartmontools/SOURCE_OFFER.txt','Data/SdiIndexes/index_manifest.json',
    'Data/SdiIndexes/SDI_Update.torrent','Data/SdiIndexes/DP_Test.bin','sqlite.dll')
foreach ($file in $files) {
    $path = Join-Path $stage $file
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $path))
    'Inert fixture' | Set-Content -LiteralPath $path
}
$setup = Join-Path $fixture 'setup.exe'
'Inert fixture' | Set-Content -LiteralPath $setup
$libs = Get-DistributionLibraries $manifests
$bomPath = Join-Path $fixture 'test.cdx.json'
Write-DistributionBom $stage $manifests @($setup) 'test' $bomPath
$bom = Get-Content -LiteralPath $bomPath -Raw | ConvertFrom-Json
$pairs = @($bom.components | Where-Object type -eq library | ForEach-Object { "$($_.name)/$($_.version)" })
Assert-InventoryPairs $expected $pairs
Assert-InventoryRejected { Assert-InventoryPairs $expected ($pairs -notmatch 'Mono.Nat') } 'missing'
Assert-InventoryRejected { Assert-InventoryPairs $expected ($pairs -replace '0\.50\.12','0.42.0') } 'missing'
foreach ($file in $files + 'release/setup.exe') {
    $found = $bom.components | Where-Object name -eq $file
    $actual = if ($file -like 'release/*') { $setup } else { Join-Path $stage $file }
    if ($found.hashes[0].content -ne (Get-FileHash -LiteralPath $actual).Hash) { throw "Missing or stale file hash $file" }
}
[pscustomobject]@{testName='DistributionInventory.F30_ExactManifestPairsAndFileHashes'; outcome='Passed'}

'Test review only' | Set-Content -LiteralPath (Join-Path $review 'fixture.txt')
Write-DistributionNotices $stage $root $libs 'test' $review -LocalPreview -Cache $cache
$inventory = Get-Content -LiteralPath (Join-Path $stage 'ThirdParty\inventory.json') -Raw | ConvertFrom-Json
Assert-InventoryPairs ($expected -notlike 'CoreVeyX*') $inventory.identity
Assert-PackageNoticeCoverage $stage @('BlackSharp.Core','DiskInfoToolkit','HidSharp','RAMSPDToolkit-NDD',
    'SharpGen.Runtime','SharpGen.Runtime.COM','SQLitePCLRaw.bundle_e_sqlite3','SQLitePCLRaw.core',
    'SQLitePCLRaw.lib.e_sqlite3','SQLitePCLRaw.provider.e_sqlite3')
# An ID in prose, in another column or as a prefix of a different package does not cover the table.
$noticeFixture = [IO.Directory]::CreateDirectory((Join-Path $fixture 'notices')).FullName
@('Example','## 1. Dependencies','| Example.Core | Example |','## 2. Other','| Example |') |
    Set-Content -LiteralPath (Join-Path $noticeFixture 'THIRD_PARTY_NOTICES.md')
'Example' | Set-Content -LiteralPath (Join-Path $noticeFixture 'THIRD_PARTY_LICENSES.txt')
Assert-InventoryRejected { Assert-PackageNoticeCoverage $noticeFixture @('Example') } 'Missing package in THIRD_PARTY_NOTICES'
Assert-InventoryRejected { Assert-PackageNoticeCoverage $noticeFixture @('Example.Core') } 'Missing package in THIRD_PARTY_LICENSES'
[pscustomobject]@{testName='DistributionInventory.F31_ExactPackageIdsInBothNoticeFiles'; outcome='Passed'}
$inputFile = Join-Path $stage 'ThirdParty\review-inputs.sha256'
if (!(Select-String -LiteralPath $inputFile -SimpleMatch 'Assets/Fonts/OFL.txt' -Quiet)) {
    throw 'The local font license must be included in the reviewed inputs.'
}
$approval = @{reviewer='synthetic'; sha256=(Get-FileHash -LiteralPath $inputFile).Hash
    approved=@{NuGet=$true; MPL=$true; smartmontools=$true; '7zr'=$true; SDI=$false}}
$approvalPath = Join-Path $review 'review.json'
$approval | ConvertTo-Json | Set-Content -LiteralPath $approvalPath
Assert-InventoryRejected { Write-DistributionNotices $stage $root $libs 'test' $review -Cache $cache } 'Missing human review'
$approval.approved.SDI = $true
$approval | ConvertTo-Json | Set-Content -LiteralPath $approvalPath
Write-DistributionNotices $stage $root $libs 'test' $review -Cache $cache
'changed' | Set-Content -LiteralPath (Join-Path $stage 'Data\SdiIndexes\DP_Test.bin')
Assert-InventoryRejected { Write-DistributionNotices $stage $root $libs 'test' $review -Cache $cache } 'stale'
Assert-InventoryRejected { Write-DistributionNotices $stage $root $libs 'test' $review -Cache $fixture } 'Missing NuGet metadata'
[pscustomobject]@{testName='DistributionInventory.F31_NoticeCoverageAndReviewBinding'; outcome='Passed'}
