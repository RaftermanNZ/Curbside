param([Parameter(Mandatory)][string]$Dll,[string]$Managed='C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed')
$ErrorActionPreference='Stop'
# Hidden traffic lights, lost paint owners and private line definitions.
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
$Dll=(Resolve-Path -LiteralPath $Dll).Path
$assembly=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($Dll)
function Assert($condition,$message){if(!$condition){throw $message};$script:passed++}
$passed=0
try{
 $types=$assembly.MainModule.Types
 function Body($type,$method){,@((($types|Where-Object Name -eq $type).Methods|Where-Object Name -eq $method|Select-Object -First 1).Body.Instructions)}
 function Calls($body,$name){@($body|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq $name})}

 $update=Body FarSideLightSystem UpdateMeasuredCore
 $release=@(Calls $update ReleaseUnchosenSignals);$style=@(Calls $update ApplySignalStyle);$hide=@(Calls $update HideChosenSignals);$remember=@(Calls $update RememberSignalNode)
 Assert ($release.Count -eq 1 -and $style.Count -eq 1 -and $hide.Count -eq 1 -and $remember.Count -eq 1) 'Signal update steps missing'
 Assert ($release[0].Offset -lt $style[0].Offset -and $style[0].Offset -lt $hide[0].Offset -and $hide[0].Offset -lt $remember[0].Offset) 'Hidden lights must be applied after the style and before the result is remembered'
 Assert ((Calls (Body FarSideLightSystem ReleaseHiddenSignal) Remove).Count -ge 2) 'Released lights stay marked as hidden by choice'
 Assert ((Calls (Body FarSideLightSystem EnabledNode) HidesEverySignal).Count -eq 1) 'Hide all must suspend the junction style'
 foreach($reader in @(@('ApproachStopTool','ApplyDragTarget'),@('ApproachStopSystem','ResetApproach'))){Assert ((Calls (Body $reader[0] $reader[1]) Owns).Count -ge 1) "$($reader[0]) must recognise hidden-light entries"}

 $copy=Body FarSideLightSystem CopyJunctionSignals
 Assert ((Calls $copy ContainsKey).Count -ge 1 -and (Calls $copy ShownPosition).Count -eq 1) 'The tool must skip lights a style already replaced and use the position the player saw'
 Assert ((Calls (Body FarSideLightSystem SetSignalHidden) ShownPosition).Count -eq 2) 'Lights hidden together must be shown together'
 $marks=Body CurbLineEmissionSystem UpdateMarkings;$saving=@(Calls $marks get_Saving);$queue=@(Calls $marks QueueRoad)
 Assert ($saving.Count -ge 1 -and $queue.Count -ge 1 -and $queue[0].Offset -gt $saving[0].Offset) 'Roads edited during a save must be queued for repainting'
 $wires=@(Calls (Body VisualPowerlineSystem UpdatePerformanceCore) GatherChangedRoads)
 Assert ($wires.Count -eq 2) 'Powerline roads edited during a save must be noted'

 $cleanup=Body GeneratedPaintOwnerCleanupSystem UpdatePerformanceCore
 Assert ((Calls $cleanup get_Saving).Count -eq 0) 'Lost paint owners must be handled while a save is pending'
 $sweep=@(Calls $cleanup CollectLostOwners);$retire=@(Calls $cleanup RetireIfLost)
 $swept=@($cleanup|Where-Object {$_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -eq '_edgeOrder'})
 Assert ($sweep.Count -eq 1 -and $retire.Count -eq 1 -and $swept.Count -eq 1 -and $swept[0].Offset -gt $retire[0].Offset) 'A sweep must be recorded only after every line was processed'
 $handlers=(($types|Where-Object Name -eq GeneratedPaintOwnerCleanupSystem).Methods|Where-Object Name -eq UpdatePerformanceCore).Body.ExceptionHandlers
 Assert (@($handlers|Where-Object {$_.HandlerType -eq 'Catch' -and $_.TryStart.Offset -le $retire[0].Offset -and $_.TryEnd.Offset -gt $retire[0].Offset}).Count -eq 1) 'One failing line must not protect the others'
}finally{$assembly.Dispose()}

# Run the matching rules from the compiled assembly.
$null=[Reflection.Assembly]::LoadFrom((Join-Path $Managed 'Unity.Mathematics.dll'))
$mod=[Reflection.Assembly]::LoadFrom($Dll)
$policy=$mod.GetType('MedianGrassReplacement.Systems.SignalHidePolicy',$true)
$flags=[Reflection.BindingFlags]'Static,NonPublic,Public'
function F3($x,$y,$z){[Unity.Mathematics.float3]::new($x,$y,$z)}
function Match($offset,$signals,$claimed){$list=[Collections.Generic.List[Unity.Mathematics.float3]]::new();foreach($s in $signals){$list.Add($s)};$set=[Collections.Generic.HashSet[int]]::new();foreach($c in $claimed){$null=$set.Add($c)};$policy.GetMethod('Match',$flags).Invoke($null,@($offset,$list,$set))}
$owns=$policy.GetMethod('Owns',$flags);$pole=$policy.GetMethod('SharesPole',$flags)
foreach($v in 0..5){Assert ($owns.Invoke($null,@([byte]$v)) -eq ($v -in 3,4)) "Wrong owner for stop value $v"}
$corners=@((F3 8 0 8),(F3 -8 0 8),(F3 -8 0 -8),(F3 8 0 -8))
foreach($i in 0..3){Assert ((Match $corners[$i] $corners @()) -eq $i) "Light $i not found again"}
Assert ((Match (F3 9 0 7) $corners @()) -eq 0) 'A slightly moved light was not found again'
Assert ((Match (F3 0 0 0) $corners @()) -eq -1) 'A removed light must not hide another one'
Assert ((Match (F3 11.01 0 8) $corners @()) -eq -1) 'Match distance exceeded'
$pair=@((F3 8 0 8),(F3 8.2 0 8))
Assert ((Match (F3 8 0 8) $pair @(0)) -eq 1) 'Two saved lights must claim two signals'
Assert ((Match (F3 8 0 8) $pair @(0,1)) -eq -1) 'A claimed signal was reused'
Assert ((Match (F3 8 5 8) $corners @()) -eq 0) 'Height changes must not lose a light'
Assert ($pole.Invoke($null,@((F3 1 0 1),(F3 1.5 6 1)))) 'Heads on one pole must hide together'
Assert (!$pole.Invoke($null,@((F3 1 0 1),(F3 2 0 1)))) 'Separate poles must stay separate'
"PASS $passed hidden-light and lost-owner checks"
