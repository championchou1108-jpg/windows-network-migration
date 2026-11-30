param([string]$OutputPath)

$ErrorActionPreference = 'Stop'
if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot 'SelectiveProxyMonitor-v2.exe' }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw '64-bit .NET Framework compiler was not found.' }

$source = Join-Path $PSScriptRoot 'MonitorV2.cs'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$OutputPath" /r:System.Management.dll /r:System.Web.Extensions.dll $source
if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
Get-Item -LiteralPath $OutputPath | Select-Object FullName, Length
