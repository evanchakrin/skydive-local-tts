# Windows PowerShell 5.1 or PowerShell 7 on Windows 11 x64. Uses the in-box compiler.
# Build offline by default. -WithKokoro explicitly enables the optional download.
[CmdletBinding()]
param([switch]$WithKokoro)
$ErrorActionPreference='Stop'
$fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$metadata=Join-Path $env:WINDIR 'System32\WinMetadata'
$csc=Join-Path $fx 'csc.exe'
$common=@('/nologo','/platform:x64','/optimize+','/codepage:65001','/warn:4')
$refs=@("/r:$fx\System.Runtime.WindowsRuntime.dll","/r:$fx\System.Runtime.InteropServices.WindowsRuntime.dll","/r:$metadata\Windows.Media.winmd","/r:$metadata\Windows.Foundation.winmd","/r:$metadata\Windows.Storage.winmd")
$refs+='/r:'+(Get-Item "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\*\System.Runtime.dll" | Select-Object -First 1).FullName
$refs+=@("/r:$fx\WPF\PresentationCore.dll","/r:$fx\WPF\PresentationFramework.dll","/r:$fx\WPF\WindowsBase.dll","/r:$fx\System.Xaml.dll")
Push-Location -LiteralPath $PSScriptRoot
try {
    $fresh=-not (Test-Path -LiteralPath '..\Speech\sherpa-onnx.dll')
    $prepared=(Test-Path -LiteralPath '..\Speech\Kokoro\acoustic.onnx') -and (Test-Path -LiteralPath '..\Speech\Kokoro\vocoder.onnx')
    if ($WithKokoro -and ($fresh -or !$prepared)) {
        # Existing installations can prepare the split model entirely offline.
        $setup=@('.\PrepareKokoro.py')
        if ($fresh) { $setup=@('.\RestoreKokoro.py','--download') }
        if (Get-Command py.exe -ErrorAction SilentlyContinue) {
            & py.exe -3 -B @setup
        } elseif (Get-Command python.exe -ErrorAction SilentlyContinue) {
            & python.exe -B @setup
        } else {throw 'Optional Kokoro setup requires Python 3.10 or later.'}
        if ($LASTEXITCODE -ne 0) {throw 'Kokoro setup failed. Windows-only builds do not need this step.'}
    }
    & $csc @common /target:exe /r:System.Drawing.dll /out:MakeIcon.exe Icon.cs
    if ($LASTEXITCODE -ne 0) {throw 'Icon compiler failed'}
    & .\MakeIcon.exe Reader.ico
    if ($LASTEXITCODE -ne 0) {throw 'Icon creation failed'}
    Remove-Item -LiteralPath .\MakeIcon.exe
    if (Test-Path -LiteralPath '..\Speech\sherpa-onnx.dll') {
        & $csc @common @refs "/r:$metadata\Windows.AI.winmd" "/r:$metadata\Windows.Graphics.winmd" /target:exe /r:..\Speech\sherpa-onnx.dll /out:..\Speech\SkydiveVoice.exe VoiceWorker.cs Vocoder.cs
        if ($LASTEXITCODE -ne 0) {throw 'Voice compiler failed'}
        Write-Host 'Built the local Kokoro helper.'
    }
    & $csc @common @refs /target:winexe /win32icon:Reader.ico /win32manifest:app.manifest /resource:Reader.xaml,Reader.xaml /out:..\SkydiveReader.exe Reader.cs Reading.cs Voices.cs Playback.cs
    if ($LASTEXITCODE -ne 0) {throw 'Reader compiler failed'}
    Write-Host 'Built SkydiveReader.exe in the project root.'
} finally {Pop-Location}
