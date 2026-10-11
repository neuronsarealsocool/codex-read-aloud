param([switch]$Test)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$output = Join-Path $PSScriptRoot 'bin'
[void][IO.Directory]::CreateDirectory($output)
$exe = Join-Path $output 'ReadAloudCompanion.exe'
& (Join-Path $framework 'csc.exe') /nologo /target:winexe /out:$exe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll (('/reference:' + (Join-Path $framework 'WPF\WindowsBase.dll'))) (('/reference:' + (Join-Path $framework 'WPF\UIAutomationClient.dll'))) (('/reference:' + (Join-Path $framework 'WPF\UIAutomationTypes.dll'))) (Join-Path $PSScriptRoot 'ReadAloudCompanion.cs')
if ($LASTEXITCODE -ne 0) { throw 'Companion compilation failed.' }
if ($Test) {
    $process = Start-Process -FilePath $exe -ArgumentList '--self-test' -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw 'Companion fixture tests failed.' }
    'Companion fixture tests passed (no live app inspection).'
}
$exe
