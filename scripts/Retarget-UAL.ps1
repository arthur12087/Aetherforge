# Retargets the Universal Animation Library (Quaternius, CC0) onto the three
# ally wrappers. The packs are not versioned: pass the folders extracted from
# the two Standard zips. Without -Write it only reports.
param(
    [Parameter(Mandatory)][string]$Ual1,
    [Parameter(Mandatory)][string]$Ual2,
    [switch]$Write,
    [string]$Only = '',
    [string]$Report = 'artifacts/animation/ual-retarget.json'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Environment.ps1')
function Resolve-Glb([string]$Folder, [string]$Name) {
    $file = Get-ChildItem -LiteralPath $Folder -Recurse -File -Filter $Name | Select-Object -First 1
    if (-not $file) { throw "Nao encontrei $Name em $Folder" }
    return $file.FullName.Replace('\', '/')
}
$reportPath = Join-Path $projectRoot $Report
New-Item -ItemType Directory -Force (Split-Path $reportPath -Parent) | Out-Null
$arguments = @('--headless', '--path', $clientDir, '--script', (Join-Path $PSScriptRoot 'animation\retarget_ual.gd'), '--',
    "--ual1=$(Resolve-Glb $Ual1 'UAL1_Standard.glb')", "--ual2=$(Resolve-Glb $Ual2 'UAL2_Standard.glb')",
    "--report=$($reportPath.Replace('\', '/'))")
if ($Write) { $arguments += '--write' }
if ($Only) { $arguments += "--only=$Only" }
& $godotExe @arguments
if ($LASTEXITCODE -ne 0) { throw 'Retarget UAL falhou.' }
