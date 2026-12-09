param([Parameter(Mandatory=$true)][string]$Dll)
# Error-recovery rules (Systems/ErrorRecovery.cs), read from the built assembly:
# - Fail switches the system off before its cleanup runs, and the cleanup is
#   guarded, so a cleanup error cannot leave a failing system running;
# - Reset guards the system's own reset; a system paused by an error starts
#   again only after a reset that succeeded;
# - every OnGamePreload goes through ErrorRecovery.Reset, except the listed
#   bookkeeping-only resets, so a reset error never switches a system off for
#   the whole session (the game's handler for an OnGamePreload exception);
# - every system that pauses itself on an error resets through
#   ErrorRecovery.Reset, so it starts again at the next city load;
# - the listed presentation systems guard their per-frame update with Fail;
# - no catch block switches a system off directly, outside ErrorRecovery.
# Read-only.
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
$m=[Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $Dll))
$failures=New-Object System.Collections.Generic.List[string]
function Calls($method,$type,$name){ if(-not $method -or -not $method.HasBody){ return $false }; foreach($i in $method.Body.Instructions){ $o=$i.Operand; if($o -is [Mono.Cecil.MethodReference] -and $o.DeclaringType.Name -eq $type -and $o.Name -eq $name){ return $true } }; return $false }
function Method($type,$name){ $type.Methods | Where-Object Name -eq $name | Select-Object -First 1 }
function AllTypes($types){ foreach($t in $types){ $t; if($t.HasNestedTypes){ AllTypes $t.NestedTypes } } }
$types=@(AllTypes $m.Types)

$recovery=$m.GetType('MedianGrassReplacement.Systems.ErrorRecovery')
if(-not $recovery){ throw 'ErrorRecovery not found' }
$fail=Method $recovery 'Fail'
$offEnabled=$null; $firstInvoke=$null
foreach($i in $fail.Body.Instructions){
  $o=$i.Operand
  if($o -is [Mono.Cecil.MethodReference]){
    if($o.Name -eq 'set_Enabled' -and -not $offEnabled){ $offEnabled=$i.Offset }
    if($o.Name -eq 'Invoke' -and $o.DeclaringType.Name -eq 'Action' -and -not $firstInvoke){ $firstInvoke=$i.Offset }
  }
}
if($null -eq $offEnabled -or $null -eq $firstInvoke -or $offEnabled -gt $firstInvoke){ $failures.Add('ErrorRecovery.Fail must switch the system off before running cleanup') }
$guarded=$fail.Body.ExceptionHandlers | Where-Object { $_.HandlerType -eq 'Catch' -and $_.TryStart.Offset -le $firstInvoke -and $_.TryEnd.Offset -gt $firstInvoke }
if(-not $guarded){ $failures.Add('ErrorRecovery.Fail must guard its cleanup') }
$reset=Method $recovery 'Reset'
if(-not $reset -or $reset.Body.ExceptionHandlers.Count -eq 0){ $failures.Add('ErrorRecovery.Reset must guard the system reset') }

# Resets that only clear managed collections and flags, or that manage Enabled
# themselves, with the reason they need no guard.
$bookkeeping=@{
  'DedicatedSurfaceSystem'='sets its own Enabled from a flag'
  'DedicatedSurfaceMenuSystem'='switches itself off until the next attach'
  'GeneratedPaintOwnerCleanupSystem'='clears managed indexes only'
  'RoadAttachmentTransferSystem'='clears managed lists only'
  'SaveRecoverySystem'='drops one reference'
  'SettingsSaveSystem'='resets a static flag'
  'VisualLifecycleSystem'='clears managed caches only'
}
# Systems that switch themselves on when used, so a reset error that leaves
# them off cannot outlast the next use.
$selfManaged=@{
  'NativeCrosswalkDragSystem'='enabled only while a crossing drag is armed (Enabled = armed)'
}
$preloads=0; $guardedPreloads=0
foreach($t in $types){
  $p=Method $t 'OnGamePreload'
  if(-not $p -or -not $p.HasBody -or -not $p.IsVirtual){ continue }
  $preloads++
  if(Calls $p 'ErrorRecovery' 'Reset'){ $guardedPreloads++; continue }
  if($bookkeeping.ContainsKey($t.Name) -or $selfManaged.ContainsKey($t.Name)){ continue }
  # A reset that only calls its base needs no guard.
  $other=@($p.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ne 'OnGamePreload' })
  if($other.Count -eq 0){ continue }
  $failures.Add("$($t.Name).OnGamePreload must reset through ErrorRecovery.Reset")
}
foreach($name in $bookkeeping.Keys){
  $t=$types | Where-Object Name -eq $name | Select-Object -First 1
  if(-not $t){ $failures.Add("listed bookkeeping reset $name no longer exists"); continue }
  $p=Method $t 'OnGamePreload'
  $calls=@($p.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] } | ForEach-Object { $_.Operand.Name } | Where-Object { $_ -notin 'OnGamePreload','Clear','ResetSaveGuard','Reset','ClearIfIdle' -and $_ -notlike 'set_*' })
  if($calls.Count){ $failures.Add("$name.OnGamePreload is listed as bookkeeping-only but calls: $($calls -join ', ')") }
}

