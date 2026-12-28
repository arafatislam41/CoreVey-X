#Requires -Version 7.0
# Run with PowerShell 7 (pwsh). Windows PowerShell 5.1 lacks the JSON and UTF-8 options used here.
# Offline helpers. Only inspect manifests, package metadata, notices and file hashes.
function Get-DistributionLibraries([string[]]$Manifests) {
    $libraries = @{}
    foreach ($file in $Manifests) {
        $deps = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable
        if (!$deps.libraries.Count) { throw "Missing dependency inventory in $file" }
        foreach ($pair in $deps.libraries.Keys) {
            if ($pair -notmatch '^[\w.-]+/[\w.+-]+$') { throw "Invalid library name/version $pair" }
            $name, $version = $pair -split '/', 2
            $kind = $deps.libraries[$pair].type
            if ($kind -notin 'project','package','runtimepack') { throw "Unknown component type for $pair" }
            if ($libraries.ContainsKey($pair)) {
                if ($libraries[$pair].kind -ne $kind) { throw "Conflicting dependency $pair" }
                continue
            }
            $libraries[$pair] = @{name=$name; version=$version; kind=$kind}
        }
    }
    if (!$libraries.Count) { throw 'No published dependencies were found.' }
    return $libraries
}

function Assert-InventoryPairs([string[]]$Expected, [string[]]$Actual) {
    if (!$Expected.Count -or !$Actual.Count -or (Compare-Object $Expected $Actual -CaseSensitive)) {
        throw 'Inventory missing or contains unexpected component name/version pairs.'
    }
}

function Assert-PackageNoticeCoverage([string]$Directory, [string[]]$PackageIds) {
    # Compare full IDs, so a row for Foo.Core cannot cover a missing Foo package.
    $notices = Get-Content -LiteralPath (Join-Path $Directory 'THIRD_PARTY_NOTICES.md') -Raw
    $section = [regex]::Match($notices, '(?ms)^## 1\. .*?(?=^## |\z)').Value
    $components = [regex]::Matches($section, '(?m)^\|([^|\r\n]+)\|') |
        ForEach-Object { $_.Groups[1].Value }
    $licenses = Get-Content -LiteralPath (Join-Path $Directory 'THIRD_PARTY_LICENSES.txt') -Raw
    $idPattern = '[\w-]+(?:\.[\w-]+)*'
    $summaryIds = [regex]::Matches(($components -join ' '), $idPattern).Value
    $licenseIds = [regex]::Matches($licenses, $idPattern).Value
    foreach ($id in $PackageIds) {
        if ($id -notin $summaryIds) { throw "Missing package in THIRD_PARTY_NOTICES.md table: $id" }
        if ($id -notin $licenseIds) { throw "Missing package in THIRD_PARTY_LICENSES.txt: $id" }
    }
}

