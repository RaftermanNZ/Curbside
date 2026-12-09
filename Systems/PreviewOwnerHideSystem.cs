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
using CarLane = Game.Net.CarLane;
using ParkingLane = Game.Net.ParkingLane;
using TrackLane = Game.Net.TrackLane;
using PedestrianLane = Game.Net.PedestrianLane;
using SubLane = Game.Net.SubLane;
using ObjectTransform = Game.Objects.Transform;
using SubObject = Game.Objects.SubObject;

namespace MedianGrassReplacement.Systems
{
    // Runtime-only marker (FarSideLightSystem): this committed native traffic
    // light or junction lamp is suppressed by Curbside. Not serialized.
    public struct MGRSuppressedSignal : IComponentData { }

    // Tool previews (road, building and bulldozer, both preview modes).
    //
    // Native tools regenerate the lanes and secondary objects of every road/node
    // they touch as Temp copies. Those copies carry no Curbside state, so the
    // markings, crossings, arrows/speed decals and street lamps the player hid
    // reappear for as long as the preview lasts. Matching each copy to its
    // committed counterpart fails exactly when the preview reshapes the owner.
    //
    // This system decides from the committed owner instead: right after native
    // generation, parallel Burst jobs look at each new or reused Temp marking,
    // crossing or object, follow its owner's Temp.m_Original to the committed
    // road/node, and read that owner's committed children:
    //   * native link to a committed child -> that child's Curbside hide decides;
    //   * else the nearest committed child of the same definition within a small
    //     tolerance decides;
    //   * else, for markings only, hide when every committed lane of that
    //     definition on the owner is Curbside-hidden (owner-wide rule).
    // Lights of an owner whose committed lights PreviewKeptOwnerSystem copied
    // are hidden as well. Only the render-only TempFlags.Hidden bit on the Temp
    // actor changes, plus the native BatchesUpdated tag for a reused actor
    // (through the native ModificationBarrier5) so the renderer re-reads it. No
    // committed entity and no saved component is written. No full-world job sync.
    public partial class PreviewOwnerHideSystem : GameSystemBase
    {
        private const float LineTolerance = 1.0f, CrossingTolerance = 2.0f, ObjectTolerance = 1.0f;

        [BurstCompile]
        private struct LaneHideJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeList<Entity> Actors;
            [NativeDisableParallelForRestriction] public ComponentLookup<Temp> Temps;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Created> CreatedTags;
            [ReadOnly] public ComponentLookup<BatchesUpdated> BatchTags;
            [ReadOnly] public ComponentLookup<PedestrianLane> Pedestrians;
            [ReadOnly] public ComponentLookup<CarLane> Cars;
            [ReadOnly] public ComponentLookup<ParkingLane> Parking;
            [ReadOnly] public ComponentLookup<TrackLane> Tracks;
            [ReadOnly] public ComponentLookup<MGRReplacedPaint> Replaced;
            [ReadOnly] public ComponentLookup<MGRHiddenJunctionLine> JunctionHidden;
            [ReadOnly] public ComponentLookup<MGRSuppressedCrossing> SuppressedCrossings;
            [ReadOnly] public ComponentLookup<Edge> EdgeData;
            [ReadOnly] public BufferLookup<SubLane> SubLanes;
            public NativeParallelHashSet<Entity>.ParallelWriter Hidden;
            public EntityCommandBuffer.ParallelWriter Commands;

            private bool Committed(Entity entity)
                => entity != Entity.Null && Prefabs.HasComponent(entity) && !Temps.HasComponent(entity) && !Deleted.HasComponent(entity);

            private bool Marked(Entity lane, bool crossing)
                => crossing ? SuppressedCrossings.HasComponent(lane) : JunctionHidden.HasComponent(lane) || Replaced.HasComponent(lane);

            private static float EndpointDistance(Bezier4x3 a, Bezier4x3 b)
                => math.min(math.max(math.distance(a.a, b.a), math.distance(a.d, b.d)),
                            math.max(math.distance(a.a, b.d), math.distance(a.d, b.a)));

            // A split piece's lane is a sub-section of the committed lane: both
            // of its ends lie along the committed curve.
            private static float AlongDistance(Bezier4x3 piece, Bezier4x3 committed)
                => math.max(MathUtils.Distance(committed.xz, piece.a.xz, out float _), MathUtils.Distance(committed.xz, piece.d.xz, out float _));

