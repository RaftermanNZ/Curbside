using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    // Only the render layers differ. Routing data and the managed prefab identity
    // remain those of the original crossing. Never hide/delete a pedestrian lane.
    internal static class CrosswalkVisualPolicy
    {
        internal static NetLaneGeometryData WithoutPaint(NetLaneGeometryData data)
        { data.m_GameLayers=0; data.m_EditorLayers=0; return data; }
    }

    // Runtime-only marker: this committed crossing's native zebra is hidden by
    // Curbside. Not serialized (no ISerializable/IEmptySerializable), so saves
    // are unchanged. Excluded from native LaneHiddenSystem reveal.
    public struct MGRSuppressedCrossing : IComponentData { }

    public partial class CrosswalkVisualSystem : GameSystemBase
    {
        private readonly Dictionary<Entity,Entity> _copies=new Dictionary<Entity,Entity>();
        private readonly Dictionary<Entity,Entity> _reverse=new Dictionary<Entity,Entity>();
        private readonly HashSet<Entity> _sources=new HashSet<Entity>();
        private readonly HashSet<Entity> _previewSources=new HashSet<Entity>();
        // Committed lanes currently referencing a private copy. Committed
        // crossings are hidden with Game.Tools.Hidden instead, so this is only
        // non-empty for in-memory state left by an older suppression path.
        private readonly HashSet<Entity> _clonedSources=new HashSet<Entity>();
        private EntityQuery _references, _networkChanges, _suppressed;
        protected override void OnCreate()
        {
            base.OnCreate();
            _networkChanges=GetEntityQuery(new EntityQueryDesc{All=new[]{ComponentType.ReadOnly<Updated>()},Any=new[]{ComponentType.ReadOnly<Game.Net.Edge>(),ComponentType.ReadOnly<Game.Net.Node>()}});
            _references=GetEntityQuery(new EntityQueryDesc{All=new[]{ComponentType.ReadOnly<PrefabRef>()},Options=EntityQueryOptions.IncludeDisabledEntities|EntityQueryOptions.IncludePrefab});
            _suppressed=GetEntityQuery(ComponentType.ReadOnly<MGRSuppressedCrossing>());
        }
        protected override void OnUpdate() { }
        internal Entity Original(Entity prefab) => _reverse.TryGetValue(prefab,out var original)?original:prefab;
        private void Change(Entity source,Entity prefab)
        {
            if(_reverse.ContainsKey(prefab)&&!EntityManager.HasComponent<Game.Tools.Temp>(source))_clonedSources.Add(source);else _clonedSources.Remove(source);
            NativeVisualInvalidation.SetPrefab(World,source,prefab);
            NativePaintProjectionSystem.SourceChanged(World,source);
        }
        private bool OwnerHidden(Entity source)
            => EntityManager.HasComponent<Owner>(source) && EntityManager.HasComponent<Game.Tools.Hidden>(EntityManager.GetComponentData<Owner>(source).m_Owner);
        private void RenderChanged(Entity entity)
        {
            if(!EntityManager.HasComponent<BatchesUpdated>(entity))EntityManager.AddComponent<BatchesUpdated>(entity);
            NativePaintProjectionSystem.SourceChanged(World,entity);
        }
        // Hide the committed crossing's zebra with the native render-only tag.
        // The lane keeps its native prefab, so native lane matching, routing and
        // saves see an ordinary crossing; no per-frame prefab handoff is needed.
        internal void Suppress(Entity source)
        {
            if(!EntityManager.Exists(source)||!EntityManager.HasComponent<Game.Net.PedestrianLane>(source)||!EntityManager.HasComponent<PrefabRef>(source))return;
            if((EntityManager.GetComponentData<Game.Net.PedestrianLane>(source).m_Flags&PedestrianLaneFlags.Crosswalk)==0)return;
            var current=EntityManager.GetComponentData<PrefabRef>(source).m_Prefab;
            if(EntityManager.HasComponent<Game.Tools.Temp>(source))
            {
                // Preview actors keep the render-definition path.
                if(_reverse.ContainsKey(current)){TrackSource(source);return;}
                if(!EntityManager.HasComponent<NetLaneGeometryData>(current))return;
                TrackSource(source);
                Change(source,SuppressedDefinition(current));
                return;
            }
            // In-memory state from the previous path: return to the native prefab first.
            if(_reverse.TryGetValue(current,out var native)){if(!EntityManager.Exists(native))return;Change(source,native);current=native;}
            if(!EntityManager.HasComponent<NetLaneGeometryData>(current))return;
            TrackSource(source);
            bool changed=false;
            if(!EntityManager.HasComponent<MGRSuppressedCrossing>(source)){EntityManager.AddComponent<MGRSuppressedCrossing>(source);changed=true;}
            if(!EntityManager.HasComponent<Game.Tools.Hidden>(source)){EntityManager.AddComponent<Game.Tools.Hidden>(source);changed=true;}
            if(changed)RenderChanged(source);
        }
        internal bool IsSuppressed(Entity source)=>EntityManager.Exists(source)&&EntityManager.HasComponent<MGRSuppressedCrossing>(source);
        private Entity SuppressedDefinition(Entity current)
        {
            if(!_copies.TryGetValue(current,out var copy))
            {
                copy=EntityManager.Instantiate(current);
                World.GetOrCreateSystemManaged<VisualLifecycleSystem>().TrackDefinition(copy,current,"committed-crosswalk");
                EntityManager.AddComponent<MGRPrivateVisualPrefab>(copy);
                if(EntityManager.HasComponent<Created>(copy))EntityManager.RemoveComponent<Created>(copy);
                if(EntityManager.HasComponent<Updated>(copy))EntityManager.RemoveComponent<Updated>(copy);
                if(EntityManager.HasComponent<PrefabData>(copy))EntityManager.SetComponentEnabled<PrefabData>(copy,false);
                EntityManager.SetComponentData(copy,CrosswalkVisualPolicy.WithoutPaint(EntityManager.GetComponentData<NetLaneGeometryData>(current)));
                _copies.Add(current,copy);_reverse.Add(copy,current);
            }
            return copy;
        }
        internal void RestoreSource(Entity source)
        {
            if(EntityManager.Exists(source)&&EntityManager.HasComponent<PrefabRef>(source))
            {
                var current=EntityManager.GetComponentData<PrefabRef>(source).m_Prefab;
                if(_reverse.TryGetValue(current,out var original)&&EntityManager.Exists(original))Change(source,original);
            }
            if(EntityManager.Exists(source)&&EntityManager.HasComponent<MGRSuppressedCrossing>(source))
            {
                EntityManager.RemoveComponent<MGRSuppressedCrossing>(source);
                // A hidden parent keeps native ownership of the tag; native
                // LaneHiddenSystem reveals the lane with its parent.
                if(EntityManager.HasComponent<Game.Tools.Hidden>(source)&&!OwnerHidden(source))EntityManager.RemoveComponent<Game.Tools.Hidden>(source);
                if(!EntityManager.HasComponent<Deleted>(source))RenderChanged(source);
            }
            _sources.Remove(source);_sourceOwners.Remove(source);_clonedSources.Remove(source);
        }
        internal void SuppressPreview(Entity source)
        {
            Suppress(source);if(_sources.Contains(source))_previewSources.Add(source);
        }
        internal bool HasPreviewReferences => _previewSources.Count != 0;
        internal void RestorePreviewReferences()
        {
            if(_previewSources.Count==0)return;{ CompleteDependency(); Dependency = default; }
            foreach(var source in _previewSources)RestoreSource(source);
            _previewSources.Clear();
        }
        internal void RestoreForNetworkUpdate()
        {
            BeginNetworkRefresh();
        }
        internal void RestoreAll()
        {
            if(_copies.Count==0&&_suppressed.IsEmptyIgnoreFilter){_clonedSources.Clear();return;}
            if(ModDiagnostics.TraceBuffer.Enabled)ModDiagnostics.TraceBuffer.Record("crosswalk.restoreAll","definitions="+_copies.Count+" sources="+_sources.Count);
            { CompleteDependency(); Dependency = default; }
            // Save/disposal only. Reveal every Curbside-hidden committed crossing.
            if(!_suppressed.IsEmptyIgnoreFilter)
                using(var hidden=_suppressed.ToEntityArray(Allocator.Temp))foreach(var entity in hidden)RestoreSource(entity);
            if(_copies.Count!=0)
            {
                // Also find references copied by native temp or road
                // regeneration jobs, not just the originally selected lanes.
                using(var refs=_references.ToEntityArray(Allocator.Temp))foreach(var entity in refs)RestoreSource(entity);
                foreach(var copy in _copies.Values)GeneratedVisualLifecycle.RetireDefinition(World, copy, _reverse[copy]);
            }
            _copies.Clear();_reverse.Clear();_sources.Clear();_previewSources.Clear();_sourceOwners.Clear();_networkRestored.Clear();_clonedSources.Clear();
        }
        // Save with the paint hold: no private copy may reach the file, but
        // committed crossings stay hidden by the native render-only tag (not
        // saved). Copies are only referenced by preview actors or by state
        // from the retired copy path; hand those back to the native prefab.
        internal void ReleaseCopiesForSave()
        {
            if(_copies.Count==0){_clonedSources.Clear();return;}
            { CompleteDependency(); Dependency = default; }
            // Every entity with a prefab: read the references in bulk.
            using(var refs=_references.ToEntityArray(Allocator.Temp))
            using(var prefabs=_references.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            for(int i=0;i<refs.Length;i++)
            {
                var entity=refs[i];var current=prefabs[i].m_Prefab;
                if(!_reverse.ContainsKey(current)||!EntityManager.Exists(entity))continue;
                if(_reverse.TryGetValue(current,out var original)&&EntityManager.Exists(original))Change(entity,original);
            }
            foreach(var copy in _copies.Values)GeneratedVisualLifecycle.RetireDefinition(World, copy, _reverse[copy]);
            _copies.Clear();_reverse.Clear();_previewSources.Clear();_clonedSources.Clear();
        }
        protected override void OnDestroy(){RestoreAll();base.OnDestroy();}
    }
    public partial class CrosswalkVisualRestoreSystem : GameSystemBase
    {
        protected override void OnUpdate()
        { if(!Mod.Saving)World.GetOrCreateSystemManaged<CrosswalkVisualSystem>().RestoreForNetworkUpdate(); }
    }
}
