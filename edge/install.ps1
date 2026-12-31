param([switch]$StageOnly,[string]$Destination="$env:LOCALAPPDATA\CodexReadAloud\HappyEdge")
$ErrorActionPreference='Stop'
[void][IO.Directory]::CreateDirectory("$Destination\scripts")
Copy-Item -LiteralPath "$PSScriptRoot\extension" -Destination $Destination -Recurse -Force
foreach ($name in 'reader.ps1','windows-voices.ps1','kokoro-worker.py') {
    Copy-Item -LiteralPath "$PSScriptRoot\..\plugins\read-aloud\scripts\$name" -Destination "$Destination\scripts" -Force
}
$exe="$Destination\HappyReader.exe"
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /reference:System.Web.Extensions.dll "/out:$exe" "$PSScriptRoot\Host.cs"
if ($LASTEXITCODE) { throw 'Build failed' }
$manifest="$Destination\host.json"
$hostData=@{name='local.happy.reader';description='Happy Web offline speech';path=$exe;type='stdio';allowed_origins=@('chrome-extension://mpkjlefjimbnidgookildnmkpphcdcpg/')}
[IO.File]::WriteAllText($manifest,($hostData|ConvertTo-Json))
if (!$StageOnly) {
    $key='HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\local.happy.reader'
    [void](New-Item -Path $key -Force)
    Set-Item -LiteralPath $key -Value $manifest
}
"$Destination\extension"
