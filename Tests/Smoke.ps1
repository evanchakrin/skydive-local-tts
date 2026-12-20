[CmdletBinding()]
param([switch]$Kokoro)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath "$root\SkydiveReader.exe")) {throw 'Build the reader first.'}
$probe=Join-Path $root ("ReaderCheck-"+[guid]::NewGuid().ToString("N")+".exe")
try {
    & $csc /nologo /target:exe /platform:x64 /codepage:65001 "/out:$probe" "$PSScriptRoot\Smoke.cs"
    if ($LASTEXITCODE -ne 0) {throw 'Could not build the smoke test.'}
    if ($Kokoro) { & $probe --kokoro } else { & $probe }
    if ($LASTEXITCODE -ne 0) {throw 'Reader smoke test failed.'}
} finally {
    if (Test-Path -LiteralPath $probe) {Remove-Item -LiteralPath $probe}
}
