<#
Runs a private PostgreSQL 17 for development. Nothing is installed as a service.
  scripts\dev-db.ps1 start   Downloads and sets it up on first use, then starts it.
  scripts\dev-db.ps1 stop
Files live in %LOCALAPPDATA%\AdaStok-dev. Passwords are random and stay on this PC.
#>
param([Parameter(Mandatory)][ValidateSet('start', 'stop')][string]$Action)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'AdaStok-dev'
$bin = Join-Path $root 'postgresql-17\pgsql\bin'
$data = Join-Path $root 'data-17'
$port = 54317
$repo = Split-Path $PSScriptRoot

function Assert-Exit([string]$Step) { if ($LASTEXITCODE -ne 0) { throw "$Step failed with exit code $LASTEXITCODE" } }
function New-Password {
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

if ($Action -eq 'stop') {
    & "$bin\pg_ctl.exe" -D $data -m fast -w stop
    Assert-Exit 'Stopping PostgreSQL'
    return
}

if (-not (Test-Path "$bin\postgres.exe")) {
    $zip = Join-Path $root 'postgresql-17.zip'
    New-Item -ItemType Directory -Force (Join-Path $root 'postgresql-17') | Out-Null
    Write-Output 'Downloading PostgreSQL 17 (about 340 MB)...'
    & curl.exe -fsSL -o $zip 'https://get.enterprisedb.com/postgresql/postgresql-17.11-1-windows-x64-binaries.zip'
    Assert-Exit 'Download'
    & "$env:SystemRoot\System32\tar.exe" -xf $zip -C (Join-Path $root 'postgresql-17') pgsql/bin pgsql/lib pgsql/share
    Assert-Exit 'Unpacking'
    Remove-Item $zip
}

$first = -not (Test-Path (Join-Path $data 'PG_VERSION'))
if ($first) {
    $admin = New-Password
    $passwordFile = Join-Path $root 'initdb-password.tmp'
    [IO.File]::WriteAllText($passwordFile, $admin)
    try {
        & "$bin\initdb.exe" -D $data -U postgres -E UTF8 --locale-provider=builtin --builtin-locale=C.UTF-8 --locale=C --auth=scram-sha-256 --pwfile=$passwordFile | Out-Null
        Assert-Exit 'Creating the database files'
    } finally { Remove-Item $passwordFile }
    Add-Content (Join-Path $data 'postgresql.conf') "`nlisten_addresses = 'localhost'`nport = $port`nshared_buffers = 64MB`nmax_connections = 60"
}

& "$bin\pg_ctl.exe" -D $data status | Out-Null
if ($LASTEXITCODE -ne 0) {
    # Its own hidden window keeps the server alive after this script ends. Do not add -Wait: it also waits for the server.
    Start-Process "$bin\pg_ctl.exe" -ArgumentList "-D `"$data`" -l `"$root\postgresql.log`" start" -WindowStyle Hidden
    for ($i = 0; $i -lt 40; $i++) {
        & "$bin\pg_isready.exe" -q -h localhost -p $port
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
}
& "$bin\pg_isready.exe" -h localhost -p $port
Assert-Exit 'Starting PostgreSQL'

if ($first) {
    $owner = New-Password
    $app = New-Password
    $env:PGPASSWORD = $admin
    try {
        & "$bin\psql.exe" -q -h localhost -p $port -U postgres -v "owner_password=$owner" -v "app_password=$app" -f (Join-Path $repo 'deploy\roles.sql')
        Assert-Exit 'Creating the database roles'
    } finally { Remove-Item Env:PGPASSWORD }
    $server = "Host=localhost;Port=$port"
    [IO.File]::WriteAllText((Join-Path $root 'test-admin-connection.txt'), "$server;Database=postgres;Username=postgres;Password=$admin")
    $web = Join-Path $repo 'src\AdaStok.Web'
    & dotnet user-secrets set 'ConnectionStrings:App' "$server;Database=adastok;Username=adastok_app;Password=$app" --project $web | Out-Null
    Assert-Exit 'Saving the app connection'
    & dotnet user-secrets set 'ConnectionStrings:Owner' "$server;Database=adastok;Username=adastok_owner;Password=$owner" --project $web | Out-Null
    Assert-Exit 'Saving the owner connection'
}
Write-Output "PostgreSQL is ready on localhost:$port"
