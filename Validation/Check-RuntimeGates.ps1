param([Parameter(Mandatory=$true)][string]$Dll, [string]$Managed)
# Runtime gate rules (Systems/ReviewedRuntime.cs), read from the built assembly:
# - a reviewed game version is read from Game.Version.current (the game's own
#   version), not from the store package or Application.version;
# - saves accept the same releases as every other gate, so both save entry
#   points (paint hold, marking retention) must keep their per-save check that
#   the native serializer still skips Disabled entities and that Hidden is
#   not a serializable component;
# - the local install's Game, Entities and Core modules are a listed row.
# Read-only.
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
if(-not $Managed){$Managed=[Environment]::GetEnvironmentVariable('CSII_MANAGEDPATH','User')}
if(-not $Managed){$Managed='C:/Program Files (x86)/Steam/steamapps/common/Cities Skylines II/Cities2_Data/Managed'}
$m=[Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $Dll))
$failures=New-Object System.Collections.Generic.List[string]
function Calls($method,$type,$name){ foreach($i in $method.Body.Instructions){ $o=$i.Operand; if($o -is [Mono.Cecil.MethodReference] -and $o.DeclaringType.Name -eq $type -and $o.Name -eq $name){ return $true } }; return $false }
$runtime=$m.GetType('MedianGrassReplacement.Systems.ReviewedRuntime')
if(-not $runtime){ throw 'ReviewedRuntime not found' }
$read=$runtime.Methods | Where-Object Name -eq 'ReadVersion'
if(-not $read -or -not (Calls $read 'Version' 'get_shortVersion')){ $failures.Add('ReadVersion must read Game.Version.current.shortVersion') }
if($read -and (Calls $read 'Application' 'get_version')){ $failures.Add('ReadVersion must not use Application.version') }
$profile=($m.GetType('MedianGrassReplacement.Systems.MarkingSerializationProfile').Methods | Where-Object Name -eq 'Matches')
if(-not (Calls $profile 'ReviewedRuntime' 'Release')){ $failures.Add('MarkingSerializationProfile must accept reviewed releases through ReviewedRuntime.Release') }
$query=$m.GetType('MedianGrassReplacement.Systems.MarkingSerializationQuery')
$supports=$query.Methods | Where-Object Name -eq 'Supports'
if(-not $supports -or -not (Calls $supports 'MarkingSerializationQuery' 'HiddenNotSaved')){ $failures.Add('MarkingSerializationQuery.Supports must check that Hidden is not serializable') }
$save=$m.GetType('MedianGrassReplacement.Systems.GeneratedVisualSaveSystem')
foreach($name in 'PlanPaintHold','BeginMarkingRetention'){
  $me=$save.Methods | Where-Object Name -eq $name
  if(-not $me){ $failures.Add("GeneratedVisualSaveSystem.$name missing"); continue }
  if(-not (Calls $me 'MarkingSerializationProfile' 'get_Supported') -and -not ($me.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.FieldReference] -and $_.Operand.Name -eq 'Supported' -and $_.Operand.DeclaringType.Name -eq 'MarkingSerializationProfile' })){ $failures.Add("$name must check MarkingSerializationProfile.Supported") }
  if(-not (Calls $me 'MarkingSerializationQuery' 'Supports')){ $failures.Add("$name must verify the native serializer at each save (MarkingSerializationQuery.Supports)") }
}
# The local install is a listed row.
$ids=foreach($f in 'Game.dll','Unity.Entities.dll','Colossal.Core.dll'){ $x=[Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $Managed $f)); "$($x.Mvid)"; $x.Dispose() }
$strings=New-Object System.Collections.Generic.HashSet[string]
foreach($me in $runtime.Methods){ if($me.HasBody){ foreach($i in $me.Body.Instructions){ if($i.OpCode.Code -eq 'Ldstr'){ [void]$strings.Add("$($i.Operand)") } } } }
foreach($id in $ids){ if(-not $strings.Contains($id)){ $failures.Add("local module $id is not a listed row") } }
$m.Dispose()
if($failures.Count){ $failures | ForEach-Object { "FAIL: $_" }; exit 1 }
"PASS RuntimeGates: version from Game.Version.current; saves on the same releases with the per-save serializer and Hidden checks in both entry points; local install listed."