function Write-DistributionNotices($Stage, $Root, $Libraries, $Version, $ReviewDirectory, [switch]$LocalPreview,
                                   $Cache = $env:NUGET_PACKAGES) {
    if (!$Cache) { $Cache = Join-Path $HOME '.nuget\packages' }
    $directory = [IO.Directory]::CreateDirectory((Join-Path $Stage 'ThirdParty')).FullName
    foreach ($file in 'THIRD_PARTY_LICENSES.txt','THIRD_PARTY_NOTICES.md') {
        Copy-Item -LiteralPath (Join-Path $Root $file) -Destination $Stage -Force
    }
    $packageIds = @($Libraries.Values | Where-Object { $_.kind -eq 'package' } | ForEach-Object { $_.name })
    Assert-PackageNoticeCoverage $Stage $packageIds
    $records = foreach ($pair in ($Libraries.Keys | Sort-Object)) {
        $component = $Libraries[$pair]
        if ($component.kind -eq 'project') { continue }
        $id = $component.name -replace '^runtimepack\.',''
        $path = Join-Path $Cache "$id\$($component.version)"
        $spec = Join-Path $path "$id.nuspec"
        if (!(Test-Path -LiteralPath $spec -PathType Leaf)) { throw "Missing NuGet metadata for $pair" }
        $metadata = ([xml](Get-Content -LiteralPath $spec -Raw)).package.metadata
        if ($metadata.id -ne $id -or $metadata.version -ne $component.version) { throw "Mismatched metadata for $pair" }
        $folder = [IO.Directory]::CreateDirectory((Join-Path $directory "$id-$($component.version)")).FullName
        Copy-Item -LiteralPath $spec -Destination $folder
        $texts = @(Get-ChildItem -LiteralPath $path -File | Where-Object Name -Match 'license|copying|notice|copyright')
        foreach ($text in $texts) { Copy-Item -LiteralPath $text.FullName -Destination $folder }
        if ($metadata.license.type -eq 'file' -and $metadata.license.InnerText -notin $texts.Name) {
            throw "Missing declared license file for $pair"
        }
        [ordered]@{ identity=$pair; author=$metadata.authors; copyright=$metadata.copyright
            license=$metadata.license.InnerText; licenseUrl=$metadata.licenseUrl
            notices=@($texts.Name); source="https://www.nuget.org/packages/$id/$($component.version)"
            repository=$metadata.repository.url; commit=$metadata.repository.commit }
    }
    $expected = @($Libraries.Keys | Where-Object { $Libraries[$_].kind -ne 'project' })
    $inventory = Join-Path $directory 'inventory.json'
    ConvertTo-Json -InputObject @($records) -Depth 6 | Set-Content -LiteralPath $inventory -Encoding utf8NoBOM
    Assert-InventoryPairs $expected @((Get-Content -LiteralPath $inventory -Raw | ConvertFrom-Json).identity)
    foreach ($file in 'Assets\Fonts\OFL.txt','tools\smartmontools\COPYING.txt','tools\smartmontools\SOURCE_OFFER.txt','tools\7zip\LICENSE.txt',
                      'tools\smartmontools\smartctl.exe','tools\7zip\7zr.exe','Data\SdiIndexes\index_manifest.json','Data\SdiIndexes\SDI_Update.torrent') {
        if (!(Test-Path -LiteralPath (Join-Path $Stage $file) -PathType Leaf)) { throw "Missing distribution evidence $file" }
    }
    # Bind the review to exact data, tools, attribution files and supplementary notices, independently of signing timestamps.
    if ($ReviewDirectory) {
        foreach ($file in Get-ChildItem -LiteralPath $ReviewDirectory -Filter '*.txt' -File) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $directory "review-$($file.Name)")
        }
    }
    $evidence = Join-Path $directory 'review-inputs.sha256'
    $inputs = foreach ($file in Get-ChildItem -LiteralPath $Stage -File -Recurse | Sort-Object FullName) {
        $rel = [IO.Path]::GetRelativePath($Stage,$file.FullName).Replace('\','/')
        if ($file.FullName -ne $evidence -and $rel -match '^(Assets/Fonts/|ThirdParty/|tools/|Data/SdiIndexes/|THIRD_PARTY_)') {
            "$( (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash )  $rel"
        }
    }
    @("CoreVey X $Version") + $inputs | Set-Content -LiteralPath $evidence -Encoding utf8NoBOM
    if (!$LocalPreview) {
        if (!$ReviewDirectory) { throw 'Missing distribution review directory.' }
        $review = Get-Content -LiteralPath (Join-Path $ReviewDirectory 'review.json') -Raw | ConvertFrom-Json
        if ([string]::IsNullOrWhiteSpace($review.reviewer) -or $review.sha256 -ne (Get-FileHash -LiteralPath $evidence).Hash) {
            throw 'Distribution review missing or stale.'
        }
        foreach ($item in 'NuGet','MPL','smartmontools','7zr','SDI') {
            if ($review.approved.$item -isnot [bool] -or !$review.approved.$item) { throw "Missing human review for $item" }
        }
        if (!(Get-ChildItem -LiteralPath $directory -Filter 'review-*.txt' -File | Where-Object Length -gt 0)) {
            throw 'Reviewed supplementary license texts and source references required.'
        }
    }
}

function Write-DistributionBom($Stage, $Manifests, $Artifacts, $Version, $Destination) {
    $libs = Get-DistributionLibraries $Manifests
    $components = foreach ($pair in ($libs.Keys | Sort-Object)) {
        $lib = $libs[$pair]
        $item = [ordered]@{ type='library'; name=$lib.name; version=$lib.version; 'bom-ref'=$pair }
        if ($lib.kind -ne 'project') {
            $id = $lib.name -replace '^runtimepack\.',''
            $item.purl = "pkg:nuget/$id@$($lib.version)"
        }
        $item
    }
    $files = foreach ($file in Get-ChildItem -LiteralPath $Stage -File -Recurse) {
        @{name=[IO.Path]::GetRelativePath($Stage,$file.FullName).Replace('\','/'); path=$file.FullName}
    }
    foreach ($artifact in $Artifacts) {
        $files = @($files) + @{name="release/$([IO.Path]::GetFileName($artifact))"; path=$artifact}
    }
    $hashes = foreach ($file in $files | Sort-Object name) {
        $digest = (Get-FileHash -LiteralPath $file.path -Algorithm SHA256).Hash.ToLowerInvariant()
        [ordered]@{type='file'; name=$file.name; 'bom-ref'="file:$($file.name)"
            hashes=@(@{alg='SHA-256'; content=$digest})}
    }
    [ordered]@{
        bomFormat='CycloneDX'; specVersion='1.5'; version=1
        metadata=@{ timestamp=[DateTime]::UtcNow.ToString('o'); component=@{type='application'; name='CoreVey X'; version=$Version} }
        components=@($components) + @($hashes)
    } | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $Destination -Encoding utf8NoBOM
    $written = (Get-Content -LiteralPath $Destination -Raw | ConvertFrom-Json).components
    Assert-InventoryPairs @($libs.Keys) @($written | Where-Object type -eq library | ForEach-Object { "$($_.name)/$($_.version)" })
    Assert-InventoryPairs @($files.name) @($written | Where-Object type -eq file | ForEach-Object name)
}
