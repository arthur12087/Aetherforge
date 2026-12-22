param([string]$OutputDirectory = 'artifacts/expedition-audio')

# Headless combat-audio check: palette integrity, event-to-cue mapping on the 1x spatial route,
# no replay on pause/restore/hidden/restart, cue latency and offline peak/loudness per cue.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Environment.ps1')
$out = Join-Path $projectRoot $OutputDirectory
New-Item -ItemType Directory -Force $out | Out-Null
$arguments = @('--headless', '--path', ('"' + $clientDir + '"'), '--log-file', ('"' + (Join-Path $out 'engine.log') + '"'),
    '--', '--mode=expedition', '--spatial-expedition', '--spatial-prepared', '--spatial-audio-check', ('"--ui-captures=' + $out + '"'))
$stdout = Join-Path $out 'runtime.log'
$stderr = Join-Path $out 'runtime.err.log'
$process = Start-Process -FilePath $godotRuntimeExe -ArgumentList $arguments -WorkingDirectory $projectRoot `
    -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
$null = $process.Handle
try {
    if (!$process.WaitForExit(120000)) { throw "Expedition audio check exceeded 120s. Evidence: $out" }
    $process.WaitForExit()
    $process.Refresh()
    $result = Get-Content -LiteralPath (Join-Path $out 'audio.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $errors = [IO.File]::ReadAllText($stderr)
    if ($process.ExitCode -ne 0 -or !$result.passed -or $errors -match 'ERROR|Exception|SCRIPT ERROR') {
        throw "Expedition audio check failed. Evidence: $out `n$($result.error)`n$errors"
    }
    Write-Host ([IO.File]::ReadAllLines($stdout) | Where-Object { $_ -match '^EXPEDITION AUDIO PASS' })
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
}
