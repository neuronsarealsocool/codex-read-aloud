$ErrorActionPreference = 'Stop'
$reader = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\plugins\read-aloud\scripts\reader.ps1'))
$data = Join-Path $env:TEMP ('ReadAloudCompanionTest-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($data)
@{enabled=$true; engine='windows'; voice='Microsoft Zira Desktop'; windowsVoiceKind='desktop'; rate=0; volume=0; skipCode=$true; maxCharacters=20000; narrateProgress=$false; kokoroVoice='af_heart'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'settings.json') -Encoding UTF8
function Assert($value, $message) { if (-not $value) { throw $message } }
function Invoke-Reader($mode, $payload) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = 'powershell.exe'
    $info.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $reader + '" -Mode ' + $mode + ' -DataDir "' + $data + '"'
    $info.UseShellExecute=$false; $info.CreateNoWindow=$true
    $info.RedirectStandardInput=$true; $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    $process = [Diagnostics.Process]::Start($info)
    $bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress))
    $process.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
    $process.StandardInput.Close()
    $output = $process.StandardOutput.ReadToEnd()
    $errorText = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    Assert ($process.ExitCode -eq 0) $errorText
    $process.Dispose()
    return $output.Trim()
}
try {
    $hook = @{hook_event_name='Stop'; session_id='bridge'; turn_id='1'; last_assistant_message='**Two** is the answer.'}
    Assert ((Invoke-Reader 'Hook' $hook) -eq '{}') 'Hook output must stay valid JSON.'
    $before = Get-Content -LiteralPath (Join-Path $data 'latest.json') -Raw
    $result = Invoke-Reader 'Companion' @{id='a'; text='Two is the answer.'} | ConvertFrom-Json
    Assert (-not $result.queued) 'Companion repeated hook speech.'
    Assert ((Get-Content -LiteralPath (Join-Path $data 'latest.json') -Raw) -eq $before) 'Duplicate changed the speech request.'
    $result = Invoke-Reader 'Companion' @{id='b'; text='A different answer.'} | ConvertFrom-Json
    Assert $result.queued 'Companion could not queue a new answer.'
    $before = Get-Content -LiteralPath (Join-Path $data 'latest.json') -Raw
    $hook.turn_id='2'; $hook.last_assistant_message='A different answer.'
    Assert ((Invoke-Reader 'Hook' $hook) -eq '{}') 'Reverse duplicate hook output invalid.'
    Assert ((Get-Content -LiteralPath (Join-Path $data 'latest.json') -Raw) -eq $before) 'Hook repeated companion speech.'
    $payloadText = 'Caf' + [char]0xE9 + '. $(throw "not executable") ` " '
    $result = Invoke-Reader 'Companion' @{id='c'; text=$payloadText} | ConvertFrom-Json
    Assert $result.queued 'Unicode/data-only payload failed.'
    Assert (-not (Test-Path -LiteralPath (Join-Path $data 'last-error.txt'))) 'Reader reported an error.'
    & $reader -Mode Off -DataDir $data | Out-Null
    $result = Invoke-Reader 'Companion' @{id='d'; text='Must remain silent.'} | ConvertFrom-Json
    Assert ($result.reason -eq 'disabled' -and -not $result.queued) 'Companion ignored automatic-off setting.'
    'Companion bridge tests passed: bidirectional deduplication, Unicode stdin, automatic off.'
} finally { & $reader -Mode Stop -DataDir $data | Out-Null }
