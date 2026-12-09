using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using NetNode = Game.Net.Node;
using NetEdge = Game.Net.Edge;
using ObjectTransform = Game.Objects.Transform;
using SubObject = Game.Objects.SubObject;

namespace MedianGrassReplacement.Systems
{
    // Runtime-only tag on a preview copy of a committed signal or street light.
    // Not serialized; retired with the other preview actors before a save.
    public struct MGRPreviewSignalClone : IComponentData { }

    // Tool previews hide the committed road or node they replace. Curbside's
    // replacement paint (restyled centerlines, lined crosswalks) follows its
    // owner's Hidden tag (IntersectionPaintSystem.MaintainReplacement) unless
    // a preview keeps the committed presentation. The retired paint projection
    // used to provide that; this system replaces it without per-actor work.
    //
    // A Burst job looks at each Temp road/node that native generation created
    // or reused this frame. When the Temp copy keeps the committed shape (same
    // prefab, curve and footprint), or is one piece of a native split preview,
    // the committed owner is "kept": its Curbside paint stays visible where it
    // already is, which is exactly where the preview draws the road. The native
    // Temp copies of the replaced vanilla lines are hidden by
    // PreviewOwnerHideSystem. No committed entity or saved component is
    // written here.
    //
    // Signals and street lights (Curbside preview mode): native hides the
    // committed children of a hidden owner, and the Temp copy regenerates
    // plain native lights, so Curbside's moved/restyled signals vanish. For a
    // kept owner whose preview is not an upgrade (an upgrade may add or remove
    // lights), this job copies each committed light the player sees into a
    // Temp actor through ModificationBarrier4B, and PreviewOwnerHideSystem
    // hides that owner's native Temp lights. Native ToolClearSystem deletes the
    // copies; before an apply the boundary removes Temp so they never commit.
    //
    // The kept sets live for one preview generation and are cleared at the
    // native apply/clear boundary.
    public partial class PreviewKeptOwnerSystem : GameSystemBase
    {
        private const float PositionTolerance = 0.05f, BoundsTolerance = 0.1f;

        [BurstCompile]
        private struct KeepJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeList<Entity> Candidates;
            [ReadOnly] public ComponentLookup<Temp> Temps;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<Deleted> DeletedTags;
            [ReadOnly] public ComponentLookup<Game.Tools.Hidden> HiddenTags;
            [ReadOnly] public ComponentLookup<NetEdge> Edges;
            [ReadOnly] public ComponentLookup<NetNode> Nodes;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public ComponentLookup<EdgeGeometry> EdgeGeometries;
            [ReadOnly] public ComponentLookup<NodeGeometry> NodeGeometries;
            [ReadOnly] public ComponentLookup<ObjectTransform> Transforms;
            [ReadOnly] public ComponentLookup<ObjectData> ObjectDefinitions;
            [ReadOnly] public ComponentLookup<TrafficLightData> TrafficLightDefinitions;
            [ReadOnly] public ComponentLookup<StreetLightData> StreetLightDefinitions;
            [ReadOnly] public ComponentLookup<Game.Objects.TrafficLight> TrafficLights;
            [ReadOnly] public ComponentLookup<Game.Objects.StreetLight> StreetLights;
            [ReadOnly] public ComponentLookup<PseudoRandomSeed> Seeds;
            [ReadOnly] public ComponentLookup<MGRSuppressedSignal> SuppressedSignals;
            [ReadOnly] public ComponentLookup<MGRHiddenStreetLight> HiddenLights;
            [ReadOnly] public ComponentLookup<RDCHiddenDecal> HiddenDecals;
            [ReadOnly] public BufferLookup<SubObject> SubObjects;
            public NativeParallelHashSet<Entity>.ParallelWriter Kept;
            public NativeParallelHashSet<Entity>.ParallelWriter KeptSignals;
            public EntityCommandBuffer.ParallelWriter Commands;
            public bool CopySignals;

