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
$archiveName = "mydeploy-$Tag-portable.zip"
$archive = Join-Path $outputDirectory.FullName $archiveName
$checksum = "$archive.sha256"
try {
    $arguments = @('publish', (Join-Path $repoRoot 'mydeploy/mydeploy.csproj'), '--configuration', 'Release',
        '--no-self-contained', '-p:UseAppHost=false', "-p:Version=$version", '--output', $staging.FullName)
    if ($NoRestore) { $arguments += '--no-restore' }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    foreach ($file in @('README.md', 'LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $repoRoot $file) -Destination $staging.FullName
    }
    Compress-Archive -Path (Join-Path $staging.FullName '*') -DestinationPath $archive -Force
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText($checksum, "$hash  $archiveName`n", [Text.Encoding]::ASCII)
    Write-Host "Release package: $archive"
    Write-Host "SHA-256: $checksum"
}
finally {
    if ($staging.Exists -and $staging.Name -eq $stagingName -and $staging.Parent.FullName -eq $outputDirectory.FullName) {
        Remove-Item -LiteralPath $staging.FullName -Recurse -Force
    }
}

if ($CreateDraft) {
    $arguments = @('release', 'create', $Tag, $archive, $checksum, '--repo', $Repository, '--verify-tag',
        '--draft', '--generate-notes', '--title', "mydeploy $Tag")
    if ($version.Contains('-')) { $arguments += '--prerelease' }
    & gh @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the GitHub release draft.' }
}
