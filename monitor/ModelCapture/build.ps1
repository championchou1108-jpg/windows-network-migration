param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot 'CodexModelCapture.exe' }
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc -PathType Leaf)) { throw 'The 64-bit .NET Framework compiler was not found.' }
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Select-Object -ExpandProperty FullName
& $csc /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 "/out:$OutputPath" /r:System.Web.Extensions.dll /r:System.Management.dll $sources
if ($LASTEXITCODE) { throw 'The model capture helper did not build.' }
Get-Item -LiteralPath $OutputPath | Select-Object FullName,Length
