param(
    [ValidateSet('software','offline','guards','mock','live','tray','rich','status')]
    [string]$Mode = 'software'
)
$ErrorActionPreference = 'Stop'
$testRoot = $PSScriptRoot
$appRoot = Split-Path -Parent $testRoot
if (Get-Process -Name 'MagpieTalk','Probe' -ErrorAction SilentlyContinue) {
    throw 'Close the existing instance before testing.'
}
. (Join-Path $appRoot 'build.ps1') | Out-Null
$probe = Join-Path $testRoot 'Probe.exe'
$compiler = Join-Path $framework 'csc.exe'
$speech = Join-Path $framework 'WPF/System.Speech.dll'
& $compiler /nologo /target:exe /platform:x64 /codepage:65001 /warnaserror /optimize+ /main:Probe "/out:$probe" @references "/r:$speech" @sources (Join-Path $testRoot 'Probe.cs')
if ($LASTEXITCODE) { throw 'Probe build failed.' }
& $probe $Mode
if ($LASTEXITCODE) { throw "Probe failed ($Mode)" }
