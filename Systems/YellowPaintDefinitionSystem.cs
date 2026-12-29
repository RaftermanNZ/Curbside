using System;

using System.Collections.Generic;

using Game;

using Game.Prefabs;

using Unity.Collections;

using Unity.Entities;

namespace MedianGrassReplacement.Systems

{

 // Finds the game's own unconditional line definitions. Curbside used to add
 // recoloured copies here, in Modification5. The game initializes a prefab only
 // while it still has Created, in PrefabUpdate at the start of the frame, and
 // clears Created at the end of the same frame, so those copies kept an empty
 // lane archetype: never drawn, and a crash when an asset browser placed one.

 public partial class YellowPaintDefinitionSystem : GameSystemBase

 {

  private PrefabSystem _prefabs;private EntityQuery _geometry;

  private int _count=-1,_scans,_sourceCount,_meshCount;
  internal string DiscoveryStatus=>"scans="+_scans+" geometry="+_count+" sources="+_sourceCount+" meshes="+_meshCount;

  private Entity _nativeSolid,_nativeDoubleYellow,_nativeWhite,_nativeDoubleWhite,_nativeDashed;
  internal Entity Divider=>ReadyEntity(_nativeDashed);
  internal Entity VanillaDivider=>Divider;
  internal Entity Explicit(byte style,bool yellow)
  {
   return ReadyEntity(yellow?(style==2?_nativeDoubleYellow:_nativeSolid):(style==2?_nativeDoubleWhite:_nativeWhite));
  }
  private Entity ReadyEntity(Entity entity)=>entity!=Entity.Null&&EntityManager.HasComponent<NetLaneGeometryData>(entity)&&EntityManager.HasComponent<NetLaneArchetypeData>(entity)&&EntityManager.GetComponentData<NetLaneArchetypeData>(entity).m_LaneArchetype.Valid?entity:Entity.Null;

  // No recoloured copy of an arbitrary native line exists. Callers keep the
  // source paint or use the Explicit/Divider definitions above.
  internal Entity WhiteVariant(Entity source)=>Entity.Null;
  internal Entity Variant(Entity source)=>Entity.Null;
  protected override void OnCreate(){base.OnCreate();_prefabs=World.GetOrCreateSystemManaged<PrefabSystem>();_geometry=GetEntityQuery(ComponentType.ReadOnly<PrefabData>(),ComponentType.ReadOnly<NetLaneGeometryData>(),ComponentType.ReadOnly<NetLaneArchetypeData>(),ComponentType.Exclude<MGRPrivateVisualPrefab>());}
  protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose,GameMode mode){ base.OnGamePreload(purpose,mode); _cityStart.Reset(this, () => { _count=-1;catalogDeferred=false; }); }
  private readonly CityLoadStart _cityStart = new CityLoadStart();
        protected override void OnGameLoaded(Colossal.Serialization.Entities.Context serializationContext) { base.OnGameLoaded(serializationContext); _cityStart.StartEarly(GetType().Name, () => StartCity(serializationContext.purpose, CityLoadStart.Mode)); }
        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode) { base.OnGameLoadingComplete(purpose, mode); if (_cityStart.AtLoadingComplete(this)) StartCity(purpose, mode); }
        private void StartCity(Colossal.Serialization.Entities.Purpose purpose, GameMode mode){_count=-1;catalogDeferred=false;Enabled=true;}

  private bool catalogDeferred;
  internal void EnsureCurrentCatalog() { if (catalogDeferred) RefreshDefinitions(true); }
  protected override void OnUpdate() { try { RefreshDefinitions(false); } catch (System.Exception error) { _cityStart.Fail(this, error, "Yellow paint definitions stopped."); } }
  private void RefreshDefinitions(bool required)
  {
   if(Mod.Saving)return;
   if (!required && _count >= 0 && !CatalogQueryReadiness.Ready(_geometry))
   { catalogDeferred = true; return; }
   catalogDeferred = false;

   int count=_geometry.CalculateEntityCount();if(count==_count)return;_count=count;_scans++;

   int sources=0;var meshes=new HashSet<string>(StringComparer.Ordinal);

   using(var entities=_geometry.ToEntityArray(Allocator.Temp))foreach(var entity in entities)

   {

    if(!_prefabs.TryGetPrefab<NetLaneGeometryPrefab>(entity,out var prefab)||prefab==null||prefab.m_Meshes==null||prefab.name.StartsWith("MGR ",StringComparison.Ordinal))continue;
    // Asset origin is not a paint capability. Runtime-loaded game definitions may
    // not report isBuiltin. Never clone a definition that also routes traffic.
    if(!EntityManager.HasComponent<NetLaneData>(entity)||(EntityManager.GetComponentData<NetLaneData>(entity).m_Flags&(LaneFlags.Road|LaneFlags.Parking|LaneFlags.Pedestrian|LaneFlags.Track|LaneFlags.Master))!=0)continue;

    sources++;foreach(var info in prefab.m_Meshes)if(info?.m_Mesh!=null)meshes.Add(info.m_Mesh.name);
    // Native, unconditional paint is usable immediately. Never substitute a single stripe for a requested double stripe.
    if(NodeLinePolicy.IsLineGeometry(prefab)&&prefab.m_Meshes.Length==1)
    {
     var info=prefab.m_Meshes[0];
     if(info?.m_Mesh!=null&&!info.m_RequireSafe&&!info.m_RequireClear&&!info.m_RequireEditor&&!info.m_RequireLevelCrossing&&!info.m_RequireTrackCrossing&&!info.m_RequireLeftHandTraffic&&!info.m_RequireRightHandTraffic)
     {
      switch(info.m_Mesh.name)
      {
       case "Yellow Solid Line Mesh":_nativeSolid=entity;break;
       case "Yellow Double Solid Line Mesh":_nativeDoubleYellow=entity;break;
       case "White Solid Line Mesh":_nativeWhite=entity;break;
       case "White Double Solid Line Mesh":_nativeDoubleWhite=entity;break;
       case "White Dashed Line Mesh":_nativeDashed=entity;break;
      }
     }
    }

   }

   _sourceCount=sources;_meshCount=meshes.Count;
  }
 }
}
