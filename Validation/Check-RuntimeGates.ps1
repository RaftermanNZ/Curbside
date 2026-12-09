param([Parameter(Mandatory=$true)][string]$Dll, [string]$Managed)
# Runtime gate rules (Systems/ReviewedRuntime.cs), read from the built assembly:
# - a reviewed game version is read from Game.Version.current (the game's own
#   version), not from the store package or Application.version;
# - save content (MarkingSerializationProfile) uses ExactRelease and nothing
#   else does, so other compilations of a reviewed version save on the
#   general path;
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
$exactCallers=@()
foreach($t in $m.GetTypes()){ foreach($me in $t.Methods){ if($me.HasBody -and (Calls $me 'ReviewedRuntime' 'ExactRelease') -and $t.Name -ne 'ReviewedRuntime'){ $exactCallers+="$($t.Name).$($me.Name)" } } }
if(@($exactCallers) -join ',' -ne 'MarkingSerializationProfile.Matches'){ $failures.Add("ExactRelease callers must be MarkingSerializationProfile.Matches only, found: $($exactCallers -join ', ')") }
$profile=($m.GetType('MedianGrassReplacement.Systems.MarkingSerializationProfile').Methods | Where-Object Name -eq 'Matches')
if(Calls $profile 'ReviewedRuntime' 'Release'){ $failures.Add('MarkingSerializationProfile must not accept version-only releases') }
# The local install is a listed row.
$ids=foreach($f in 'Game.dll','Unity.Entities.dll','Colossal.Core.dll'){ $x=[Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $Managed $f)); "$($x.Mvid)"; $x.Dispose() }
$strings=New-Object System.Collections.Generic.HashSet[string]
foreach($me in $runtime.Methods){ if($me.HasBody){ foreach($i in $me.Body.Instructions){ if($i.OpCode.Code -eq 'Ldstr'){ [void]$strings.Add("$($i.Operand)") } } } }
foreach($id in $ids){ if(-not $strings.Contains($id)){ $failures.Add("local module $id is not a listed row") } }
$m.Dispose()
if($failures.Count){ $failures | ForEach-Object { "FAIL: $_" }; exit 1 }
"PASS RuntimeGates: version from Game.Version.current; save content on exact modules only (MarkingSerializationProfile); local install listed."