            // Copy each committed light the player sees as a Temp actor, built
            // like FarSideLightSystem's generated lamps (free-standing object).
            private void CopyLights(int index, Entity original)
            {
                if (!SubObjects.HasBuffer(original)) return;
                var children = SubObjects[original];
                for (int i = 0; i < children.Length; i++)
                {
                    var child = children[i].m_SubObject;
                    if (!Committed(child) || !Transforms.HasComponent(child)) continue;
                    var prefab = Prefabs[child].m_Prefab;
                    bool light = TrafficLights.HasComponent(child) || StreetLights.HasComponent(child)
                        || LightDefinitionOf(prefab, TrafficLightDefinitions, StreetLightDefinitions);
                    if (!light || SuppressedSignals.HasComponent(child) || HiddenLights.HasComponent(child) || HiddenDecals.HasComponent(child)) continue;
                    if (!ObjectDefinitions.HasComponent(prefab)) continue;
                    var archetype = ObjectDefinitions[prefab].m_Archetype;
                    if (!archetype.Valid) continue;
                    var copy = Commands.CreateEntity(index, archetype);
                    Commands.SetComponent(index, copy, new PrefabRef(prefab));
                    Commands.SetComponent(index, copy, Transforms[child]);
                    Commands.RemoveComponent<Owner>(index, copy);
                    Commands.RemoveComponent<Game.Objects.Relative>(index, copy);
                    Commands.RemoveComponent<Game.Objects.NetObject>(index, copy);
                    if (TrafficLights.HasComponent(child)) Commands.AddComponent(index, copy, TrafficLights[child]);
                    if (StreetLights.HasComponent(child)) Commands.AddComponent(index, copy, StreetLights[child]);
                    if (Seeds.HasComponent(child)) Commands.AddComponent(index, copy, Seeds[child]);
                    Commands.AddComponent(index, copy, new Temp { m_Original = Entity.Null, m_Flags = TempFlags.Select });
                    Commands.AddComponent<MGRTemporaryPreviewPaint>(index, copy);
                    Commands.AddComponent<MGRPreviewSignalClone>(index, copy);
                    Commands.AddComponent<Created>(index, copy);
                    Commands.AddComponent<Updated>(index, copy);
                }
            }

            private bool Committed(Entity entity)
                => entity != Entity.Null && Prefabs.HasComponent(entity) && !Temps.HasComponent(entity) && !DeletedTags.HasComponent(entity);

            // Native split previews create new Temp edges with no original; the
            // split node names the original edge (Temp.m_Original).
            private Entity SplitOriginal(Entity owner)
            {
                if (!Edges.HasComponent(owner)) return Entity.Null;
                var edge = Edges[owner];
                if (Temps.HasComponent(edge.m_Start)) { var o = Temps[edge.m_Start].m_Original; if (Committed(o) && Edges.HasComponent(o)) return o; }
                if (Temps.HasComponent(edge.m_End)) { var o = Temps[edge.m_End].m_Original; if (Committed(o) && Edges.HasComponent(o)) return o; }
                return Entity.Null;
            }

            private static bool Near(float3 a, float3 b) => math.distancesq(a, b) <= PositionTolerance * PositionTolerance;

            private static bool SameBounds(Bounds3 a, Bounds3 b)
                => math.all(math.abs(a.min - b.min) <= BoundsTolerance) && math.all(math.abs(a.max - b.max) <= BoundsTolerance);

            // The preview keeps the committed shape: committed paint still fits.
            private bool Unchanged(Entity owner, Entity original)
            {
                if (Prefabs[owner].m_Prefab != Prefabs[original].m_Prefab) return false;
                if (Edges.HasComponent(owner))
                {
                    if (!Edges.HasComponent(original) || !Curves.HasComponent(owner) || !Curves.HasComponent(original)) return false;
                    var a = Curves[owner].m_Bezier; var b = Curves[original].m_Bezier;
                    if (!Near(a.a, b.a) || !Near(a.b, b.b) || !Near(a.c, b.c) || !Near(a.d, b.d)) return false;
                    if (EdgeGeometries.HasComponent(owner) && EdgeGeometries.HasComponent(original)
                        && !SameBounds(EdgeGeometries[owner].m_Bounds, EdgeGeometries[original].m_Bounds)) return false;
                    return true;
                }
                if (Nodes.HasComponent(owner))
                {
                    if (!Nodes.HasComponent(original) || !Near(Nodes[owner].m_Position, Nodes[original].m_Position)) return false;
                    if (NodeGeometries.HasComponent(owner) && NodeGeometries.HasComponent(original)
                        && !SameBounds(NodeGeometries[owner].m_Bounds, NodeGeometries[original].m_Bounds)) return false;
                    return true;
                }
                return false;
            }

