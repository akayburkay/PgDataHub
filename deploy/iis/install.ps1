[CmdletBinding()]
param([string]$AppName, [string]$AppPoolName, [int]$Port = 7443)

$ErrorActionPreference = 'Stop'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as Administrator.' }
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $windowsPowerShell)) { throw 'Windows PowerShell is required to configure IIS.' }
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    foreach ($entry in $PSBoundParameters.GetEnumerator()) { $arguments += @('-' + $entry.Key, [string]$entry.Value) }
    & $windowsPowerShell @arguments
    if ($LASTEXITCODE -ne 0) { throw "IIS installation failed with exit code $LASTEXITCODE" }
    return
}
if ($Port -lt 1 -or $Port -gt 65535) { throw 'Invalid port.' }
function Read-Default([string]$Prompt, [string]$Default) {
    $answer = Read-Host "$Prompt [$Default]"
    if ([string]::IsNullOrWhiteSpace($answer)) { return $Default }
    return $answer.Trim()
}

function Reveal-SecureString([securestring]$Secret) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secret)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Set-IniValue([ref]$Lines, [string]$Section, [string]$Name, [string]$Value) {
    $current = ''
    for ($index = 0; $index -lt $Lines.Value.Length; $index++) {
        if ($Lines.Value[$index] -match '^\[(.+)\]$') { $current = $Matches[1] }
        elseif ($current -eq $Section -and $Lines.Value[$index] -match "^$([regex]::Escape($Name))=") {
            $Lines.Value[$index] = "$Name=$Value"
            return
        }
    }
    throw "Missing INI setting [$Section] $Name"
}

