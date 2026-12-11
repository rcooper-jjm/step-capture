# Builds Step Capture with the C# compiler that ships with Windows (.NET Framework 4.x).
# No SDK or install needed. Output: bin\StepCapture.exe
#   .\build.ps1            build
#   .\build.ps1 -Test      build, then run the self-test (takes real screenshots into a temp folder, then deletes them)
param([switch]$Test)

$ErrorActionPreference = 'Stop'
$fw  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
$wpf = Join-Path $fw 'WPF'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }

$root = $PSScriptRoot
$bin  = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

$refs = @(
    'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
    'System.Web.Extensions.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll',
    (Join-Path $wpf 'UIAutomationClient.dll'), (Join-Path $wpf 'UIAutomationTypes.dll'), (Join-Path $wpf 'WindowsBase.dll')
) | ForEach-Object { "/reference:$_" }

$sources = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }

$cscOutput = & $csc /nologo /target:winexe /optimize+ /platform:anycpu "/out:$(Join-Path $bin 'StepCapture.exe')" `
    "/win32manifest:$(Join-Path $root 'app.manifest')" @refs @sources
$cscOutput | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw "Build failed (exit $LASTEXITCODE)" }
Write-Host "Built $(Join-Path $bin 'StepCapture.exe')"

if ($Test) {
    $out = Join-Path ([IO.Path]::GetTempPath()) ("StepCaptureSelfTest-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $p = Start-Process -FilePath (Join-Path $bin 'StepCapture.exe') -ArgumentList '--selftest', "`"$out`"" -Wait -PassThru
    $code = $p.ExitCode
    $reportPath = Join-Path $out 'selftest.txt'
    if (Test-Path $reportPath) { Get-Content $reportPath | ForEach-Object { Write-Host $_ } }
    else { Write-Host "No self-test report was written to $out" }
    Remove-Item -Recurse -Force $out   # the self-test zips contain real screenshots of this desktop
    if ($code -ne 0) { throw "Self-test failed (exit $code)" }
}
