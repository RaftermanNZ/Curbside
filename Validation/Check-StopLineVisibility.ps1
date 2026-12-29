param([Parameter(Mandatory)][string]$Dll,[string]$Managed='C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed')
$ErrorActionPreference='Stop'
# Hidden stop lines, lost paint owners and edits made during a save.
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
$Dll=(Resolve-Path -LiteralPath $Dll).Path
$assembly=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($Dll)
function Assert($condition,$message){if(!$condition){throw $message};$script:passed++}
$passed=0
try{
 $types=$assembly.MainModule.Types
 function Body($type,$method){,@((($types|Where-Object Name -eq $type).Methods|Where-Object Name -eq $method|Select-Object -First 1).Body.Instructions)}
 function Calls($body,$name){@($body|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq $name})}

 $reads=Body CurbLineEmissionSystem ReadStopMarks
 Assert ((Calls $reads Hides).Count -eq 2) 'Stop line extensions must know about hidden stop lines at both ends'
 $approach=Body CurbLineEmissionSystem AddApproach
 Assert (@($approach|Where-Object {$_.OpCode.Code -eq 'Ldfld' -and $_.Operand.Name -eq 'Hidden'}).Count -eq 1) 'Curbside must not paint the extension of a hidden stop line'
 Assert ((Calls (Body JunctionMarkingSystem ShouldHide) HidesStopLine).Count -eq 1) 'Hidden stop lines are not applied'
 Assert ((Calls (Body JunctionMarkingSystem HidesStopLine) IsStopDefinition).Count -eq 1) 'Only stop lines may be hidden on roads'
 $core=Body JunctionMarkingSystem UpdatePerformanceCore;$work=@(Calls $core AddStopLineWork);$recheck=@(Calls $core RecheckHiddenOwners)
 Assert ($work.Count -eq 1 -and $recheck.Count -eq 1 -and $work[0].Offset -lt $recheck[0].Offset) 'Roads with hidden stop lines must be collected before lines are rechecked'
 Assert ((Calls (Body ApproachStopTool ApplyDragTarget) Owns).Count -eq 1) 'Placing a stop sign must keep hidden stop lines'
 foreach($name in 'SetAll','SetApproach'){Assert ((Calls (Body StopLineVisibility $name) get_Saving).Count -eq 1) "$name must wait for a save"}
 $helper=$types|Where-Object Name -eq StopLineVisibility
 Assert (@($helper.Methods|Where-Object HasBody|ForEach-Object {$_.Body.Instructions}|Where-Object {$_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'SetComponentData'}).Count -eq 0) 'Hiding stop lines must not change lanes, signals or priorities'
 Assert (@($types|Where-Object Name -match '^Signal(Hide|Visibility)').Count -eq 0) 'The traffic light hiding tools were removed'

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

# Values saved by the tools. 0.7.3 and earlier skip anything above 2.
$null=[Reflection.Assembly]::LoadFrom((Join-Path $Managed 'Unity.Mathematics.dll'))
$mod=[Reflection.Assembly]::LoadFrom($Dll)
$owns=$mod.GetType('MedianGrassReplacement.Systems.StopLineHidePolicy',$true).GetMethod('Owns',[Reflection.BindingFlags]'Static,NonPublic,Public')
foreach($v in 0..5){Assert ($owns.Invoke($null,@([byte]$v)) -eq ($v -in 3,4)) "Wrong owner for stop value $v"}
"PASS $passed stop line and lost-owner checks"
