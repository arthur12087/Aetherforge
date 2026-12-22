param(
    [switch]$Screenshots,
    [switch]$FixtureOnly,
    [switch]$Overview,
    [ValidatePattern('^\d+x\d+$')][string]$StageSize,
    [string]$OutputDirectory = 'artifacts/spatial-expedition',
    [string[]]$ExtraArguments = @()
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Environment.ps1')
$qa = Join-Path $projectRoot $OutputDirectory
New-Item -ItemType Directory -Force $qa | Out-Null

$arguments = @('--path', ('"' + $clientDir + '"'), '--log-file', ('"' + (Join-Path $qa 'engine.log') + '"'))
if (!$Screenshots) { $arguments += '--headless' }
$arguments += @('--', '--mode=expedition', '--spatial-expedition', '--spatial-prepared',
    '--spatial-presentation-check', ('"--ui-captures=' + $qa + '"'))
if ($FixtureOnly) { $arguments += '--spatial-fixture=only' }
if ($Overview) { $arguments += '--overview' }
if ($StageSize) { $arguments += "--spatial-stage=$StageSize" }
$arguments += $ExtraArguments

$stdout = Join-Path $qa 'runtime.log'
$stderr = Join-Path $qa 'runtime.err.log'
$process = Start-Process -FilePath $godotRuntimeExe -ArgumentList $arguments -WorkingDirectory $projectRoot `
    -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
$null = $process.Handle
try {
    if (!$process.WaitForExit(120000)) { throw "Spatial presentation exceeded 120s. Evidence: $qa" }
    $process.WaitForExit()
    $process.Refresh()
    $result = Get-Content -LiteralPath (Join-Path $qa 'presentation.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $errors = [IO.File]::ReadAllText($stderr)
    if ($process.ExitCode -ne 0 -or !$result.passed -or $errors -match 'ERROR|Exception|SCRIPT ERROR') {
        throw "Spatial presentation failed. Evidence: $qa `n$errors"
    }
    if ($StageSize -and "$($result.stage.width)x$($result.stage.height)" -ne $StageSize) {
        throw "Unexpected stage size in evidence: $qa"
    }
    Write-Host ([IO.File]::ReadAllLines($stdout) | Where-Object { $_ -match '^SPATIAL PRESENTATION PASS' })
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
}
