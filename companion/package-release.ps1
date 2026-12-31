param([string]$OutputDirectory = (Join-Path $env:TEMP 'CodexReadAloudReleases'))
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $repo 'plugins\read-aloud\.codex-plugin\plugin.json') -Raw | ConvertFrom-Json
$version = $manifest.version
& (Join-Path $PSScriptRoot 'build.ps1') -Test
$stage = Join-Path $env:TEMP ('ReadAloudPackage-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
foreach ($directory in @('.agents', 'plugins', 'dot-read-aloud', 'edge')) { Copy-Item -LiteralPath (Join-Path $repo $directory) -Destination $stage -Recurse }
$companionStage = Join-Path $stage 'companion'
[void][IO.Directory]::CreateDirectory($companionStage)
Get-ChildItem -LiteralPath $PSScriptRoot -File | Copy-Item -Destination $companionStage
[void][IO.Directory]::CreateDirectory((Join-Path $companionStage 'bin'))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin\ReadAloudCompanion.exe') -Destination (Join-Path $companionStage 'bin')
foreach ($filename in @('README.md', 'LICENSE', 'Install-Companion.cmd', 'package.json', 'package-lock.json')) { Copy-Item -LiteralPath (Join-Path $repo $filename) -Destination $stage }
# Only source and the executable enter the release, never local model/runtime
# environments, credentials, playback requests or Python caches.
Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object { $_.Extension -eq '.pyc' -or $_.FullName -match '[\\/]__pycache__[\\/]' } | Remove-Item
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$zip = Join-Path $OutputDirectory ('codex-read-aloud-' + $version + '.zip')
if (Test-Path -LiteralPath $zip) { throw "Release archive already exists: $zip" }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'SHA256SUMS.txt'), ($hash + '  ' + [IO.Path]::GetFileName($zip) + "`n"), (New-Object Text.UTF8Encoding($false)))
"Archive: $zip"
"Staged source: $stage"
