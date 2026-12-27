param(
    [Parameter(Mandatory)] [string] $ArtifactsPath,
    [Parameter(Mandatory)] [string] $PreviousZip,
    [Parameter(Mandatory)] [string] $CandidateZip
)
# PowerShell 7.6 and .NET 10. Read only data files from each archive, never extract executable code.
$ErrorActionPreference = 'Stop'
$dll = Join-Path $ArtifactsPath 'bin\CoreVeyX.Tests\release'
foreach ($name in 'SharpCompress','CoreVeyX.Core','CoreVeyX.Infrastructure','CoreVeyX.Updater') {
    [void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath "$dll\$name.dll").Path)
}
function Copy-PortableFixture([string] $Archive, [string] $Destination, [string] $Prefix) {
    $index = [IO.Directory]::CreateDirectory((Join-Path $Destination 'Data\SdiIndexes')).FullName
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -match '^Data[\\/]SdiIndexes[\\/](DP_[\w.-]+\.bin|index_manifest\.json|SDI_Update\.torrent)$') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $index $Matches[1]))
            }
        }
        foreach ($suffix in '.exe','.Worker.exe','.Updater.exe') {
            if (!$zip.GetEntry($Prefix + $suffix)) { throw "Missing $Prefix$suffix in fixture" }
            [IO.File]::WriteAllText((Join-Path $Destination ($Prefix + $suffix)), 'INERT TEXT PLACEHOLDER')
        }
    } finally { $zip.Dispose() }
}
$temp = [IO.Directory]::CreateTempSubdirectory('CoreVeyX-P1-portable-')
try {
    $old = $temp.CreateSubdirectory('old').FullName
    $stage = $temp.CreateSubdirectory('stage').FullName
    $backup = $temp.CreateSubdirectory('backup').FullName
    $previousId = [CoreVeyX.LegacyProfile]::Id
    Copy-PortableFixture $PreviousZip $old $previousId
    Copy-PortableFixture $CandidateZip $stage 'CoreVeyX'
    $preserve = @('portable.mode','data\settings.json','data\history.db','data\history.db-wal','data\SdiIndexes\local-notes.txt')
    foreach ($relative in $preserve) {
        [IO.File]::WriteAllText((Join-Path $old $relative), 'preserve')
        [IO.File]::WriteAllText((Join-Path $stage $relative), 'incoming')
    }
    $swap = [CoreVeyX.Updater.PortableUpdateApplier]::ApplyStagedPortableUpdate($old,$stage,$backup,$null,$null)
    if (!$swap.Succeeded) { throw $swap.Message }
    foreach ($relative in $preserve) {
        if ([IO.File]::ReadAllText((Join-Path $old $relative)) -ne 'preserve') { throw "Changed profile file $relative" }
    }
    foreach ($suffix in '.exe','.Worker.exe','.Updater.exe') {
        if ((Test-Path -LiteralPath "$old\$previousId$suffix") -or !(Test-Path -LiteralPath "$old\CoreVeyX$suffix")) {
            throw 'Incorrect launcher migration.'
        }
    }
    $provider = [CoreVeyX.Infrastructure.Drivers.SdiDriverIndexProvider]::new(
        "$($temp.FullName)\cache",$null,$null,$null,"$old\Data\SdiIndexes")
    $metadata = $provider.GetMetadataAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if (!$metadata.IsAvailable -or $metadata.EntryCount -ne 68 -or $provider.IsTorrentEngineInitialized) {
        throw 'Unexpected offline inventory after portable migration.'
    }
    Write-Output "Portable fixture passed. 5 profile files retained and 3 launchers migrated. $($metadata.StatusMessage)"
} finally {
    if (($temp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) -and
        $temp.Name.StartsWith('CoreVeyX-P1-portable-')) { $temp.Delete($true) }
}
