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
    public struct MGRPendingVisualRegistration : IComponentData { }

    internal static partial class GeneratedVisualLifecycle
    {
        internal static void RetireSaveBatch(World world,NativeArray<Entity> entities)
        {
            RetireSaveBatch(world, entities, world.GetExistingSystemManaged<VisualLifecycleSystem>()?.LaneOwners);
        }

        // A null history means the caller owns release of all recorded IDs.
        // Preview cleanup also has already-destroyed actors outside this array.
        internal static void RetireSaveBatch(World world, NativeArray<Entity> entities, GeneratedLaneOwnerHistory historyToRelease)
        {
            UnregisterBatch(world, entities);
            MarkRetiredBatch(world, entities, historyToRelease);
        }

        private static void UnregisterBatch(World world, NativeArray<Entity> entities)
        {
            var em=world.EntityManager;
            // Finish both tree-access scopes before structural changes. The
            // entity array is an owned snapshot, not an ECS buffer/chunk view.
            int firstObject = 0;
            while (firstObject < entities.Length && (!em.Exists(entities[firstObject]) || !em.HasComponent<Game.Objects.Transform>(entities[firstObject]))) firstObject++;
            var objects=firstObject < entities.Length ? world.GetExistingSystemManaged<Game.Objects.SearchSystem>() : null;
            if(objects!=null)
            {
                var tree=objects.GetStaticSearchTree(false,out var jobs);jobs.Complete();
                for (int i = firstObject; i < entities.Length; i++)
                    if (em.Exists(entities[i]) && em.HasComponent<Game.Objects.Transform>(entities[i])) tree.TryRemove(entities[i]);
            }
            int firstLane = 0;
            while (firstLane < entities.Length && (!em.Exists(entities[firstLane]) || !em.HasComponent<Game.Net.Lane>(entities[firstLane]))) firstLane++;
            var lanes=firstLane < entities.Length ? world.GetExistingSystemManaged<Game.Net.SearchSystem>() : null;
            if(lanes!=null)
            {
                var tree=lanes.GetLaneSearchTree(false,out var jobs);jobs.Complete();
                for (int i = firstLane; i < entities.Length; i++)
                    if (em.Exists(entities[i]) && em.HasComponent<Game.Net.Lane>(entities[i])) tree.TryRemove(entities[i]);
            }
        }

        private static void MarkRetiredBatch(World world, NativeArray<Entity> entities, GeneratedLaneOwnerHistory historyToRelease)
        {
            var em = world.EntityManager;
            using(var deleted=new NativeList<Entity>(entities.Length,Allocator.Temp))
            {
                var cleanup = world.GetExistingSystemManaged<GeneratedPaintOwnerCleanupSystem>();
                foreach(var entity in entities){cleanup?.Untrack(entity);if(em.Exists(entity)&&!em.HasComponent<Deleted>(entity))deleted.Add(entity);}
                if(deleted.Length>0)em.AddComponent(deleted.AsArray(),ComponentType.ReadWrite<Deleted>());
            }
            if (historyToRelease != null) foreach (var entity in entities) historyToRelease.Forget(entity);
        }

        // FlushPending already completed culling/effect readers. Use an owned ID
        // snapshot, finish both search-tree scopes, detach grouped memberships,
        // then tag Deleted. No borrowed view survives a structural change.
        internal static void RetireQueuedBatch(World world, HashSet<Entity> queued, GeneratedLaneOwnerHistory history)
        {
            if (queued.Count == 0) return;
            if (queued.Count == 1)
            {
                foreach (var entity in queued) RetireNow(world, entity);
                return;
            }
            var manager = world.EntityManager;
            var save = Mod.Saving ? world.GetExistingSystemManaged<GeneratedVisualSaveSystem>() : null;
            using (var actors = new NativeList<Entity>(queued.Count, Allocator.Temp))
            {
                foreach (var entity in queued)
                {
                    if (Mod.Saving && manager.Exists(entity) && save?.CompletedEarlyRetirement(entity) == true) continue;
                    actors.Add(entity);
                }
                if (actors.Length == 0) return;
                var snapshot = actors.AsArray();
                UnregisterBatch(world, snapshot);
                DetachSaveLanes(world, snapshot);
                MarkRetiredBatch(world, snapshot, history);
            }
        }

        internal static ComponentType[] Tags() => new[] { ComponentType.ReadOnly<MGRCurbMarking>(), ComponentType.ReadOnly<MGRIntersectionPaint>(), ComponentType.ReadOnly<MGRVisualPowerlineRuntime>(), ComponentType.ReadOnly<MGRSignalWire>(), ComponentType.ReadOnly<MGRSignalLuminaireRuntime>() };

        internal static void Track(World world, Entity entity)
        {
            if(world.EntityManager.HasComponent<Lane>(entity)&&world.EntityManager.HasComponent<Owner>(entity))world.GetOrCreateSystemManaged<GeneratedPaintOwnerCleanupSystem>().Track(entity,world.EntityManager.GetComponentData<Owner>(entity).m_Owner);
            if (!world.EntityManager.HasComponent<MGRPendingVisualRegistration>(entity)) world.EntityManager.AddComponent<MGRPendingVisualRegistration>(entity);
        }

        internal static void Unregister(World world, Entity entity)
        {
            var manager = world.EntityManager;
            if (!manager.Exists(entity)) return;
            if (manager.HasComponent<Game.Objects.Transform>(entity))
            {
                var search = world.GetExistingSystemManaged<Game.Objects.SearchSystem>();
                if (search != null) { var tree = search.GetStaticSearchTree(false, out var jobs); jobs.Complete(); tree.TryRemove(entity); }
            }
            if (manager.HasComponent<Lane>(entity))
            {
                var search = world.GetExistingSystemManaged<Game.Net.SearchSystem>();
                if (search != null) { var tree = search.GetLaneSearchTree(false, out var jobs); jobs.Complete(); tree.TryRemove(entity); }
            }
        }

        internal static void Retire(World world, Entity entity)
        {
            world.GetExistingSystemManaged<GeneratedPaintOwnerCleanupSystem>()?.Untrack(entity);
            // A foreign deletion can leave recorded membership to detach even
            // after the actor itself is gone. Keep its exact entity version.
            world.GetExistingSystemManaged<VisualLifecycleSystem>()?.Retire(entity);
        }

        internal static void RetireDefinition(World world, Entity entity, Entity original)
        {
            world.GetExistingSystemManaged<VisualLifecycleSystem>()?.RetireDefinition(entity, original);
        }

        internal static void RetireForSerialization(World world, Entity entity) { RetireNow(world,entity); }

        internal static void RetireNow(World world, Entity entity)
        {
            var manager = world.EntityManager;
            var history = world.GetExistingSystemManaged<VisualLifecycleSystem>()?.LaneOwners;
            if (!manager.Exists(entity))
            {
                DetachGeneratedLaneMembership(world, entity, history);
                history?.Forget(entity);
                return;
            }
            if (Mod.Saving && world.GetExistingSystemManaged<GeneratedVisualSaveSystem>()?.CompletedEarlyRetirement(entity) == true) return;
            world.GetExistingSystemManaged<GeneratedPaintOwnerCleanupSystem>()?.Untrack(entity);
            Unregister(world, entity);
            manager.CompleteAllTrackedJobs();
            // A generated lane can have been picked up by a native reference
            // pass. Remove that membership too, before the child is destroyed.
            DetachGeneratedLaneMembership(world, entity, history);
            if (!manager.HasComponent<Deleted>(entity)) manager.AddComponent<Deleted>(entity);
            history?.Forget(entity);
        }
    }

    public partial class GeneratedVisualRegistrationSystem : GameSystemBase
    {
        private EntityQuery pending, spatial;
        private static readonly ComponentTypeSet RegistrationFlags = new ComponentTypeSet(
            ComponentType.ReadWrite<Created>(), ComponentType.ReadWrite<Updated>());
        protected override void OnCreate()
        {
            base.OnCreate();
            pending = GetEntityQuery(ComponentType.ReadOnly<MGRPendingVisualRegistration>(), ComponentType.Exclude<Deleted>());
            spatial = GetEntityQuery(ComponentType.ReadOnly<MGRPendingSpatialUpdate>());
        }

        protected override void OnUpdate()
        {
            if(Mod.Saving)return;
            World.GetExistingSystemManaged<NativeCrosswalkDragSystem>()?.PublishPreview();
            World.GetExistingSystemManaged<NativeSignalProjectionSystem>()?.RunIfWork();
            World.GetExistingSystemManaged<NativePaintProjectionSystem>()?.RunIfWork();
            // Complete native crossing-key handoff before committed marking readers.
            // No pending handoff means a managed count check only.
            World.GetExistingSystemManaged<CrosswalkVisualSystem>()?.FinishNetworkRefresh();
            World.GetOrCreateSystemManaged<VisualLifecycleSystem>().RepairDefinitionReferences();
            if(pending.IsEmptyIgnoreFilter&&spatial.IsEmptyIgnoreFilter)return;
            { CompleteDependency(); Dependency = default; }
            using (var entities = pending.ToEntityArray(Allocator.Temp)) foreach (var entity in entities)
            {
                if (EntityManager.HasComponent<Owner>(entity))
                {
                    var owner = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                    if (!EntityManager.Exists(owner) || EntityManager.HasComponent<Deleted>(owner) || !EntityManager.HasComponent<PrefabRef>(owner))
                    {
                        GeneratedVisualLifecycle.RetireNow(World, entity);
                        continue;
                    }
                }
                GeneratedVisualLifecycle.Unregister(World, entity);
                bool created = EntityManager.HasComponent<Created>(entity);
                bool updated = EntityManager.HasComponent<Updated>(entity);
                if (!created && !updated) EntityManager.AddComponent(entity, RegistrationFlags);
                else if (!created) EntityManager.AddComponent<Created>(entity);
                else if (!updated) EntityManager.AddComponent<Updated>(entity);
                EntityManager.RemoveComponent<MGRPendingVisualRegistration>(entity);
            }
            using (var entities = spatial.ToEntityArray(Allocator.Temp)) foreach (var entity in entities)
            {
                if (!EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Updated>(entity)) EntityManager.AddComponent<Updated>(entity);
                EntityManager.RemoveComponent<MGRPendingSpatialUpdate>(entity);
            }
        }
    }

    // Serialization can purge Deleted entities without a rendering frame. Include
    // visuals already deleted by a network edit, not just our active dictionaries.
    public partial class GeneratedVisualSaveSystem : GameSystemBase,Game.Serialization.IPreSerialize
    {
        private EntityQuery _visuals;
        private readonly System.Collections.Generic.HashSet<Entity> earlyRetired = new System.Collections.Generic.HashSet<Entity>();
        internal void PrepareBeforeSaveFrame()
        {
            { CompleteDependency(); Dependency = default; }
            serializerScopeOpen = false; // A failed earlier save never ends this one's guard.
            earlyRetired.Clear();
            ClearEarlyCompletion();
            PlanPaintHold();
            // The paint hold supersedes the narrower road-line retention.
            if(!paintHoldPlanned)BeginMarkingRetention();
            string kinds;
            using(var snapshot=_visuals.ToEntityArray(Allocator.Temp))
            using(var candidates=new NativeList<Entity>(snapshot.Length,Allocator.Temp))
            {
                CopyRetirementCandidates(snapshot,candidates);
                kinds=DescribeRetirement(candidates.AsArray());
                RetireEarlyMarkingCandidates(candidates.AsArray());
            }
            Mod.Log.Info("Save visual retirement queued before native GPU-frame wait: count="+earlyRetired.Count+kinds);
        }
        // Which kinds leave the scene at save start (empty when nothing does).
        private string DescribeRetirement(NativeArray<Entity> entities)
        {
            if(entities.Length==0)return "";
            int preview=0,temp=0,paint=0,wires=0,poles=0,lamps=0,other=0;
            foreach(var entity in entities)
            {
                if(!EntityManager.Exists(entity)){other++;continue;}
                if(EntityManager.HasComponent<MGRTemporaryPreviewPaint>(entity))preview++;
                else if(EntityManager.HasComponent<Game.Tools.Temp>(entity))temp++;
                else if(EntityManager.HasComponent<MGRCurbMarking>(entity)||EntityManager.HasComponent<MGRIntersectionPaint>(entity))paint++;
                else if(EntityManager.HasComponent<MGRSignalWire>(entity))wires++;
                else if(EntityManager.HasComponent<MGRVisualPowerlineRuntime>(entity))poles++;
                else if(EntityManager.HasComponent<MGRSignalLuminaireRuntime>(entity))lamps++;
                else other++;
            }
            return " (previewActors="+preview+" tempPaint="+temp+" paint="+paint+" signalWires="+wires+" powerlines="+poles+" lamps="+lamps+" other="+other+")";
        }
        private void RetireEarlyMarkingCandidates(NativeArray<Entity> entities)
        {
            GeneratedVisualLifecycle.DetachSaveLanes(World,entities);
            GeneratedVisualLifecycle.RetireSaveBatch(World,entities);
            RecordEarlyCompletion(entities);
            foreach(var entity in entities)earlyRetired.Add(entity);
        }
        internal void EndSaveWindow(){earlyRetired.Clear();ClearEarlyCompletion();EndMarkingRetention();EndPaintHold();}
        internal bool RetiredEarly(Entity entity)=>earlyRetired.Contains(entity);
        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose,GameMode mode){ _recovery.Reset(this, () => { ForgetPaintHold();earlyRetired.Clear();ClearEarlyCompletion();EndMarkingRetention(); }); base.OnGamePreload(purpose,mode); }
        internal void AuditRetirement()
        {
            var renderer=World.GetExistingSystemManaged<Game.Rendering.PreCullingSystem>();
            if(renderer==null||earlyRetired.Count==0)return;
            var records=renderer.GetCullingData(true,out var readers);readers.Complete();int pending=0;
            for(int i=0;i<records.Length;i++)if(earlyRetired.Contains(records[i].m_Entity)&&(records[i].m_Flags&Game.Rendering.PreCullingFlags.Deleted)==0)pending++;
            Mod.Log.Info("Save native retirement audit: tracked="+earlyRetired.Count+" culling records without Deleted="+pending+"; native culling data unchanged.");
            if(pending!=0)Mod.Log.Warn("Save retirement did not fully drain before serialization; lifecycle safety remains unverified.");
        }
        protected override void OnCreate()
        {
            base.OnCreate();
            _visuals=GetEntityQuery(new EntityQueryDesc {Any=new[]{ComponentType.ReadOnly<MGRCurbMarking>(),ComponentType.ReadOnly<MGRIntersectionPaint>(),ComponentType.ReadOnly<MGRVisualPowerlineRuntime>(),ComponentType.ReadOnly<MGRSignalWire>(),ComponentType.ReadOnly<MGRSignalLuminaireRuntime>(),ComponentType.ReadOnly<MGRTemporaryPreviewPaint>()}});
            CreateHoldQueries();
        }
        protected override void OnUpdate(){}
        public void PreSerialize(Colossal.Serialization.Entities.Context context)
        {
            { CompleteDependency(); Dependency = default; }
            // Held paint becomes Disabled here, so the sweep below (default
            // query options) leaves it alone.
            HoldPaint();
            // Keep the final sweep for late visuals and actors revived since
            // early retirement. Only skip IDs we retired and still own as Deleted.
            ValidateMarkingRetention();
            using(var snapshot=_visuals.ToEntityArray(Allocator.Temp))
            using(var candidates=new NativeList<Entity>(snapshot.Length,Allocator.Temp))
            {
                CopyRetirementCandidates(snapshot,candidates);
                RetireFinalMarkingCandidates(candidates.AsArray());
            }
        }
        private void RetireFinalMarkingCandidates(NativeArray<Entity> entities)
        {
            using(var pending=new NativeList<Entity>(entities.Length,Allocator.Temp))
            {
                // Native reference passes can reattach an early-retired lane
                // during the save-frame wait. Recheck membership for every ID,
                // including its recorded old owner, at this final boundary.
                GeneratedVisualLifecycle.DetachSaveLanes(World,entities,earlyLaneOwners);
                foreach(var entity in entities)
                    if(!CompletedEarlyRetirement(entity))pending.Add(entity);
                if(pending.Length>0)GeneratedVisualLifecycle.RetireSaveBatch(World,pending.AsArray());
            }
        }
    }

    // Native road regeneration can retire our entities too. Remove their
    // search entries; normal rendering deletion remains game-owned.
    public partial class GeneratedVisualRetirementSystem : GameSystemBase
    {
        private EntityQuery _deleted;
        protected override void OnCreate()
        {
            base.OnCreate();
            // Preview light copies are never tracked; native ToolClear deletes them.
            _deleted=GetEntityQuery(new EntityQueryDesc {All=new[]{ComponentType.ReadOnly<Deleted>()},Any=new[]{ComponentType.ReadOnly<MGRCurbMarking>(),ComponentType.ReadOnly<MGRIntersectionPaint>(),ComponentType.ReadOnly<MGRVisualPowerlineRuntime>(),ComponentType.ReadOnly<MGRSignalWire>(),ComponentType.ReadOnly<MGRSignalLuminaireRuntime>(),ComponentType.ReadOnly<MGRTemporaryPreviewPaint>()},None=new[]{ComponentType.ReadOnly<MGRPreviewSignalClone>()}});
            RequireForUpdate(_deleted);
        }
        protected override void OnUpdate()
        {
            if(Mod.Saving)return;{ CompleteDependency(); Dependency = default; }
            using(var entities=_deleted.ToEntityArray(Allocator.Temp))foreach(var entity in entities)GeneratedVisualLifecycle.Retire(World,entity);
        }
    }

}
