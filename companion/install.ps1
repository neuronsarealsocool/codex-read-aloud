param([string]$ReaderPath = '', [switch]$Paused, [string]$Destination = '', [string]$ShortcutDirectory = '')
$ErrorActionPreference = 'Stop'
if (-not $ReaderPath) { $ReaderPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\plugins\read-aloud\scripts\reader.ps1')) }
if (-not (Test-Path -LiteralPath $ReaderPath)) { throw 'Reader script does not exist.' }
$source = Join-Path $PSScriptRoot 'bin\ReadAloudCompanion.exe'
if (-not (Test-Path -LiteralPath $source)) { & (Join-Path $PSScriptRoot 'build.ps1') }
if (-not $Destination) { $Destination = Join-Path $env:LOCALAPPDATA 'CodexReadAloud\companion' }
$destination = [IO.Path]::GetFullPath($Destination)
[void][IO.Directory]::CreateDirectory($destination)
$exe = Join-Path $destination 'ReadAloudCompanion.exe'
if (Get-Process -Name ReadAloudCompanion -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) { throw 'Close the running Read Aloud Companion before installing an update.' }
foreach ($scriptName in @('reader.ps1', 'windows-voices.ps1', 'kokoro-worker.py')) {
    if (-not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $ReaderPath) $scriptName))) { throw "Missing reader dependency: $scriptName" }
}
Copy-Item -LiteralPath $source -Destination $exe -Force
$scriptDestination = Join-Path $destination 'scripts'
[void][IO.Directory]::CreateDirectory($scriptDestination)
foreach ($scriptName in @('reader.ps1', 'windows-voices.ps1', 'kokoro-worker.py')) {
    $scriptSource = Join-Path (Split-Path -Parent $ReaderPath) $scriptName
    if (-not (Test-Path -LiteralPath $scriptSource)) { throw "Missing reader dependency: $scriptName" }
    Copy-Item -LiteralPath $scriptSource -Destination (Join-Path $scriptDestination $scriptName) -Force
}
$ReaderPath = Join-Path $scriptDestination 'reader.ps1'
if (-not $ShortcutDirectory) { $ShortcutDirectory = [Environment]::GetFolderPath('Desktop') }
$desktop = [IO.Path]::GetFullPath($ShortcutDirectory)
[void][IO.Directory]::CreateDirectory($desktop)
$shortcutPath = Join-Path $desktop 'Read Aloud Companion.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exe
$shortcut.Arguments = '--reader "' + [IO.Path]::GetFullPath($ReaderPath) + '"' + $(if ($Paused) { ' --paused' } else { '' })
$shortcut.WorkingDirectory = $destination
$shortcut.Description = 'Offline Read Aloud controls and foreground answer detection'
$shortcut.Save()
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) | Out-Null
"Installed: $exe"
"Desktop shortcut: $shortcutPath"
