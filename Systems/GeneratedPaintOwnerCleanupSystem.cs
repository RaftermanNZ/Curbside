using System;
using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    internal static class GeneratedPaintOwnerPolicy
    {
        internal static bool Retire(bool exists, bool deleted, bool hasPrefab)
            => !exists || deleted || !hasPrefab;
    }

    // GroundHeightSystem's lane iterator reads the owner's PrefabRef directly.
    // Generated markings and decorative cables are not in native SubLane buffers, so native road deletion
    // cannot be relied on to retire it with its road/node. Evict only our paint
    // before the terrain job, rather than waiting for marking emission in phase 5.
    public partial class GeneratedPaintOwnerCleanupSystem : GameSystemBase
    {
        private EntityQuery _paint, _networkChanges;
        private readonly Dictionary<Entity, bool> _ownerStatus = new Dictionary<Entity, bool>();
        private readonly ManagedWorkIndex<Entity,Entity> _index=new ManagedWorkIndex<Entity,Entity>();
        private readonly List<Entity> _work=new List<Entity>(), _audit=new List<Entity>(64);
        private readonly HashSet<Entity> _copiedOwners = new HashSet<Entity>();
        private readonly List<Entity> _lostOwners = new List<Entity>();
        private bool _initialized, _swept, _reported;
        private int _edgeOrder, _nodeOrder;
        private GeneratedLaneOwnerHistory _laneOwners;
        internal void Track(Entity entity,Entity owner)
        {
            // Cache managed IDs only, never a system state or borrowed ECS view.
            // A lifecycle replacement invalidates this ledger in OnDestroy.
            if (_laneOwners == null || !_laneOwners.IsActive)
                _laneOwners = World.GetOrCreateSystemManaged<VisualLifecycleSystem>().LaneOwners;
            _laneOwners.Remember(entity, owner);
            _index.Add(owner,entity);
        }
        internal void Untrack(Entity entity)=>_index.Remove(entity);
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose,GameMode mode)
        {_index.Clear();_work.Clear();_audit.Clear();_copiedOwners.Clear();_lostOwners.Clear();_initialized=false;_swept=false;base.OnGamePreload(purpose,mode);}
        protected override void OnDestroy(){_laneOwners=null;_copiedOwners.Clear();_index.Clear();base.OnDestroy();}

        protected override void OnCreate()
        {
            base.OnCreate();
            _paint = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Lane>() },
                Any = new[] { ComponentType.ReadOnly<MGRCurbMarking>(), ComponentType.ReadOnly<MGRIntersectionPaint>(),ComponentType.ReadOnly<MGRSignalWire>(),ComponentType.ReadOnly<MGRVisualPowerlineRuntime>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
                // Lines held out of a save file are disabled for a few frames.
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            _networkChanges = GetEntityQuery(
                new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Edge>() },
                    Any = new[] { ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>() }
                },
                new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Node>() },
                    Any = new[] { ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>() }
                });
        }

        protected override void OnUpdate()
        {
            long started=ModDiagnostics.RuntimeCosts.Begin();
            try{UpdatePerformanceCore();}finally{ModDiagnostics.RuntimeCosts.End("GeneratedPaintOwnerCleanupSystem",started);}
        }
        private void UpdatePerformanceCore()
        {
            // Keep working while a save is pending. Paint stays alive through a
            // save and tools still apply in the frames around the serializer, so
            // a road removed then would leave paint with a destroyed owner.
            if(_paint.IsEmpty){_index.Clear();_initialized=false;_swept=false;return;}
            // The tags show owners changed this frame. An owner destroyed before
            // this system saw its tag shows only as a changed road/node set, and
            // terrain-only edits reach GroundHeightSystem without any tag.
            int edgeOrder=EntityManager.GetComponentOrderVersion<Edge>(), nodeOrder=EntityManager.GetComponentOrderVersion<Node>();
            bool sweep=!_swept||edgeOrder!=_edgeOrder||nodeOrder!=_nodeOrder;
            if(!sweep&&_networkChanges.IsEmptyIgnoreFilter)return;
            // Public ECS APIs below join the component types they access.
            _ownerStatus.Clear();
            int removed = 0;
            // One bootstrap covers pre-existing entities. New visuals register
            // their managed IDs through GeneratedVisualLifecycle.Track.
            if(!_initialized)
            {
                using(var entities=_paint.ToEntityArray(Allocator.Temp))
                using(var owners=_paint.ToComponentDataArray<Owner>(Allocator.Temp))
                    for(int i=0;i<entities.Length;i++)Track(entities[i],owners[i].m_Owner);
                _initialized=true;
            }
            using(var owners=_networkChanges.ToEntityArray(Allocator.Temp)) CollectMaintenanceWork(owners);
            if(sweep)CollectLostOwners();
            bool complete=true;
            foreach(var entity in _work)
            {
                // One bad actor must not leave the others in the lane tree.
                try{if(RetireIfLost(entity)&&removed++<8&&ModDiagnostics.TraceBuffer.Enabled)ModDiagnostics.TraceBuffer.Record("paint.ownerRemoved","paint="+entity);}
                catch(Exception error)
                {
                    complete=false;
                    if(!_reported){_reported=true;Mod.Log.Warn(error,"Could not retire generated paint "+entity+"; it will be retried.");}
                }
            }
            // Record the sweep only when it finished, so a failure is retried.
            if(sweep&&complete){_edgeOrder=edgeOrder;_nodeOrder=nodeOrder;_swept=true;}
            else if(!complete)_swept=false;
            _ownerStatus.Clear();
            if (removed > 0) Mod.Log.Info("Retired " + removed + " generated paint lanes before ground-height update: road/node owner removed or unavailable.");
        }

        private bool RetireIfLost(Entity entity)
        {
            if(!EntityManager.Exists(entity)||EntityManager.HasComponent<Deleted>(entity)||!EntityManager.HasComponent<Owner>(entity)){_index.Remove(entity);return false;}
            Entity owner=EntityManager.GetComponentData<Owner>(entity).m_Owner;
            Track(entity,owner); // Preserve the observed old owner before refreshing the index.
            if(!_ownerStatus.TryGetValue(owner,out bool retire))
            {
                bool exists=EntityManager.Exists(owner);
                retire=GeneratedPaintOwnerPolicy.Retire(exists,exists&&EntityManager.HasComponent<Deleted>(owner),exists&&EntityManager.HasComponent<PrefabRef>(owner));
                _ownerStatus[owner]=retire;
            }
            if(!retire)return false;
            GeneratedVisualLifecycle.Retire(World,entity);
            return true;
        }

        // One lookup per distinct owner, not per line. The main loop re-reads
        // each actor's current owner before retiring anything.
        private void CollectLostOwners()
        {
            _lostOwners.Clear();
            foreach(var owner in _index.Owners)
                if(!_copiedOwners.Contains(owner)&&!EntityManager.HasComponent<PrefabRef>(owner))_lostOwners.Add(owner);
            foreach(var owner in _lostOwners)_index.CopyOwner(owner,_work);
            _lostOwners.Clear();
        }

        internal void CollectMaintenanceWork(NativeArray<Entity> owners)
        {
            _work.Clear(); _audit.Clear(); _copiedOwners.Clear();
            foreach (var owner in owners)
                if (_copiedOwners.Add(owner)) _index.CopyOwner(owner, _work);
            if (_work.Count == 0) _index.Rotate(_audit, 64);
            else _index.RotateExceptOwners(_audit, 64, _copiedOwners);
            _work.AddRange(_audit);
        }
    }
}
