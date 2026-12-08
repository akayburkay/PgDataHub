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
