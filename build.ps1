# Builds LaptopHub.exe with the compiler that ships with Windows. -Test also builds and runs the tests.
param([switch]$Test, [string]$TestDir)
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$refs = 'System.dll','System.Core.dll','System.Xml.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Security.dll' | ForEach-Object { "/r:$_" }
$src = 'Protocol.cs','Agent.cs','Client.cs','Ui.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
& $csc /nologo /codepage:65001 /optimize+ /target:winexe /platform:anycpu /main:LaptopHub.Program "/out:$PSScriptRoot\LaptopHub.exe" $refs $src
if ($LASTEXITCODE) { exit 1 }
if ($Test) {
    New-Item -ItemType Directory -Force $TestDir | Out-Null
    & $csc /nologo /codepage:65001 /main:LaptopHub.Tests "/out:$TestDir\Tests.exe" $refs $src "$PSScriptRoot\tests\Tests.cs"
    if ($LASTEXITCODE) { exit 1 }
    & "$TestDir\Tests.exe" $TestDir shots
    exit $LASTEXITCODE
}
