param([Parameter(Mandatory=$true)][string]$Dll, [string]$Managed)
# Save paint hold (Systems/SaveVisualHold.cs): wiring in the built assembly and
# the native serializer facts the hold relies on. Read-only.
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
if(-not $Managed){$Managed=[Environment]::GetEnvironmentVariable('CSII_MANAGEDPATH','User')}
if(-not $Managed){$Managed='C:/Program Files (x86)/Steam/steamapps/common/Cities Skylines II/Cities2_Data/Managed'}
$resolver=New-Object Mono.Cecil.DefaultAssemblyResolver;$resolver.AddSearchDirectory($Managed)
$parameters=New-Object Mono.Cecil.ReaderParameters;$parameters.AssemblyResolver=$resolver
$a=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path $Dll),$parameters)
$g=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $Managed 'Game.dll'),$parameters)
$core=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $Managed 'Colossal.Core.dll'),$parameters)
$failures=New-Object System.Collections.Generic.List[string]
function Fail($text){$script:failures.Add($text)}
function Method($module,$type,$name){
 $t=$module.MainModule.GetType($type);if(-not $t){Fail "missing type $type";return $null}
 $m=@($t.Methods|Where-Object Name -eq $name);if($m.Count -ne 1){Fail "expected one $type.$name, got $($m.Count)";return $null};$m[0]
}
# Offsets of calls to $callee inside $method.
function Calls($method,$callee){
 if(-not $method){return @()}
 @($method.Body.Instructions|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq $callee}|ForEach-Object Offset)
}
try{
 $save='MedianGrassReplacement.Systems.GeneratedVisualSaveSystem'
 # 1. Plan at save start, before the narrower retention, which it replaces.
 $m=Method $a $save 'PrepareBeforeSaveFrame'
 $plan=Calls $m 'PlanPaintHold';$retain=Calls $m 'BeginMarkingRetention'
 if($plan.Count -ne 1 -or $retain.Count -ne 1 -or $plan[0] -ge $retain[0]){Fail 'PrepareBeforeSaveFrame must plan the hold once, before BeginMarkingRetention'}
 # 2. Hold inside the coordinator callback, before the final retirement sweep.
 $m=Method $a $save 'PreSerialize'
 $hold=Calls $m 'HoldPaint';$sweep=Calls $m 'RetireFinalMarkingCandidates'
 if($hold.Count -ne 1 -or $sweep.Count -ne 1 -or $hold[0] -ge $sweep[0]){Fail 'PreSerialize must hold paint once, before the final sweep'}
 # 3. Release at serializer exit (first thing) and on every save-end path.
 $m=Method $a $save 'RestoreMarkingSerializationScope'
 $release=Calls $m 'ReleasePaint'
 $firstCall=@($m.Body.Instructions|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference]}|Select-Object -First 1)
 if($release.Count -ne 1 -or $firstCall[0].Operand.Name -ne 'ReleasePaint'){Fail 'RestoreMarkingSerializationScope must release the hold first'}
 if((Calls (Method $a $save 'EndSaveWindow') 'EndPaintHold').Count -ne 1){Fail 'EndSaveWindow must end the hold'}
 # The preload reset may run inside the ErrorRecovery.Reset guard, as a lambda.
 $preload=Method $a $save 'OnGamePreload'
 $forgets=(Calls $preload 'ForgetPaintHold').Count
 if($preload -and (Calls $preload 'Reset').Count -eq 1){foreach($i in $preload.Body.Instructions){if($i.OpCode.Code -eq 'Ldftn'){$forgets+=(Calls $i.Operand.Resolve() 'ForgetPaintHold').Count}}}
 if($forgets -ne 1){Fail 'OnGamePreload must forget the hold'}
 # 4. Only the paint family skips its teardown.
 $paint=@{
  'MedianGrassReplacement.Systems.CurbLineEmissionSystem'='PrepareRetainedMarkingsForSerialization'
  'MedianGrassReplacement.Systems.IntersectionPaintSystem'='PrepareRetainedSourcesForSerialization'
  'MedianGrassReplacement.Systems.JunctionMarkingSystem'='PreSerialize'
  'MedianGrassReplacement.Systems.DecalVisibilitySystem'='PreSerialize'
 }
 foreach($type in $paint.Keys){if((Calls (Method $a $type $paint[$type]) 'HoldsPaint').Count -ne 1){Fail "$type.$($paint[$type]) must check HoldsPaint once"}}
 # 4a. Powerlines, parking and signals have their own holds, each behind its own check.
 $own=@{'VisualPowerlineSystem'='HoldsPowerlines';'FixedParkingSystem'='HoldsParking';'FarSideLightSystem'='HoldsSignals';'SignalWireSystem'='HoldsSignals'}
 foreach($type in $own.Keys){
  $m=Method $a "MedianGrassReplacement.Systems.$type" 'PreSerialize'
  if((Calls $m $own[$type]).Count -ne 1 -or (Calls $m 'HoldsPaint').Count){Fail "$type.PreSerialize must check $($own[$type]) once"}
 }
 if((Calls (Method $a 'MedianGrassReplacement.Systems.FixedParkingSystem' 'PreSerialize') 'HoldForSave').Count -ne 1){Fail 'FixedParkingSystem.PreSerialize must hold its definitions'}
 if((Calls (Method $a 'MedianGrassReplacement.Systems.FarSideLightSystem' 'PreSerialize') 'HoldSignalsForSave').Count -ne 1){Fail 'FarSideLightSystem.PreSerialize must hold its props'}
 # Signal holds swap component values only: no structural rebuild, no change tags.
 $signalHold=Method $a 'MedianGrassReplacement.Systems.FarSideLightSystem' 'HoldProp'
 foreach($bad in 'SetPreviewPrefab','Write','Mark','SetPrefab','SetTransform','RestoreRelative','SourceChanged'){if((Calls $signalHold $bad).Count){Fail "Signal hold must not call $bad"}}
 if((Calls (Method $a $save 'ReleasePaint') 'ReleaseSaveHold').Count -ne 2){Fail 'ReleasePaint must release the parking and signal holds'}
 $plan=Method $a $save 'PlanPaintHold'
 if((Calls $plan 'SupportsPrefabTags').Count -ne 1 -or (Calls $plan 'SupportsHeldDefinitions').Count -ne 1){Fail 'PlanPaintHold must check the powerline and parking native facts'}
 $m=Method $a $save 'ReleasePaint'
 $firstCall=@($m.Body.Instructions|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -notmatch '^(get_World|GetExistingSystemManaged)'}|Select-Object -First 1)
 if($firstCall[0].Operand.Name -ne 'ReleaseSaveHold'){Fail 'ReleasePaint must release the parking hold first'}
 # Animation resumes at serializer exit only after every hold is released,
 # and only when signals were held (otherwise they are redone after the save).
 $m=Method $a $save 'RestoreMarkingSerializationScope'
 $held=Calls $m 'HoldsSignals';$release=Calls $m 'ReleasePaint';$restore=Calls $m 'RestoreExcludedMarkings';$resume=Calls $m 'End'
 if($held.Count -ne 1 -or $release.Count -ne 1 -or $restore.Count -ne 1 -or $resume.Count -ne 1 -or $release[0] -ge $held[0] -or $held[0] -ge $restore[0] -or $restore[0] -ge $resume[0]){Fail 'Serializer exit must release every hold before resuming animation, gated on the signal hold'}
 if((Calls (Method $a $save 'PrepareBeforeSaveFrame') 'End').Count){Fail 'Save start must not resume animation'}
 foreach($type in 'SignalPreviewSystem','StreetLightingSystem','ApproachStopSystem','SignalAssetSaveSystem'){
  $m=Method $a "MedianGrassReplacement.Systems.$type" 'PreSerialize'
  foreach($check in 'HoldsPaint','HoldsPowerlines','HoldsParking','HoldsSignals'){if((Calls $m $check).Count){Fail "$type is not covered by a save hold and must keep its teardown"}}
 }
 # 4b. Native SubObjectHiddenSystem/LaneHiddenSystem reveal hidden owned items every
 # frame; the three hiding systems keep only their re-hide repair while saving.
 $rehide=@{
  'MedianGrassReplacement.Systems.DecalVisibilitySystem'='UpdateMeasuredCore'
  'MedianGrassReplacement.Systems.JunctionMarkingSystem'='UpdatePerformanceCore'
  'MedianGrassReplacement.Systems.IntersectionPaintSystem'='UpdateMeasured'
 }
 foreach($type in $rehide.Keys){if((Calls (Method $a $type $rehide[$type]) 'RehideWhileSaving').Count -ne 1){Fail "$type.$($rehide[$type]) must re-hide its native items once while saving"}}
 if((Calls (Method $a $save 'RehideWhileSaving') 'HoldsPaint').Count -ne 1){Fail 'RehideWhileSaving must act only while the paint hold is planned'}
 # Tool preview hiding (Temp render bit only) keeps running while the hold is planned.
 if((Calls (Method $a 'MedianGrassReplacement.Systems.PreviewOwnerHideSystem' 'OnUpdate') 'HoldsPaint').Count -ne 1){Fail 'PreviewOwnerHideSystem.OnUpdate must keep hiding tool previews only while the paint hold is planned'}
 # 5. Exactly the derived tags the old path removed from native entities.
 $holdType=$a.MainModule.GetType($save)
 $stripped=@($holdType.Methods|Where-Object Name -eq 'HoldPaint'|ForEach-Object {$_.Body.Instructions}|Where-Object {$_.Operand -is [Mono.Cecil.GenericInstanceMethod] -and $_.Operand.Name -eq 'Strip'}|ForEach-Object {$_.Operand.GenericArguments[0].Name})
 if((($stripped|Sort-Object) -join ',') -ne 'MGRHiddenJunctionLine,MGRReplacedPaint,RDCHiddenDecal'){Fail "Unexpected stripped tags: $($stripped -join ',')"}

 # Native facts (re-audit when any of these fail after a game update).
 $phase=(($g.MainModule.Types|Where-Object FullName -eq Game.SystemUpdatePhase).Fields|Where-Object Name -eq Serialize).Constant
 $update=Method $g 'Game.Serialization.SaveGameSystem' 'OnUpdate'
 $runs=@($update.Body.Instructions|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'Update' -and $_.Operand.DeclaringType.Name -eq 'UpdateSystem' -and $_.Previous.Operand -eq $phase})
 if($runs.Count -ne 1){Fail 'SaveGameSystem.OnUpdate no longer runs the Serialize phase in one call'}
 $hidden=$g.MainModule.GetType('Game.Tools.Hidden')
 if(@($hidden.Interfaces|Where-Object {$_.InterfaceType.Name -match 'Serializ'}).Count){Fail 'Game.Tools.Hidden became serializable'}
 foreach($name in 'Game.Serialization.PrimaryPrefabReferencesSystem','Game.Serialization.SerializerSystem','Game.Serialization.BeginPrefabSerializationSystem','Game.Serialization.EndPrefabSerializationSystem'){
  $t=$g.MainModule.GetType($name)
  $include=@($t.Methods|Where-Object HasBody|ForEach-Object {$_.Body.Instructions}|Where-Object {$_.Operand -is [Mono.Cecil.MemberReference] -and $_.Operand.Name -match 'IncludeDisabled|IncludePrefab|WithOptions|^Options$|set_Options'})
  if($include.Count){Fail "$name now names IncludeDisabled/IncludePrefab/query options; held actors or definitions may be saved"}
 }
 $writer=$core.MainModule.GetType('Colossal.Serialization.Entities.BinaryWriter')
 $entityWrite=@($writer.Methods|Where-Object {$_.Name -eq 'Write' -and $_.Parameters.Count -eq 1 -and $_.Parameters[0].ParameterType.FullName -eq 'Unity.Entities.Entity'})
 if($entityWrite.Count -ne 1 -or -not ($entityWrite[0].Body.Instructions|Where-Object {$_.OpCode.Code -eq 'Ldc_I4_M1'})){Fail 'BinaryWriter.Write(Entity) no longer writes -1 for unsaved entities'}
 $order=@($g.MainModule.GetTypes()|Where-Object Name -eq 'SystemOrder'|ForEach-Object {$_.Methods}|Where-Object HasBody|ForEach-Object {$_.Body.Instructions}|Where-Object {$_.Operand -is [Mono.Cecil.GenericInstanceMethod] -and $_.Operand.Name -eq 'UpdateAt' -and $_.Previous.Operand -eq $phase}|ForEach-Object {$_.Operand.GenericArguments[0].Name})
 $begin=[array]::IndexOf($order,'BeginPrefabSerializationSystem');$ser=[array]::IndexOf($order,'SerializerSystem');$end=[array]::IndexOf($order,'EndPrefabSerializationSystem')
 if(-not ($begin -ge 0 -and $begin -lt $ser -and $ser -lt $end)){Fail "Serialize phase order changed: $($order -join ',')"}
}finally{$a.Dispose();$g.Dispose();$core.Dispose()}
if($failures.Count){$failures|ForEach-Object {"FAIL $_"};exit 1}
'PASS SaveHold: plan before retention; animation resumes at serializer exit only after release with signals held; hold before the final sweep; release first at serializer exit and on save end/load; paint family plus powerlines, parking and signals behind their own checks; hidden native items re-hidden while saving; three derived native tags; native serializer facts unchanged.'