            public void Execute(int index)
            {
                var owner = Candidates[index];
                if (!Temps.HasComponent(owner) || !Prefabs.HasComponent(owner)) return;
                var temp = Temps[owner];
                if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel | TempFlags.Hidden)) != 0) return;
                var original = temp.m_Original;
                if (!Committed(original))
                {
                    original = SplitOriginal(owner);
                    if (original == Entity.Null) return;
                }
                else if (!Unchanged(owner, original)) return;
                if (!HiddenTags.HasComponent(original)) return;
                Kept.Add(original);
                // Once per committed owner per preview generation.
                if (CopySignals && (temp.m_Flags & (TempFlags.Upgrade | TempFlags.Replace)) == 0 && KeptSignals.Add(original))
                    CopyLights(index, original);
            }
        }

        private ToolSystem tools;
        private ModificationBarrier4B barrier;
        private EntityQuery candidates, copies;
        private NativeParallelHashSet<Entity> kept, keptSignals;
        private JobHandle lastJob;

        protected override void OnCreate()
        {
            base.OnCreate();
            tools = World.GetOrCreateSystemManaged<ToolSystem>();
            barrier = World.GetOrCreateSystemManaged<ModificationBarrier4B>();
            kept = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);
            keptSignals = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);
            copies = GetEntityQuery(ComponentType.ReadOnly<MGRPreviewSignalClone>());
            // Only Temp roads/nodes native generation created or reused this
            // frame; a steady hover has none, so the system is idle.
            var lifecycle = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() };
            var none = new[] { ComponentType.ReadOnly<Deleted>() };
            candidates = GetEntityQuery(
                new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<NetEdge>() }, Any = lifecycle, None = none },
                new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<NetNode>() }, Any = lifecycle, None = none });
        }

        // Crosswalk drag included: proposal crossings are hidden by
        // IntersectionPaintSystem through the drag system regardless.
        private bool Allowed()
        {
            var tool = tools.activeTool;
            return tool != null && NativeSignalProjectionPolicy.AllowsPreviewHelper(tool.toolID);
        }

        internal static bool CurbsideMode => Mod.Settings?.CurbsidePreviews == true;

        internal static bool LightDefinitionOf(Entity prefab, ComponentLookup<TrafficLightData> traffic, ComponentLookup<StreetLightData> street)
            => traffic.HasComponent(prefab) || street.HasComponent(prefab);

        // The previous frame's object-hide job reads keptSignals.
        private void CompleteReaders() => World.GetExistingSystemManaged<PreviewOwnerHideSystem>()?.CompleteJobs();

        protected override void OnUpdate()
        {
            if (Mod.Saving || candidates.IsEmptyIgnoreFilter || !Allowed()) return;
            CompleteReaders();
            lastJob.Complete();
            // Parallel writers cannot grow; reserve for every candidate this pass.
            int count = candidates.CalculateEntityCountWithoutFiltering();
            int needed = kept.Count() + count;
            if (kept.Capacity < needed) kept.Capacity = math.max(needed, kept.Capacity * 2);
            needed = keptSignals.Count() + count;
            if (keptSignals.Capacity < needed) keptSignals.Capacity = math.max(needed, keptSignals.Capacity * 2);
            var owners = candidates.ToEntityListAsync(Allocator.TempJob, Dependency, out var listed);
            var handle = new KeepJob
            {
                Candidates = owners,
                Temps = GetComponentLookup<Temp>(true),
                Prefabs = GetComponentLookup<PrefabRef>(true),
                DeletedTags = GetComponentLookup<Deleted>(true),
                HiddenTags = GetComponentLookup<Game.Tools.Hidden>(true),
                Edges = GetComponentLookup<NetEdge>(true),
                Nodes = GetComponentLookup<NetNode>(true),
                Curves = GetComponentLookup<Curve>(true),
                EdgeGeometries = GetComponentLookup<EdgeGeometry>(true),
                NodeGeometries = GetComponentLookup<NodeGeometry>(true),
                Transforms = GetComponentLookup<ObjectTransform>(true),
                ObjectDefinitions = GetComponentLookup<ObjectData>(true),
                TrafficLightDefinitions = GetComponentLookup<TrafficLightData>(true),
                StreetLightDefinitions = GetComponentLookup<StreetLightData>(true),
                TrafficLights = GetComponentLookup<Game.Objects.TrafficLight>(true),
                StreetLights = GetComponentLookup<Game.Objects.StreetLight>(true),
                Seeds = GetComponentLookup<PseudoRandomSeed>(true),
                SuppressedSignals = GetComponentLookup<MGRSuppressedSignal>(true),
                HiddenLights = GetComponentLookup<MGRHiddenStreetLight>(true),
                HiddenDecals = GetComponentLookup<RDCHiddenDecal>(true),
                SubObjects = GetBufferLookup<SubObject>(true),
                Kept = kept.AsParallelWriter(),
                KeptSignals = keptSignals.AsParallelWriter(),
                Commands = barrier.CreateCommandBuffer().AsParallelWriter(),
                CopySignals = CurbsideMode
            }.Schedule(owners, 8, listed);
            owners.Dispose(handle);
            barrier.AddJobHandleForProducer(handle);
            lastJob = handle;
            Dependency = handle;
        }

        // Main-thread reader (IntersectionPaintSystem visibility maintenance).
        internal bool Keeps(Entity owner)
        {
            if (!kept.IsCreated) return false;
            lastJob.Complete();
            return !kept.IsEmpty && kept.Contains(owner);
        }

        // PreviewOwnerHideSystem's object job: owners whose native Temp lights
        // are replaced by copies of the committed ones.
        internal NativeParallelHashSet<Entity> SignalOwners(out JobHandle ready)
        {
            ready = lastJob;
            return keptSignals;
        }

        // Native apply/clear boundary: the preview generation ends. Clear:
        // ToolClearSystem deletes the copies with every other Temp actor.
        // Apply (a click, not a hover frame): remove Temp from the copies and
        // any Temp children native generated under them, so ApplyObjectsSystem
        // can never commit one, then delete them.
        internal void Release(bool applying)
        {
            CompleteReaders();
            lastJob.Complete();
            if (kept.IsCreated) kept.Clear();
            if (keptSignals.IsCreated) keptSignals.Clear();
            if (!applying || copies.IsEmptyIgnoreFilter) return;
            var retire = new System.Collections.Generic.List<Entity>();
            var seen = new System.Collections.Generic.HashSet<Entity>();
            using (var actors = copies.ToEntityArray(Allocator.Temp))
                foreach (var actor in actors) if (seen.Add(actor)) retire.Add(actor);
            for (int i = 0; i < retire.Count && i < 4096; i++)
            {
                if (!EntityManager.Exists(retire[i]) || !EntityManager.HasBuffer<SubObject>(retire[i])) continue;
                var children = EntityManager.GetBuffer<SubObject>(retire[i], true);
                for (int c = 0; c < children.Length; c++)
                {
                    var child = children[c].m_SubObject;
                    if (EntityManager.Exists(child) && EntityManager.HasComponent<Temp>(child) && seen.Add(child)) retire.Add(child);
                }
            }
            using (var all = new NativeArray<Entity>(retire.ToArray(), Allocator.Temp))
            {
                EntityManager.RemoveComponent(all, ComponentType.ReadWrite<Temp>());
                EntityManager.AddComponent(all, ComponentType.ReadWrite<Deleted>());
            }
        }

        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        // A loaded city reuses entity IDs.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _recovery.Reset(this, () =>
            {
                lastJob.Complete();
                CompleteReaders();
                if (kept.IsCreated) kept.Clear();
                if (keptSignals.IsCreated) keptSignals.Clear();
            });
        }

        protected override void OnDestroy()
        {
            CompleteReaders();
            lastJob.Complete();
            if (kept.IsCreated) kept.Dispose();
            if (keptSignals.IsCreated) keptSignals.Dispose();
            base.OnDestroy();
        }
    }
}