# Every system that pauses itself through Fail restarts through Reset.
$pausing=@{}
foreach($t in $types){ foreach($me in $t.Methods){ if(Calls $me 'ErrorRecovery' 'Fail'){ $owner=$t; while($owner.IsNested -and $owner.Name -match '^<'){ $owner=$owner.DeclaringType }; $pausing[$owner.FullName]=$owner } } }
foreach($t in $pausing.Values){ if(-not (Calls (Method $t 'OnGamePreload') 'ErrorRecovery' 'Reset')){ $failures.Add("$($t.Name) pauses on errors but does not restart through ErrorRecovery.Reset") } }

# Presentation systems whose per-frame update is guarded.
$updates='MarkingThemeSystem','SignalLightResetSystem','UpgradeAssetsSystem','FloridaPackSystem','SignalMidMipCacheRepairSystem','SignalPrefabRegistrationSystem','CurbsidePanelSystem','PreviewOwnerHideSystem','YellowPaintDefinitionSystem'
foreach($name in $updates){
  $t=$types | Where-Object Name -eq $name | Select-Object -First 1
  $u=if($t){ Method $t 'OnUpdate' }
  if(-not $u -or -not (Calls $u 'ErrorRecovery' 'Fail') -or $u.Body.ExceptionHandlers.Count -eq 0){ $failures.Add("$name.OnUpdate must pause through ErrorRecovery.Fail on an error") }
}

# No direct Enabled = false inside a catch block outside ErrorRecovery,
# except a stop that must last for the session.
$permanent=@{
  'DedicatedSurfaceSystem.OnUpdate'='registers its prefabs once per session for stable save identities; a failed registration must not be retried'
}
foreach($t in $types){
  if($t.FullName -like 'MedianGrassReplacement.Systems.ErrorRecovery*' -or $t.Name -eq 'CityLoadStart'){ continue }
  foreach($me in $t.Methods | Where-Object HasBody){
    foreach($h in $me.Body.ExceptionHandlers | Where-Object HandlerType -eq 'Catch'){
      $ins=$h.HandlerStart
      while($ins -and $ins -ne $h.HandlerEnd){
        if($ins.Operand -is [Mono.Cecil.MethodReference] -and $ins.Operand.Name -eq 'set_Enabled' -and $ins.Previous -and $ins.Previous.OpCode.Code -eq 'Ldc_I4_0' -and -not $permanent.ContainsKey("$($t.Name).$($me.Name)")){ $failures.Add("$($t.Name).$($me.Name) switches a system off in a catch block; use ErrorRecovery.Fail") }
        $ins=$ins.Next
      }
    }
  }
}
$m.Dispose()
if($failures.Count){ $failures | ForEach-Object { "FAIL ErrorRecovery: $_" }; exit 1 }
"PASS ErrorRecovery: $guardedPreloads of $preloads load resets guarded ($($bookkeeping.Count) bookkeeping-only listed), $($pausing.Count) error-pausing systems restart at the next city load after a clean reset, $($updates.Count) presentation updates pause instead of repeating errors; cleanup runs after the system is off."
