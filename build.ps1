param([switch]$Test, [switch]$Probe)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$files = (Get-ChildItem "$PSScriptRoot\src\*.cs").FullName
$flags = @('/nologo','/platform:x64','/optimize+','/warnaserror','/codepage:65001',
    '/reference:Microsoft.CSharp.dll',"/win32manifest:$PSScriptRoot\src\VolumeStep.manifest")
if ($Test -or $Probe) {
    $exe = Join-Path $PSScriptRoot 'VolumeStep.Tests.exe'
    & $compiler @flags /target:exe /main:VolumeStep.Tests "/out:$exe" @files "$PSScriptRoot\tests\Tests.cs"
    if ($LASTEXITCODE) { throw 'Tests build failed' }
    if ($Probe) { & $exe --probe } else { & $exe }
    if ($LASTEXITCODE) { throw 'Tests failed' }
} else {
    $exe = Join-Path $PSScriptRoot 'VolumeStep.exe'
    & $compiler @flags /target:winexe "/win32icon:$PSScriptRoot\docs\icons\sound-pink.ico" "/out:$exe" @files
    if ($LASTEXITCODE) { throw 'Build failed' }
    Get-Item -LiteralPath $exe | Select-Object FullName,Length
}
