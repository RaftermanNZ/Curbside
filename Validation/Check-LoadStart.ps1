param([Parameter(Mandatory=$true)][string]$Dll)
# Load-start rules (Systems/CityLoadStart.cs), read from the built assembly:
# - each early-starting system resets at preload, starts at OnGameLoaded only
#   through CityLoadStart.StartEarly (the game disables a system whose
#   OnGameLoaded throws; StartEarly catches and defers to loading complete),
#   and starts or retries at OnGameLoadingComplete through AtLoadingComplete;
# - every system that stops itself on an error does so through
#   ErrorRecovery.Fail, so a stop while the loading screen is up gets one
#   fresh start after load (Check-ErrorRecovery covers the next-load restart);
# - loading-screen work uses one shared per-frame allowance of at most 16 ms;
# - junction paint waits for curb lines after a load.
# Read-only.
$ErrorActionPreference='Stop'
Add-Type -Path (Join-Path $env:LOCALAPPDATA 'Programs/ILSpy/Mono.Cecil.dll')
$m=[Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $Dll))
$failures=New-Object System.Collections.Generic.List[string]
function Calls($method,$type,$name){ if(-not $method -or -not $method.HasBody){ return $false }; foreach($i in $method.Body.Instructions){ $o=$i.Operand; if($o -is [Mono.Cecil.MethodReference] -and $o.DeclaringType.Name -eq $type -and $o.Name -eq $name){ return $true } }; return $false }
function Method($type,$name){ $type.Methods | Where-Object Name -eq $name | Select-Object -First 1 }
$start=$m.GetType('MedianGrassReplacement.Systems.CityLoadStart')
if(-not $start){ throw 'CityLoadStart not found' }
$early=Method $start 'StartEarly'
if(-not $early -or $early.Body.ExceptionHandlers.Count -eq 0){ $failures.Add('CityLoadStart.StartEarly must catch exceptions') }
$frame=$start.Fields | Where-Object Name -eq 'LoadingFrameMs'
if(-not $frame -or [double]$frame.Constant -gt 16){ $failures.Add('LoadingFrameMs must be at most 16 ms') }
$mark=Method $start 'MarkStopped'
if(-not $mark -or -not ($mark.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.FieldReference] -and $_.Operand.Name -eq '_started' })){ $failures.Add('CityLoadStart.MarkStopped must give the loading-complete retry only to a system that already started this load (a failed reset stays paused)') }
if(-not (Calls (Method $start 'Over') 'CityLoadStart' 'get_Loading')){ $failures.Add('CityLoadStart.Over must apply the extra allowance only while loading') }
$users=@($m.Types | ForEach-Object { $_ } | Where-Object { $_.Fields | Where-Object { $_.Name -eq '_cityStart' -and $_.FieldType.Name -eq 'CityLoadStart' } })
foreach($t in $users){
  if(-not (Calls (Method $t 'OnGamePreload') 'ErrorRecovery' 'Reset')){ $failures.Add("$($t.Name).OnGamePreload must reset its load start") }
  $loaded=Method $t 'OnGameLoaded'
  if(-not (Calls $loaded 'CityLoadStart' 'StartEarly')){ $failures.Add("$($t.Name).OnGameLoaded must start through StartEarly") }
  if(Calls $loaded $t.Name 'StartCity'){ $failures.Add("$($t.Name).OnGameLoaded must not call StartCity outside StartEarly") }
  if(-not (Calls (Method $t 'OnGameLoadingComplete') 'CityLoadStart' 'AtLoadingComplete')){ $failures.Add("$($t.Name).OnGameLoadingComplete must start or retry through AtLoadingComplete") }
}
if($users.Count -ne 13){ $failures.Add("expected 13 early-starting systems, found $($users.Count)") }
foreach($name in 'CurbLineEmissionSystem','FixedParkingSystem','IntersectionPaintSystem','JunctionMarkingSystem','DecalVisibilitySystem','VisualPowerlineSystem','StreetLightingSystem'){
  $t=$m.GetType("MedianGrassReplacement.Systems.$name")
  $reported=$false; foreach($me in $t.Methods){ if(Calls $me 'ErrorRecovery' 'Fail'){ $reported=$true } }
  if(-not $reported){ $failures.Add("$name must stop on an error through ErrorRecovery.Fail") }
}
$paint=$m.GetType('MedianGrassReplacement.Systems.IntersectionPaintSystem')
if(-not (Calls (Method $paint 'UpdateMeasured') 'CurbLineEmissionSystem' 'get_CatchingUp')){ $failures.Add('Junction paint must wait for curb lines after a load') }
$m.Dispose()
if($failures.Count){ $failures | ForEach-Object { "FAIL LoadStart: $_" }; exit 1 }
"PASS LoadStart: $($users.Count) systems start behind the loading screen through a guarded early start, retry once after an error stop while loading, share a 16 ms loading allowance; junction paint waits for curb lines."
