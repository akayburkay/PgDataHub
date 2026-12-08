param([string]$OutputPath = '.\publish\windows', [switch]$NoRestore)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$destination = [IO.Path]::GetFullPath($OutputPath)
if ((Test-Path -LiteralPath $destination) -and (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) { throw "Output folder must be empty: $destination" }
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$arguments = @('publish', (Join-Path $root 'PgDataHub.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $destination)
if ($NoRestore) { $arguments += '--no-restore' }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
$data = Join-Path $destination 'data'
New-Item -ItemType Directory -Path $data -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\iis\pgdatahub.ini') -Destination (Join-Path $data 'pgdatahub.ini')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'setup-common.ps1') -Destination $destination
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination $destination
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $destination
Write-Output "Windows Service package ready: $destination"
