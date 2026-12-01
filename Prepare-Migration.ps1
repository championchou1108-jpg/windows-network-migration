[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ipaddress[]]$DnsServers,
    [string]$BitBrowserDirectory,
    [string]$DeepSeekDirectory,
    [switch]$EnableCodex,
    [switch]$DisableCodex,
    [switch]$DisableBitBrowser,
    [switch]$DisableDeepSeek,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
if ($EnableCodex -and $DisableCodex) { throw 'Choose either -EnableCodex or -DisableCodex.' }
$proxyCodex = !$DisableCodex -and (!$PSBoundParameters.ContainsKey('EnableCodex') -or $EnableCodex.IsPresent)
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot 'generated' }
if (!$DisableBitBrowser -and !$BitBrowserDirectory) { throw 'Supply -BitBrowserDirectory or -DisableBitBrowser.' }
if (!$DisableDeepSeek -and !$DeepSeekDirectory) { throw 'Supply -DeepSeekDirectory or -DisableDeepSeek.' }
if (!$DnsServers.Count -or ($DnsServers | Where-Object { $_.AddressFamily -ne 'InterNetwork' })) {
    throw 'Supply at least one reachable IPv4 DNS resolver on the destination network.'
}
$bitRoot = if ($BitBrowserDirectory) { (Get-Item -LiteralPath $BitBrowserDirectory).FullName }
$dshRoot = if ($DeepSeekDirectory) { (Get-Item -LiteralPath $DeepSeekDirectory).FullName }
if ($bitRoot -and !(Test-Path -LiteralPath $bitRoot -PathType Container)) { throw 'Expected a BitBrowser directory.' }
if ($dshRoot -and !(Test-Path -LiteralPath $dshRoot -PathType Container)) { throw 'Expected a DeepSeek Harness directory.' }

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$outputPath = (Get-Item -LiteralPath $OutputDirectory).FullName
$utf8 = New-Object Text.UTF8Encoding($false)

$clash = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'routing\clash-override.yaml.in'))
$dnsLines = ($DnsServers | ForEach-Object { '    - ' + $_.IPAddressToString }) -join [Environment]::NewLine
$clash = $clash.Replace('    - __DNS_PRIMARY__', $dnsLines)
[IO.File]::WriteAllText((Join-Path $outputPath 'clash-override.yaml'), $clash, $utf8)

function New-ProcessRule([string]$ProcessName, [bool]$Enabled, [string]$Action = 'PROXY', [string]$Hosts = '*') {
    [ordered]@{
        ProcessName = $ProcessName
        TargetHosts = $Hosts
        TargetPorts = '*'
        Protocol = 'BOTH'
        Action = $Action
        IsEnabled = $Enabled
        LocalhostViaProxy = $false
        ProxyConfigId = 1
    }
}

$rules = @(
    New-ProcessRule '*' $true 'DIRECT' '127.0.0.0/8;192.168.0.0/16;10.0.0.0/8;172.16.0.0/12'
    New-ProcessRule (Join-Path $env:ProgramFiles 'WindowsApps\OpenAI.Codex_*\app\ChatGPT.exe') $proxyCodex
    New-ProcessRule (Join-Path $env:ProgramFiles 'WindowsApps\OpenAI.Codex_*\app\resources\codex*.exe') $proxyCodex
    New-ProcessRule (Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\bin\*\codex*.exe') $proxyCodex
    New-ProcessRule (Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\runtimes\*\bin\*.exe') $proxyCodex
    New-ProcessRule (Join-Path $env:USERPROFILE '.cache\codex-runtimes\*\*.exe') $proxyCodex
    if ($bitRoot) { New-ProcessRule (Join-Path $bitRoot '*.exe') (!$DisableBitBrowser) }
    New-ProcessRule (Join-Path $env:APPDATA 'BitBrowser\*.exe') (!$DisableBitBrowser)
    if ($dshRoot) {
        New-ProcessRule (Join-Path $dshRoot 'DeepSeek Harness.exe') (!$DisableDeepSeek)
        $runtime = Join-Path $dshRoot 'resources\runtime\primary-runtime\dependencies'
        New-ProcessRule (Join-Path $runtime 'node\bin\node.exe') (!$DisableDeepSeek)
        New-ProcessRule (Join-Path $runtime 'python\python.exe') (!$DisableDeepSeek)
        New-ProcessRule (Join-Path $runtime 'python\pythonw.exe') (!$DisableDeepSeek)
    }
)
$profile = [ordered]@{
    Version = '1.0'
    ProxyConfigs = @([ordered]@{ Id = 1; Type = 'socks5'; Host = '127.0.0.1'; Port = '7890'; Username = ''; Password = '' })
    ProxyRules = $rules
} | ConvertTo-Json -Depth 8
[IO.File]::WriteAllText((Join-Path $outputPath 'Codex-BitBrowser.pbprofile'), $profile, $utf8)

$pac = 'data:application/x-ns-proxy-autoconfig;base64,' + [Convert]::ToBase64String(
    [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'routing\browser.pac'))
)
$chromium = [ordered]@{ ProxyMode = 'pac_script'; ProxyPacUrl = $pac; ProxyPacMandatory = $false } |
    ConvertTo-Json -Compress
$registry = @(
    'Windows Registry Editor Version 5.00'
    ''
    '[HKEY_CURRENT_USER\Software\Policies\Google\Chrome]'
    ('"ProxySettings"="' + $chromium.Replace('"', '\"') + '"')
    ''
    '[HKEY_CURRENT_USER\Software\Policies\Microsoft\Edge]'
    ('"ProxySettings"="' + $chromium.Replace('"', '\"') + '"')
    ''
    '[HKEY_CURRENT_USER\Software\Policies\Mozilla\Firefox\Proxy]'
    '"Mode"="autoConfig"'
    ('"AutoConfigURL"="' + $pac + '"')
    '"Locked"=dword:00000001'
    ''
) -join [Environment]::NewLine
[IO.File]::WriteAllText((Join-Path $outputPath 'browser-pac.reg'), $registry, [Text.Encoding]::Unicode)
[IO.File]::WriteAllText((Join-Path $outputPath 'control.json'), '{"enabled":true}', $utf8)
Get-ChildItem -LiteralPath $outputPath -File | Select-Object Name, Length