function Initialize-Data([string]$IniPath, [string]$AppExecutable, [switch]$IsDll) {
    $dbHost = Read-Default 'PostgreSQL host' 'localhost'
    $dbPortText = Read-Default 'PostgreSQL port' '5432'
    $dbName = Read-Default 'Database name' 'postgres'
    $dbUser = Read-Default 'Database user' 'postgres'
    $dbPassword = Reveal-SecureString (Read-Host 'Database password' -AsSecureString)
    $adminPassword = Reveal-SecureString (Read-Host 'Administrator password (at least 12 characters)' -AsSecureString)
    $confirmation = Reveal-SecureString (Read-Host 'Administrator password again' -AsSecureString)
    if ($adminPassword -cne $confirmation) { throw 'Administrator passwords do not match.' }
    if ($adminPassword.Length -lt 12 -or $adminPassword -match '[\r\n]') { throw 'Administrator password must be at least 12 characters on one line.' }
    $dbPort = 0
    if (-not [int]::TryParse($dbPortText, [ref]$dbPort) -or $dbPort -lt 1 -or $dbPort -gt 65535) { throw 'Database port must be between 1 and 65535.' }
    foreach ($value in @($dbHost, $dbName, $dbUser, $dbPassword)) {
        if ([string]::IsNullOrWhiteSpace($value) -or $value -match '[\r\n]' -or $value -ne $value.Trim()) {
            throw 'Database fields must be nonempty single-line values without outer spaces.'
        }
    }
    if ($IsDll) { $hash = $adminPassword | & dotnet $AppExecutable --hash-admin-password }
    else { $hash = $adminPassword | & $AppExecutable --hash-admin-password }
    if ($LASTEXITCODE -ne 0 -or $hash -cnotmatch '^[A-Za-z0-9+/=]+$') { throw 'Administrator password could not be hashed.' }
    $lines = [System.IO.File]::ReadAllLines($IniPath)
    Set-IniValue ([ref]$lines) 'database' 'host' $dbHost
    Set-IniValue ([ref]$lines) 'database' 'port' $dbPortText
    Set-IniValue ([ref]$lines) 'database' 'database' $dbName
    Set-IniValue ([ref]$lines) 'database' 'user' $dbUser
    Set-IniValue ([ref]$lines) 'database' 'password' $dbPassword
    Set-IniValue ([ref]$lines) 'server' 'basePath' ''
    if ($lines -contains '[admin]') { Set-IniValue ([ref]$lines) 'admin' 'passwordHash' $hash }
    else { $lines += '', '[admin]', "passwordHash=$hash" }
    [System.IO.File]::WriteAllLines($IniPath, $lines, [System.Text.UTF8Encoding]::new($false))
    return @{ DnsName = 'localhost'; BasePath = '' }
}
Import-Module WebAdministration -ErrorAction Stop
if (-not (Get-WebGlobalModule | Where-Object Name -eq 'AspNetCoreModuleV2')) { throw 'Install the .NET 10 ASP.NET Core Hosting Bundle.' }
if (-not ((& dotnet --list-runtimes) | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 10\.' })) { throw 'Install the .NET 10 ASP.NET Core Hosting Bundle.' }
$AppName = Read-Default 'IIS application name' $(if ($AppName) { $AppName } else { 'PgDataHub' })
$AppPoolName = Read-Default 'IIS application pool name' $(if ($AppPoolName) { $AppPoolName } else { $AppName })
if ($AppName -notmatch '^[A-Za-z0-9_-]+$') { throw 'Invalid application name.' }
if ($AppPoolName -notmatch '^[A-Za-z0-9_-]+$') { throw 'Invalid app pool name.' }
$parentSite = 'Default Web Site'
if (-not (Get-Website -Name $parentSite -ErrorAction SilentlyContinue)) { throw 'Default Web Site was not found.' }
if (Get-WebApplication -Site $parentSite -Name $AppName -ErrorAction SilentlyContinue) { throw "Application already exists under Default Web Site: $AppName" }
if (Test-Path -LiteralPath "IIS:\AppPools\$AppPoolName") { throw "App pool already exists: $AppPoolName" }
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port is in use: $Port" }
$destination = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
foreach ($required in @('PgDataHub.dll', 'web.config', 'data\pgdatahub.ini')) {
    if (-not (Test-Path -LiteralPath (Join-Path $destination $required))) { throw "Incomplete IIS package: $required" }
}
$address = Initialize-Data (Join-Path $destination 'data\pgdatahub.ini') (Join-Path $destination 'PgDataHub.dll') -IsDll
$dnsName = $address.DnsName
$certificate = New-SelfSignedCertificate -DnsName $dnsName -CertStoreLocation 'Cert:\LocalMachine\My' -NotAfter (Get-Date).AddYears(2)
New-WebAppPool -Name $AppPoolName | Out-Null
Set-ItemProperty -Path "IIS:\AppPools\$AppPoolName" -Name managedRuntimeVersion -Value ''
Set-ItemProperty -Path "IIS:\AppPools\$AppPoolName" -Name enable32BitAppOnWin64 -Value $false
$identity = [Security.Principal.NTAccount]::new("IIS AppPool\$AppPoolName")
$inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
foreach ($entry in @(@($destination, [Security.AccessControl.FileSystemRights]::ReadAndExecute), @((Join-Path $destination 'data'), [Security.AccessControl.FileSystemRights]::Modify))) {
    $acl = Get-Acl -LiteralPath $entry[0]
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity, $entry[1], $inherit, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $entry[0] -AclObject $acl
}
New-WebApplication -Site $parentSite -Name $AppName -PhysicalPath $destination -ApplicationPool $AppPoolName | Out-Null
New-WebBinding -Name $parentSite -IPAddress '127.0.0.1' -Port $Port -Protocol https -HostHeader $dnsName | Out-Null
$binding = Get-WebBinding -Name $parentSite -Protocol https -Port $Port -IPAddress '127.0.0.1' -HostHeader $dnsName
$binding.AddSslCertificate($certificate.Thumbprint, 'My')
if ((Get-Website -Name $parentSite).State -ne 'Started') { Start-Website -Name $parentSite }
$url = "https://${dnsName}:$Port/$AppName/admin/"
Write-Output "Admin panel: $url"
Write-Output "IIS application folder: $destination"
Write-Output 'Sign in with the administrator password chosen during installation. The self-signed certificate may require a browser exception.'
