$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'bin\ReadAloudCompanion.exe'
if (-not (Test-Path -LiteralPath $exe)) { & (Join-Path $PSScriptRoot 'build.ps1') }
$reader = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\plugins\read-aloud\scripts\reader.ps1'))
Start-Process -FilePath $exe -ArgumentList @('--reader', ('"' + $reader + '"')) -WindowStyle Normal
