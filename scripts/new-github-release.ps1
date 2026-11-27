#Requires -Version 7.4

<#
.SYNOPSIS
Builds self-contained Windows and Linux x64 release archives with the .NET 10 SDK.
.PARAMETER CreateDraft
Uploads both archives and their checksums to a GitHub release draft for an existing tag.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v\d+\.\d+\.\d+(?:-[a-zA-Z0-9]+(?:[.-][a-zA-Z0-9]+)*)?$')]
    [string] $Tag,

    [ValidatePattern('^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$')]
    [string] $Repository = 'mgefvert/mydeploy',

    [switch] $CreateDraft,
    [switch] $NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Formats.Tar
$repoRoot = Split-Path -Parent $PSScriptRoot

if ($CreateDraft) {
    if (!(Get-Command gh -ErrorAction SilentlyContinue)) {
        throw 'Install the GitHub CLI and sign in with gh auth login before creating a draft.'
    }

    $changes = & git -C $repoRoot status --porcelain --ignore-submodules=none
    if ($LASTEXITCODE -ne 0 -or $changes) {
        throw 'Check out a clean working tree, including submodules, before creating a draft.'
    }
    $head = & git -C $repoRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the checkout commit.' }

    $ref = "refs/tags/$Tag"
    $remote = & git -C $repoRoot ls-remote --exit-code "https://github.com/$Repository.git" $ref "$ref^{}"
    if ($LASTEXITCODE -ne 0) {
        throw "Could not find $Tag in $Repository. Push the release tag before creating the draft."
    }
    # Annotated tags have a separate peeled ref that identifies the tagged commit.
    $tab = [char]9
    $tagRef = $remote | Where-Object { $_.EndsWith("$tab$ref^{}") } | Select-Object -First 1
    if (!$tagRef) { $tagRef = $remote | Where-Object { $_.EndsWith("$tab$ref") } | Select-Object -First 1 }
    if (!$tagRef -or ($tagRef -split '\s+')[0] -ne $head) {
        throw "Check out the commit tagged $Tag in $Repository before creating the draft."
    }
}

$version = $Tag.Substring(1)
$output = Join-Path $repoRoot "mydeploy/obj/release/$Tag"
$outputDirectory = New-Item -Path $output -ItemType Directory -Force
$stagingName = 'stage-' + [Guid]::NewGuid().ToString('N')
$staging = New-Item -Path (Join-Path $outputDirectory.FullName $stagingName) -ItemType Directory
$targets = @(
    @{ Runtime = 'win-x64'; Executable = 'mydeploy.exe'; Extension = 'zip' }
    @{ Runtime = 'linux-x64'; Executable = 'mydeploy'; Extension = 'tar.gz' }
)
$assets = foreach ($target in $targets) {
    $archiveName = "mydeploy-$Tag-$($target.Runtime).$($target.Extension)"
    $archiveName
    "$archiveName.sha256"
}
try {
    foreach ($target in $targets) {
        $publish = Join-Path $staging.FullName $target.Runtime
        $arguments = @('publish', (Join-Path $repoRoot 'mydeploy/mydeploy.csproj'), '--configuration', 'Release',
            '--runtime', $target.Runtime, '--self-contained', '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true', "-p:Version=$version", '--output', $publish)
        if ($NoRestore) { $arguments += '--no-restore' }
        & dotnet @arguments
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($target.Runtime)." }

        $files = @(
            (Join-Path $publish $target.Executable)
            (Join-Path $repoRoot 'README.md')
            (Join-Path $repoRoot 'LICENSE')
        )
        $archiveName = "mydeploy-$Tag-$($target.Runtime).$($target.Extension)"
        $archive = Join-Path $staging.FullName $archiveName
        if ($target.Extension -eq 'zip') {
            Compress-Archive -LiteralPath $files -DestinationPath $archive
        }
        else {
            # Set the executable bit in the tar header even when packaging on Windows.
            $archiveStream = [IO.File]::Create($archive)
            try {
                $gzip = [IO.Compression.GZipStream]::new($archiveStream, [IO.Compression.CompressionLevel]::Optimal, $true)
                try {
                    $tar = [System.Formats.Tar.TarWriter]::new($gzip, $true)
                    try {
                        foreach ($file in $files) {
                            $name = Split-Path -Leaf $file
                            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $name)
                            $entry.Mode = [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead'
                            if ($name -eq $target.Executable) {
                                $entry.Mode = $entry.Mode -bor [IO.UnixFileMode]'UserExecute, GroupExecute, OtherExecute'
                            }
                            $source = [IO.File]::OpenRead($file)
                            try {
                                $entry.DataStream = $source
                                $tar.WriteEntry($entry)
                            }
                            finally { $source.Dispose() }
                        }
                    }
                    finally { $tar.Dispose() }
                }
                finally { $gzip.Dispose() }
            }
            finally { $archiveStream.Dispose() }
        }

        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText("$archive.sha256", "$hash  $archiveName`n", [Text.Encoding]::ASCII)
    }

    $releasePaths = foreach ($asset in $assets) {
        $destination = Join-Path $outputDirectory.FullName $asset
        Move-Item -LiteralPath (Join-Path $staging.FullName $asset) -Destination $destination -Force
        Write-Host "Release asset: $destination"
        $destination
    }
}
finally {
    if ($staging.Exists -and $staging.Name -eq $stagingName -and $staging.Parent.FullName -eq $outputDirectory.FullName) {
        Remove-Item -LiteralPath $staging.FullName -Recurse -Force
    }
}

if ($CreateDraft) {
    $arguments = @('release', 'create', $Tag, '--repo', $Repository, '--verify-tag',
        '--draft', '--generate-notes', '--title', "mydeploy $Tag") + $releasePaths
    if ($version.Contains('-')) { $arguments += '--prerelease' }
    & gh @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the GitHub release draft.' }
}
