[CmdletBinding()]
param(
    [string[]] $Images = @('mysql:8.0', 'mysql:8.4', 'mysql:9.7', 'mysql:latest',
                          'mariadb:10.11', 'mariadb:11.4', 'mariadb:11.8'),
    [string] $Configuration = 'Debug',
    [string[]] $ServerArguments = @(),
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$solution = Join-Path (Split-Path -Parent $PSScriptRoot) 'mydeploy.slnx'
$variables = @('MYDEPLOY_TEST_CONTAINER', 'MYDEPLOY_TEST_PORT', 'MYDEPLOY_TEST_PASSWORD', 'MYSQL_CLIENT')
$previous = @{}
foreach ($variable in $variables) {
    $previous[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process')
}

function Get-ServerVersion($container, $client, $password) {
    $ErrorActionPreference = 'SilentlyContinue'
    $arguments = @('exec', '--env', "MYSQL_PWD=$password", $container, $client, '--no-defaults',
                   '--protocol=TCP', '--host=127.0.0.1', '--user=root', '--batch', '--skip-column-names', '--execute', 'SELECT VERSION()')
    & docker @arguments 2>$null
}

$os = & docker info --format '{{.OSType}}'
if ($LASTEXITCODE -ne 0 -or $os -ne 'linux') {
    throw 'The database matrix requires a running Docker engine in Linux container mode.'
}

$buildFlags = @()
if ($NoRestore) { $buildFlags += '--no-restore' }
& dotnet build $solution --configuration $Configuration @buildFlags
if ($LASTEXITCODE -ne 0) { throw 'Could not build the test suite.' }

$results = foreach ($image in $Images) {
    Write-Host "Testing $image"
    $container = $null
    $version = ''
    $status = 'Failed'
    try {
        $tag = [Guid]::NewGuid().ToString('N')
        $password = [Guid]::NewGuid().ToString('N')
        $isMariaDb = $image -match '(^|/)mariadb:'
        $prefix = if ($isMariaDb) { 'MARIADB' } else { 'MYSQL' }
        $client = if ($isMariaDb) { 'mariadb' } else { 'mysql' }
        $pull = if ($image -match ':latest$') { 'always' } else { 'missing' }
        $arguments = @('create', '--pull', $pull, '--name', "mydeploy-test-$tag", '--publish', '127.0.0.1::3306',
                       '--env', "$($prefix)_ROOT_PASSWORD=$password", '--env', "$($prefix)_ROOT_HOST=%", $image) + $ServerArguments
        $container = & docker @arguments
        if ($LASTEXITCODE -ne 0 -or !$container) { throw "Could not create the container for $image." }

        & docker start $container | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not start the container for $image." }
        $endpoint = & docker port $container 3306/tcp
        if ($LASTEXITCODE -ne 0 -or $endpoint -notmatch '^127\.0\.0\.1:(\d+)$') {
            throw "Could not resolve the container's loopback port."
        }
        $port = $Matches[1]

        $deadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            $version = Get-ServerVersion $container $client $password
            if ($version) { break }
            Start-Sleep -Seconds 1
        } while ($deadline.Elapsed.TotalSeconds -lt 120)
        if (!$version) {
            & docker logs --tail 50 $container | Out-Host
            throw "Database initialization did not complete for $image."
        }

        $env:MYDEPLOY_TEST_CONTAINER = $container
        $env:MYDEPLOY_TEST_PORT = $port
        $env:MYDEPLOY_TEST_PASSWORD = $password
        $env:MYSQL_CLIENT = $client
        Write-Host "Server version $version"
        & dotnet test $solution --configuration $Configuration --no-build --no-restore | Out-Host
        if ($LASTEXITCODE -eq 0) { $status = 'Passed' }
    }
    catch {
        Write-Warning $_.Exception.Message
    }
    finally {
        foreach ($variable in $variables) {
            [Environment]::SetEnvironmentVariable($variable, $previous[$variable], 'Process')
        }
        if ($container) {
            & docker rm --force --volumes $container | Out-Null
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Could not remove test container $container."
                $status = 'Failed (cleanup)'
            }
        }
    }
    [pscustomobject]@{ Image = $image; Version = $version; Result = $status }
}

$results | Format-Table -AutoSize
if ($results | Where-Object Result -ne 'Passed') { exit 1 }
