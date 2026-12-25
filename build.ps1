$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$references = @(
    '/r:System.Net.Http.dll', '/r:System.Web.Extensions.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    "/r:$framework\WPF\UIAutomationClient.dll", "/r:$framework\WPF\UIAutomationTypes.dll", "/r:$framework\WPF\WindowsBase.dll"
)
$references += "/win32icon:$PSScriptRoot\src\MagpieTalk.ico"
$sources = 'Desktop','Dictation','Indicator','Microphone','Program','Transcription' | ForEach-Object { Join-Path $PSScriptRoot "src\$_.cs" }
$output = Join-Path $PSScriptRoot 'MagpieTalk.exe'
& "$framework\csc.exe" /nologo /target:winexe /platform:x64 /codepage:65001 /warnaserror /optimize+ "/out:$output" @references @sources
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Get-Item -LiteralPath $output | Select-Object FullName,Length
