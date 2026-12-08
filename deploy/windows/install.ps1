[CmdletBinding()]
param([string]$ServiceName, [int]$Port = 7444)
$ErrorActionPreference = 'Stop'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as Administrator.' }
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $windowsPowerShell)) { throw 'Windows PowerShell is required to install the service.' }
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    foreach ($entry in $PSBoundParameters.GetEnumerator()) { $arguments += @('-' + $entry.Key, [string]$entry.Value) }
    & $windowsPowerShell @arguments
    if ($LASTEXITCODE -ne 0) { throw "Service installation failed with exit code $LASTEXITCODE" }
    return
}
if ($Port -lt 1 -or $Port -gt 65535) { throw 'Invalid port.' }
. (Join-Path $PSScriptRoot 'setup-common.ps1')
$ServiceName = Read-Default 'Windows service name' $(if ($ServiceName) { $ServiceName } else { 'PgDataHub' })
if ($ServiceName -notmatch '^[A-Za-z0-9_-]+$') { throw 'Invalid service name.' }
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) { throw "Service already exists: $ServiceName" }
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port is in use: $Port" }
$destination = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
foreach ($required in @('PgDataHub.exe', 'data\pgdatahub.ini', 'setup-common.ps1')) {
    if (-not (Test-Path -LiteralPath (Join-Path $destination $required))) { throw "Incomplete Windows package: $required" }
}
$exe = Join-Path $destination 'PgDataHub.exe'
$address = Initialize-Data (Join-Path $destination 'data\pgdatahub.ini') $exe
$dnsName = $address.DnsName
$certificate = New-SelfSignedCertificate -DnsName $dnsName -CertStoreLocation 'Cert:\LocalMachine\My' -NotAfter (Get-Date).AddYears(2)
$binaryPath = '"' + $exe + '" --Service:Port=' + $Port + ' --Service:CertThumbprint=' + $certificate.Thumbprint
New-Service -Name $ServiceName -DisplayName $ServiceName -BinaryPathName $binaryPath -StartupType Automatic | Out-Null
Start-Service -Name $ServiceName
Write-Output "Admin panel: https://${dnsName}:$Port$($address.BasePath)/admin/"
Write-Output "Service folder: $destination"
Write-Output 'Sign in with the administrator password chosen during installation. The self-signed certificate may require a browser exception.'
