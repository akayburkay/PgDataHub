param(
    [string]$OutputPath = '.\publish\iis',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$destination = [System.IO.Path]::GetFullPath($OutputPath)

if ((Test-Path -LiteralPath $destination) -and
    (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) {
    throw "Output folder must be empty: $destination"
}

New-Item -ItemType Directory -Path $destination -Force | Out-Null
$publishArgs = @('publish', (Join-Path $projectRoot 'PgDataHub.csproj'), '-c', 'Release', '-p:UseAppHost=false', '-p:DebugType=None', '-o', $destination)
if ($NoRestore) { $publishArgs += '--no-restore' }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$dataPath = Join-Path $destination 'data'
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'pgdatahub.ini') -Destination (Join-Path $dataPath 'pgdatahub.ini')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'web.config') -Destination (Join-Path $destination 'web.config') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination (Join-Path $destination 'install.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $destination 'README.md')
Write-Output "IIS package ready: $destination"
