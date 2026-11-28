param([switch]$Screenshots,[switch]$South,[switch]$Compact,[switch]$SkipChecks,[switch]$SkipBuild,[switch]$Interpolated,[string]$OutputDirectory='artifacts/navigation/render',[switch]$North,[switch]$Allies,[switch]$Lethal,[switch]$Primitives,[switch]$ClipFrames,[switch]$NorthReturn,[switch]$ImpactRegression)
$ErrorActionPreference='Stop'
if($North -and $South){throw 'Choose one explicit branch'}
if(($Lethal -and !$Allies) -or ($Allies -and $Primitives)){throw 'Select a compatible trial mode'}
if($ImpactRegression -and (!$Allies -or $Lethal)){throw 'The historical impact fixture requires nonlethal allies mode'}
if($ClipFrames -and (!$Allies -or !$Screenshots -or !$Interpolated)){throw 'Clip frames require an interpolated graphical ally smoke'}
if($NorthReturn -and ($South -or $Allies)){throw 'North return requires the isolated North navigation journey'}
. (Join-Path $PSScriptRoot 'Environment.ps1')
$qa=Join-Path $projectRoot $OutputDirectory
New-Item -ItemType Directory -Force $qa | Out-Null
if(!$SkipBuild){
    & $dotnetExe build (Join-Path $clientDir 'Aetherforge.Client.csproj') --nologo -p:NuGetAudit=false | Tee-Object -FilePath (Join-Path $qa 'build.log')
    if($LASTEXITCODE -ne 0){throw 'Navigation client build failed'}
}
if(!$SkipChecks){
    & $dotnetExe run --project (Join-Path $projectRoot 'tests/Aetherforge.NavigationChecks') -p:NuGetAudit=false -- (Join-Path $qa 'checks.json') | Tee-Object -FilePath (Join-Path $qa 'checks.log')
    if($LASTEXITCODE -ne 0){throw 'Navigation invariants failed; checks.json/log retained'}
    $checkLog=Get-Content (Join-Path $qa 'checks.log') -Raw
    $checkJson=Get-Content (Join-Path $qa 'checks.json') -Raw | ConvertFrom-Json
    if($checkLog -notmatch 'NAVIGATION TRIAL CHECK PASS' -or !$checkJson.passed){throw 'Missing navigation check evidence'}
    $findings=@($checkJson.corrective | ForEach-Object { $_.finding })
    foreach($required in @('F1','F2','F3-wait','F3-lane','F3-explicit-return','F4-stale','F4-restore')){
        if($findings -notcontains $required){throw ('Missing corrective coverage: '+$required)}
    }
    if(@($checkJson.continuous).Count -ne 2 -or @($checkJson.continuous | Where-Object { !$_.Complete }).Count -ne 0){throw 'Missing continuous N/S evidence'}
}
$env:DOTNET_ROOT=Join-Path $projectRoot '.tools/dotnet'
& $godotExe --headless --path $clientDir --editor --import --log-file (Join-Path $qa 'import-engine.log') | Tee-Object -FilePath (Join-Path $qa 'import.log')
if($LASTEXITCODE -ne 0){throw 'Godot import failed'}
if((Get-Content (Join-Path $qa 'import-engine.log') -Raw) -match 'ERROR:|Exception'){throw 'Godot import reported errors; logs retained'}
$arguments=@('--path',('"'+$clientDir+'"'),'--log-file',('"'+(Join-Path $qa 'engine.log')+'"'),'res://NavigationTrial.tscn','--','--trial-check',('"--evidence='+$qa+'"'))
if(!$Screenshots){$arguments=@('--headless')+$arguments}
if($South){$arguments+='--south'}
if($North){$arguments+='--north'}
if($Compact){$arguments+='--compact'}
if($Interpolated){$arguments+='--interpolated'}
if($Allies){$arguments+='--ally-check'}
if($ImpactRegression){$arguments+='--ally-impact-regression'}
if($Lethal){$arguments+='--ally-lethal'}
if($Primitives){$arguments+='--trial-primitives'}
if($ClipFrames){$arguments+='--ally-clip-frames'}
if($NorthReturn){$arguments+='--trial-north-return'}
$child=Start-Process $godotRuntimeExe -ArgumentList $arguments -WorkingDirectory $projectRoot -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $qa 'runtime.log') -RedirectStandardError (Join-Path $qa 'runtime.err.log')
$null=$child.Handle
try{
    if(!$child.WaitForExit(55000)){throw 'Navigation render exceeded 55s'}
    $child.WaitForExit();$child.Refresh()
    $log=[IO.File]::ReadAllText((Join-Path $qa 'runtime.log'))
    $errors=[IO.File]::ReadAllText((Join-Path $qa 'runtime.err.log'))
    if($child.ExitCode -ne 0 -or $log -notmatch 'NAVIGATION TRIAL RENDER PASS' -or $errors -match 'ERROR|Exception'){
        throw ('Navigation render failed: '+$errors+' '+$log)
    }
    $render=Get-Content (Join-Path $qa 'render.json') -Raw | ConvertFrom-Json
    if(!$render.passed -or !$render.checkpointVerified -or !$render.transitionsVerified){throw 'Missing navigation smoke JSON evidence'}
    if($Allies -and (!$render.allyCheck -or !($render.allyChecks | Where-Object pauseRestoreReplay))){throw 'Missing ally transition evidence'}
    $completed=@($render.samples | Where-Object label -eq 'complete')
    $expectedBranch=if($South){'South'}else{'North'}
    if($completed.Count -ne 1 -or $completed[0].branch -ne $expectedBranch){throw 'Unexpected navigation branch'}
    if($NorthReturn -and (!$render.northReturnCheck -or $completed[0].northReturn -ne 'Returned')){throw 'Missing directed N04 journey'}
    if(!$North -and !$South -and $completed[0].macro.Reason -ne 'LowerReferenceCost'){throw 'Missing automatic J0 selection'}
    Write-Host 'NAVIGATION TRIAL RENDER PASS'
}finally{if(!$child.HasExited){Stop-Process -Id $child.Id}}