            // Native split previews create new Temp edges with no original; the
            // split node names the original edge (Temp.m_Original).
            private Entity SplitOriginal(Entity owner)
            {
                if (!EdgeData.HasComponent(owner)) return Entity.Null;
                var edge = EdgeData[owner];
                if (Temps.HasComponent(edge.m_Start)) { var o = Temps[edge.m_Start].m_Original; if (Committed(o) && EdgeData.HasComponent(o)) return o; }
                if (Temps.HasComponent(edge.m_End)) { var o = Temps[edge.m_End].m_Original; if (Committed(o) && EdgeData.HasComponent(o)) return o; }
                return Entity.Null;
            }

            public void Execute(int index)
            {
                var lane = Actors[index];
                if (!Temps.HasComponent(lane) || !Owners.HasComponent(lane) || !Prefabs.HasComponent(lane) || !Curves.HasComponent(lane)) return;
                var temp = Temps[lane];
                if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel | TempFlags.Hidden)) != 0) return;
                bool crossing = Pedestrians.HasComponent(lane);
                if (crossing ? (Pedestrians[lane].m_Flags & PedestrianLaneFlags.Crosswalk) == 0
                    : Cars.HasComponent(lane) || Parking.HasComponent(lane) || Tracks.HasComponent(lane)) return;

                bool hide;
                if (Committed(temp.m_Original)) hide = Marked(temp.m_Original, crossing);
                else
                {
                    var owner = Owners[lane].m_Owner;
                    if (!Temps.HasComponent(owner)) return;
                    var original = Temps[owner].m_Original;
                    bool split = false;
                    if (!Committed(original)) { original = SplitOriginal(owner); split = original != Entity.Null; }
                    if (!Committed(original) || !SubLanes.HasBuffer(original)) return;
                    var prefab = Prefabs[lane].m_Prefab;
                    var curve = Curves[lane].m_Bezier;
                    float best = crossing ? CrossingTolerance : LineTolerance;
                    bool found = false, bestMarked = false;
                    Entity anyLane = Entity.Null;
                    float nearestAny = LineTolerance;
                    int total = 0, marked = 0;
                    var buffer = SubLanes[original];
                    for (int i = 0; i < buffer.Length; i++)
                    {
                        var candidate = buffer[i].m_SubLane;
                        if (!Committed(candidate) || !Curves.HasComponent(candidate)) continue;
                        float distance = split ? AlongDistance(curve, Curves[candidate].m_Bezier) : EndpointDistance(curve, Curves[candidate].m_Bezier);
                        // Nearest committed lane of any definition (variant rule below).
                        if (distance <= nearestAny && !Cars.HasComponent(candidate) && !Parking.HasComponent(candidate) && !Tracks.HasComponent(candidate)
                            && crossing == Pedestrians.HasComponent(candidate))
                        { nearestAny = distance; anyLane = candidate; }
                        if (Prefabs[candidate].m_Prefab != prefab) continue;
                        if (crossing != Pedestrians.HasComponent(candidate)) continue;
                        bool isMarked = Marked(candidate, crossing);
                        total++; if (isMarked) marked++;
                        if (distance <= best) { best = distance; found = true; bestMarked = isMarked; }
                    }
                    hide = found ? bestMarked : !crossing && total != 0 && marked == total;
                    // A preview can regenerate a different native variant in the
                    // same place (e.g. a passing center line where Curbside
                    // replaced the committed center line). The occupied spot is
                    // Curbside's: hide the native variant.
                    if (!hide && !found && !crossing && anyLane != Entity.Null && Marked(anyLane, false)) hide = true;
                }
                if (!hide) return;
                temp.m_Flags |= TempFlags.Hidden;
                Temps[lane] = temp;
                Hidden.Add(lane);
                // A Created actor is culled for the first time after this phase;
                // a reused one keeps its batch until told to refresh it.
                if (!CreatedTags.HasComponent(lane) && !BatchTags.HasComponent(lane)) Commands.AddComponent<BatchesUpdated>(index, lane);
            }
        }

        [BurstCompile]
        private struct ObjectHideJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeList<Entity> Actors;
            [NativeDisableParallelForRestriction] public ComponentLookup<Temp> Temps;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<ObjectTransform> Transforms;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Created> CreatedTags;
            [ReadOnly] public ComponentLookup<BatchesUpdated> BatchTags;
            [ReadOnly] public ComponentLookup<RDCHiddenDecal> HiddenDecals;
            [ReadOnly] public ComponentLookup<MGRHiddenStreetLight> HiddenLights;
            [ReadOnly] public ComponentLookup<MGRSuppressedSignal> SuppressedSignals;
            [ReadOnly] public ComponentLookup<Edge> EdgeData;
            [ReadOnly] public BufferLookup<SubObject> SubObjects;
            public NativeParallelHashSet<Entity>.ParallelWriter Hidden;
            public EntityCommandBuffer.ParallelWriter Commands;
            public bool HideSignals;
            // Owners whose committed lights PreviewKeptOwnerSystem copied.
            [ReadOnly] public NativeParallelHashSet<Entity> SignalOwners;
            [ReadOnly] public ComponentLookup<Game.Objects.TrafficLight> TrafficLights;
            [ReadOnly] public ComponentLookup<Game.Objects.StreetLight> StreetLights;
            [ReadOnly] public ComponentLookup<TrafficLightData> TrafficLightDefinitions;
            [ReadOnly] public ComponentLookup<StreetLightData> StreetLightDefinitions;

            private bool Committed(Entity entity)
                => entity != Entity.Null && Prefabs.HasComponent(entity) && !Temps.HasComponent(entity) && !Deleted.HasComponent(entity);

            private bool Signal(Entity item) => HideSignals && SuppressedSignals.HasComponent(item);
            private bool Marked(Entity item) => HiddenDecals.HasComponent(item) || HiddenLights.HasComponent(item) || Signal(item);

            private Entity SplitOriginal(Entity owner)
            {
                if (!EdgeData.HasComponent(owner)) return Entity.Null;
                var edge = EdgeData[owner];
                if (Temps.HasComponent(edge.m_Start)) { var o = Temps[edge.m_Start].m_Original; if (Committed(o) && EdgeData.HasComponent(o)) return o; }
                if (Temps.HasComponent(edge.m_End)) { var o = Temps[edge.m_End].m_Original; if (Committed(o) && EdgeData.HasComponent(o)) return o; }
                return Entity.Null;
            }

            private bool CopiedLight(Entity actor)
            {
                if (SignalOwners.IsEmpty) return false;
                if (!TrafficLights.HasComponent(actor) && !StreetLights.HasComponent(actor)
                    && !PreviewKeptOwnerSystem.LightDefinitionOf(Prefabs[actor].m_Prefab, TrafficLightDefinitions, StreetLightDefinitions)) return false;
                var owner = Owners[actor].m_Owner;
                if (!Temps.HasComponent(owner)) return false;
                var original = Temps[owner].m_Original;
                if (!Committed(original)) original = SplitOriginal(owner);
                return Committed(original) && SignalOwners.Contains(original);
            }

            public void Execute(int index)
            {
                var actor = Actors[index];
                if (!Temps.HasComponent(actor) || !Owners.HasComponent(actor) || !Prefabs.HasComponent(actor) || !Transforms.HasComponent(actor)) return;
                var temp = Temps[actor];
                if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel | TempFlags.Hidden)) != 0) return;

                bool hide;
                // PreviewKeptOwnerSystem draws the committed light instead.
                if (CopiedLight(actor)) hide = true;
                else if (Committed(temp.m_Original)) hide = Marked(temp.m_Original);
                else
                {
                    var owner = Owners[actor].m_Owner;
                    if (!Temps.HasComponent(owner)) return;
                    var original = Temps[owner].m_Original;
                    if (!Committed(original)) original = SplitOriginal(owner);
                    if (!Committed(original) || !SubObjects.HasBuffer(original)) return;
                    var prefab = Prefabs[actor].m_Prefab;
                    var position = Transforms[actor].m_Position;
                    float best = ObjectTolerance;
                    bool found = false;
                    int total = 0, marked = 0;
                    hide = false;
                    var buffer = SubObjects[original];
                    for (int i = 0; i < buffer.Length; i++)
                    {
                        var candidate = buffer[i].m_SubObject;
                        // A suppressed signal sits on its outline-only variant;
                        // its preview copy is regenerated with the native prefab.
                        if (!Committed(candidate) || !Transforms.HasComponent(candidate)
                            || Prefabs[candidate].m_Prefab != prefab && !Signal(candidate)) continue;
                        bool isMarked = Marked(candidate);
                        total++; if (isMarked) marked++;
                        float distance = math.distance(position, Transforms[candidate].m_Position);
                        if (distance <= best) { best = distance; found = true; hide = isMarked; }
                    }
                    // Owner-wide rule: a reshaped or split preview moves arrows and
                    // decals; hide when every one of this kind on the owner is hidden.
                    if (!found) hide = total != 0 && marked == total;
                }
                if (!hide) return;
                temp.m_Flags |= TempFlags.Hidden;
                Temps[actor] = temp;
                Hidden.Add(actor);
                if (!CreatedTags.HasComponent(actor) && !BatchTags.HasComponent(actor)) Commands.AddComponent<BatchesUpdated>(index, actor);
            }
        }

        private EntityQuery lanes, objects;
        private ModificationBarrier5 barrier;
        private NativeParallelHashSet<Entity> hidden;
        private JobHandle lastJob;

        protected override void OnCreate()
        {
            base.OnCreate();
            barrier = World.GetOrCreateSystemManaged<ModificationBarrier5>();
            hidden = new NativeParallelHashSet<Entity>(256, Allocator.Persistent);
            var lifecycle = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() };
            lanes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Curve>() },
                Any = lifecycle,
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<MGRTemporaryPreviewPaint>() }
            });
            objects = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<ObjectTransform>() },
                Any = lifecycle,
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
        }

        protected override void OnUpdate()
        {
            try
            {
                // Native tools keep regenerating Temp copies while a save is in
                // progress (an autosave while the cursor moves). With the paint
                // hold this job only sets the render bit on Temp actors, which are
                // never serialized, and no frame runs inside the Serialize update,
                // so keep hiding them; otherwise hidden lines show until save end.
                if (Mod.Saving && !GeneratedVisualSaveSystem.HoldsPaint(World)) return;
                bool anyLanes = !lanes.IsEmptyIgnoreFilter, anyObjects = !objects.IsEmptyIgnoreFilter;
                if (!anyLanes && !anyObjects) return;
                // Parallel writers cannot grow; reserve for every candidate this pass.
                lastJob.Complete();
                int needed = hidden.Count() + (anyLanes ? lanes.CalculateEntityCountWithoutFiltering() : 0)
                    + (anyObjects ? objects.CalculateEntityCountWithoutFiltering() : 0);
                if (hidden.Capacity < needed) hidden.Capacity = math.max(needed, hidden.Capacity * 2);
                var temps = GetComponentLookup<Temp>(false);
                var owners = GetComponentLookup<Owner>(true);
                var prefabs = GetComponentLookup<PrefabRef>(true);
                var deleted = GetComponentLookup<Deleted>(true);
                var createdTags = GetComponentLookup<Created>(true);
                var batchTags = GetComponentLookup<BatchesUpdated>(true);
                var edges = GetComponentLookup<Edge>(true);
                var handle = Dependency;
                if (anyLanes)
                {
                    var actors = lanes.ToEntityListAsync(Allocator.TempJob, handle, out var listed);
                    handle = new LaneHideJob
                    {
                        Actors = actors, Temps = temps, Owners = owners, Prefabs = prefabs, Curves = GetComponentLookup<Curve>(true),
                        Deleted = deleted, CreatedTags = createdTags, BatchTags = batchTags,
                        Pedestrians = GetComponentLookup<PedestrianLane>(true), Cars = GetComponentLookup<CarLane>(true),
                        Parking = GetComponentLookup<ParkingLane>(true), Tracks = GetComponentLookup<TrackLane>(true),
                        Replaced = GetComponentLookup<MGRReplacedPaint>(true), JunctionHidden = GetComponentLookup<MGRHiddenJunctionLine>(true),
                        SuppressedCrossings = GetComponentLookup<MGRSuppressedCrossing>(true), EdgeData = edges,
                        SubLanes = GetBufferLookup<SubLane>(true),
                        Hidden = hidden.AsParallelWriter(), Commands = barrier.CreateCommandBuffer().AsParallelWriter()
                    }.Schedule(actors, 32, listed);
                    actors.Dispose(handle);
                }
                if (anyObjects)
                {
                    // Chained after the lane job: both write the Temp lookup.
                    var signalOwners = World.GetOrCreateSystemManaged<PreviewKeptOwnerSystem>().SignalOwners(out var copiesReady);
                    handle = JobHandle.CombineDependencies(handle, copiesReady);
                    var actors = objects.ToEntityListAsync(Allocator.TempJob, handle, out var listed);
                    handle = new ObjectHideJob
                    {
                        Actors = actors, Temps = temps, Owners = owners, Prefabs = prefabs,
                        Transforms = GetComponentLookup<ObjectTransform>(true), Deleted = deleted,
                        CreatedTags = createdTags, BatchTags = batchTags,
                        HiddenDecals = GetComponentLookup<RDCHiddenDecal>(true), HiddenLights = GetComponentLookup<MGRHiddenStreetLight>(true),
                        SuppressedSignals = GetComponentLookup<MGRSuppressedSignal>(true),
                        // Signal projection retired: both modes hide suppressed native signals.
                        HideSignals = !NativeSignalProjectionPolicy.LegacyProjection || Mod.Settings != null && !Mod.Settings.CurbsidePreviews,
                        EdgeData = edges, SubObjects = GetBufferLookup<SubObject>(true),
                        SignalOwners = signalOwners,
                        TrafficLights = GetComponentLookup<Game.Objects.TrafficLight>(true), StreetLights = GetComponentLookup<Game.Objects.StreetLight>(true),
                        TrafficLightDefinitions = GetComponentLookup<TrafficLightData>(true), StreetLightDefinitions = GetComponentLookup<StreetLightData>(true),
                        Hidden = hidden.AsParallelWriter(), Commands = barrier.CreateCommandBuffer().AsParallelWriter()
                    }.Schedule(actors, 32, listed);
                    actors.Dispose(handle);
                }
                barrier.AddJobHandleForProducer(handle);
                lastJob = handle;
                Dependency = handle;
            }
            catch (System.Exception error) { _recovery.Fail(this, error, "Preview owner hiding stopped; hidden previews are released by the boundary system."); }
        }

        internal void CompleteJobs() => lastJob.Complete();

        // Main-thread readers (Curbside preview projection, tool boundary).
        internal bool Hides(Entity actor)
        {
            if (hidden.IsEmpty) return false;
            lastJob.Complete();
            return hidden.Contains(actor);
        }

        // Another owner (a crosswalk drag proposal) takes over this actor's look.
        internal void Forget(Entity actor)
        {
            lastJob.Complete();
            hidden.Remove(actor);
        }

        // Native apply/clear boundary: Temp actors are about to be applied or
        // removed. Clear only the bit this system set, then forget them.
        internal void Release(bool clearFlags)
        {
            lastJob.Complete();
            if (hidden.IsEmpty) return;
            if (clearFlags)
            {
                using (var actors = hidden.ToNativeArray(Allocator.Temp))
                    foreach (var actor in actors)
                    {
                        if (!EntityManager.Exists(actor) || !EntityManager.HasComponent<Temp>(actor)) continue;
                        var temp = EntityManager.GetComponentData<Temp>(actor);
                        if ((temp.m_Flags & TempFlags.Hidden) == 0 || ParentHidden(actor)) continue;
                        temp.m_Flags &= ~TempFlags.Hidden;
                        EntityManager.SetComponentData(actor, temp);
                    }
            }
            hidden.Clear();
        }

        private bool ParentHidden(Entity actor)
        {
            if (!EntityManager.HasComponent<Owner>(actor)) return false;
            var owner = EntityManager.GetComponentData<Owner>(actor).m_Owner;
            return EntityManager.HasComponent<Temp>(owner) && (EntityManager.GetComponentData<Temp>(owner).m_Flags & TempFlags.Hidden) != 0;
        }

        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        // A loaded city reuses entity IDs; nothing from the previous world may
        // be treated as one of this system's preview hides.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _recovery.Reset(this, () =>
            {
                lastJob.Complete();
                if (hidden.IsCreated) hidden.Clear();
            });
        }

        protected override void OnDestroy()
        {
            lastJob.Complete();
            if (hidden.IsCreated) hidden.Dispose();
            base.OnDestroy();
        }
    }

    // Runs before native ToolApply and ToolClear. Apply: release the render bit
    // first, matching every other Curbside preview claim. Clear: Temp actors are
    // being removed; only the bookkeeping is dropped.
    public partial class PreviewOwnerHideBoundarySystem : GameSystemBase
    {
        private ToolSystem tools;
        protected override void OnCreate() { base.OnCreate(); tools = World.GetOrCreateSystemManaged<ToolSystem>(); }
        protected override void OnUpdate()
        {
            bool applying = tools.applyMode == ApplyMode.Apply;
            World.GetExistingSystemManaged<PreviewOwnerHideSystem>()?.Release(applying);
            World.GetExistingSystemManaged<PreviewKeptOwnerSystem>()?.Release(applying);
        }
    }
}
