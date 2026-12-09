using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Serialization;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CarLane = Game.Net.CarLane;
using SubLane = Game.Net.SubLane;

namespace MedianGrassReplacement.Systems
{
    // Native secondary generation reads CarLane priority to create stop/yield
    // signs and their markings. Per-approach choices are saved on the original
    // node (MGRStopApproach), unlike vanilla AllWayStop composition flags copied
    // by native tools. Lend only that priority to temporary lanes during the two
    // native readers, in both preview modes and for road, building and bulldozer
    // previews.
    //
    // Owner rule, Burst: each changed Temp node follows Temp.m_Original to the
    // committed node, matches its saved approach directions to committed roads
    // (ApproachDirection, as ApproachStopSystem does) and lends the mode to the
    // node's Temp car lanes. A second job, scheduled after the native readers,
    // restores exactly the bits it lent. No main-thread lookups or job syncs on
    // the hover path.
    public partial class NativeApproachStopPreviewSystem : GameSystemBase, IPreSerialize
    {
        internal struct Claim
        {
            public Entity Actor, Owner, Original;
            public CarLaneFlags Before, Applied;
        }

        [BurstCompile]
        private struct LendJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeList<Entity> Nodes;
            [ReadOnly] public EntityStorageInfoLookup Entities;
            [ReadOnly] public ComponentLookup<Temp> Temps;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Node> NodeData;
            [ReadOnly] public ComponentLookup<Edge> Edges;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public ComponentLookup<Road> Roads;
            [ReadOnly] public ComponentLookup<Lane> LaneData;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<TrafficLights> Signals;
            [ReadOnly] public ComponentLookup<Upgraded> Upgrades;
            [ReadOnly] public BufferLookup<SubLane> SubLanes;
            [ReadOnly] public BufferLookup<ConnectedEdge> Connections;
            [ReadOnly] public BufferLookup<MGRStopApproach> Approaches;
            [NativeDisableParallelForRestriction] public ComponentLookup<CarLane> CarLanes;
            public NativeQueue<Claim>.ParallelWriter Claims;

            private static bool Eligible(TempFlags flags) => (flags & (TempFlags.Delete | TempFlags.Cancel | TempFlags.Hidden)) == 0;

            // NativePreviewOrigin.Resolve(rejectHidden: true).
            private Entity Origin(Entity entity)
            {
                for (int depth = 0; depth < NativePreviewOrigin.DepthLimit; depth++)
                {
                    if (!Entities.Exists(entity) || Deleted.HasComponent(entity)) return Entity.Null;
                    if (!Temps.HasComponent(entity)) return entity;
                    var temp = Temps[entity];
                    if (!Eligible(temp.m_Flags) || temp.m_Original == entity) return Entity.Null;
                    entity = temp.m_Original;
                }
                return Entity.Null;
            }

            private bool Committed(Entity entity)
                => entity != Entity.Null && Entities.Exists(entity) && !Temps.HasComponent(entity) && !Deleted.HasComponent(entity);

            // A preview approach road the native tool split at the cursor is a new
            // Temp edge with no original; its split node names the committed road.
            // Road identity only: a preview copy the native tool marked Hidden
            // (an unchanged part it re-copied) still names its committed road.
            private Entity RoadIdentity(Entity entity)
            {
                for (int depth = 0; depth < NativePreviewOrigin.DepthLimit; depth++)
                {
                    if (!Entities.Exists(entity) || Deleted.HasComponent(entity)) return Entity.Null;
                    if (!Temps.HasComponent(entity)) return entity;
                    var temp = Temps[entity];
                    if ((temp.m_Flags & (TempFlags.Delete | TempFlags.Cancel)) != 0 || temp.m_Original == entity) return Entity.Null;
                    entity = temp.m_Original;
                }
                return Entity.Null;
            }

            private Entity RoadOrigin(Entity road)
            {
                var origin = RoadIdentity(road);
                if (origin != Entity.Null || !Edges.HasComponent(road)) return origin;
                var edge = Edges[road];
                if (Temps.HasComponent(edge.m_Start)) { var o = Temps[edge.m_Start].m_Original; if (Committed(o) && Edges.HasComponent(o)) return o; }
                if (Temps.HasComponent(edge.m_End)) { var o = Temps[edge.m_End].m_Original; if (Committed(o) && Edges.HasComponent(o)) return o; }
                return Entity.Null;
            }

            // ApproachStopSystem.Away.
            private float3 Away(Entity road, Entity node)
            {
                if (!Edges.HasComponent(road) || !Curves.HasComponent(road)) return float3.zero;
                bool start = Edges[road].m_Start == node;
                return (start ? 1 : -1) * math.normalizesafe(MathUtils.Tangent(Curves[road].m_Bezier, start ? 0 : 1));
            }

            // ApproachStopSystem.MatchApproach.
            private Entity MatchApproach(Entity node, float3 direction)
            {
                if (!Connections.HasBuffer(node)) return Entity.Null;
                var match = new ApproachDirection.Match();
                var buffer = Connections[node];
                for (int i = 0; i < buffer.Length; i++)
                {
                    var road = buffer[i].m_Edge;
                    if (!Committed(road) || !Roads.HasComponent(road) || !Edges.HasComponent(road)) continue;
                    var edge = Edges[road];
                    if ((edge.m_Start == node) == (edge.m_End == node)) continue;
                    match.Consider(road, ApproachDirection.Alignment(direction, Away(road, node)));
                }
                return match.Result;
            }

            public void Execute(int index)
            {
                var node = Nodes[index];
                if (!Temps.HasComponent(node) || !Eligible(Temps[node].m_Flags) || Signals.HasComponent(node)
                    || Upgrades.HasComponent(node) && (Upgrades[node].m_Flags.m_General & CompositionFlags.General.AllWayStop) != 0) return;
                var original = Origin(node);
                if (original == Entity.Null || !NodeData.HasComponent(original) || !Approaches.HasBuffer(original) || !SubLanes.HasBuffer(node)) return;

                // ApproachStopSystem.ResolveModes: committed road index -> mode.
                var modes = new FixedList128Bytes<int2>();
                var choices = Approaches[original];
                for (int i = 0; i < choices.Length && modes.Length < modes.Capacity; i++)
                {
                    if (choices[i].Stop > 2) continue;
                    var road = MatchApproach(original, choices[i].Outward);
                    if (road != Entity.Null) modes.Add(new int2(road.Index, choices[i].Stop));
                }
                if (modes.Length == 0) return;

                var lanes = SubLanes[node];
                for (int i = 0; i < lanes.Length; i++)
                {
                    var actor = lanes[i].m_SubLane;
                    if (!Temps.HasComponent(actor) || Deleted.HasComponent(actor) || !CarLanes.HasComponent(actor)
                        || !LaneData.HasComponent(actor) || !Owners.HasComponent(actor) || Owners[actor].m_Owner != node) continue;
                    var laneTemp = Temps[actor];
                    if (!Eligible(laneTemp.m_Flags)) continue;
                    int incoming = LaneData[actor].m_StartNode.GetOwnerIndex();
                    Entity sourceRoad = Entity.Null;
                    if (Connections.HasBuffer(node))
                    {
                        var connected = Connections[node];
                        for (int j = 0; j < connected.Length; j++)
                            if (connected[j].m_Edge.Index == incoming) { sourceRoad = RoadOrigin(connected[j].m_Edge); break; }
                    }
                    // Native EdgeIterator also uses unchanged roads on the original
                    // node. These need not appear in the preview ConnectedEdge list.
                    if (sourceRoad == Entity.Null && Connections.HasBuffer(original))
                    {
                        var connected = Connections[original];
                        for (int j = 0; j < connected.Length; j++)
                            if (connected[j].m_Edge.Index == incoming) { sourceRoad = RoadIdentity(connected[j].m_Edge); break; }
                    }
                    if (!Edges.HasComponent(sourceRoad)) continue;
                    var edge = Edges[sourceRoad];
                    if ((edge.m_Start == original) == (edge.m_End == original)) continue;
                    int mode = -1;
                    for (int m = 0; m < modes.Length; m++) if (modes[m].x == sourceRoad.Index) { mode = modes[m].y; break; }
                    if (mode < 0) continue;
                    var lane = CarLanes[actor];
                    var next = ApproachStopPolicy.ApplyMode(lane.m_Flags, (byte)mode);
                    if (next == lane.m_Flags) continue;
                    Claims.Enqueue(new Claim { Actor = actor, Owner = node, Original = laneTemp.m_Original,
                        Before = lane.m_Flags & ApproachStopPolicy.Mask, Applied = next & ApproachStopPolicy.Mask });
                    lane.m_Flags = next;
                    CarLanes[actor] = lane;
                }
            }
        }

        [BurstCompile]
        private struct RestoreJob : IJob
        {
            public NativeQueue<Claim> Claims;
            [ReadOnly] public EntityStorageInfoLookup Entities;
            [ReadOnly] public ComponentLookup<Temp> Temps;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            public ComponentLookup<CarLane> CarLanes;

            public void Execute()
            {
                while (Claims.TryDequeue(out var claim))
                {
                    var actor = claim.Actor;
                    if (!Entities.Exists(actor) || !Temps.HasComponent(actor) || !CarLanes.HasComponent(actor)
                        || !Owners.HasComponent(actor) || Owners[actor].m_Owner != claim.Owner
                        || Temps[actor].m_Original != claim.Original) continue;
                    var lane = CarLanes[actor];
                    if (!ApproachStopPolicy.OwnsPriority(lane.m_Flags, claim.Applied)) continue;
                    lane.m_Flags = (lane.m_Flags & ~ApproachStopPolicy.Mask) | claim.Before;
                    CarLanes[actor] = lane;
                }
            }
        }

        private const bool HoldUntilBoundary = true;
        private NativeQueue<Claim> claims;
        private EntityQuery changedNodes;
        private ToolSystem tools;
        private JobHandle lendJob, restoreJob;
        private bool pending;

        protected override void OnCreate()
        {
            base.OnCreate();
            claims = new NativeQueue<Claim>(Allocator.Persistent);
            tools = World.GetOrCreateSystemManaged<ToolSystem>();
            changedNodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<SubLane>(), ComponentType.ReadOnly<ConnectedEdge>() },
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
        }

        protected override void OnUpdate() => Prepare();

        internal void Prepare()
        {
            // The lent priority now stays on the Temp lanes until the native
            // apply/clear boundary (NativeProjectionBoundarySystem -> Restore),
            // so a sign generated on a later preview frame still sees it.
            restoreJob.Complete();
            if (Mod.Saving || Mod.Settings == null || !NativeSignalProjectionSystem.Supported
                || !NativeSignalProjectionPolicy.AllowsPreviewHelper(tools.activeTool?.toolID) || changedNodes.IsEmptyIgnoreFilter) return;
            lendJob.Complete();
            var nodes = changedNodes.ToEntityListAsync(Allocator.TempJob, Dependency, out var listed);
            lendJob = new LendJob
            {
                Nodes = nodes,
                Entities = GetEntityStorageInfoLookup(),
                Temps = GetComponentLookup<Temp>(true),
                Deleted = GetComponentLookup<Deleted>(true),
                NodeData = GetComponentLookup<Node>(true),
                Edges = GetComponentLookup<Edge>(true),
                Curves = GetComponentLookup<Curve>(true),
                Roads = GetComponentLookup<Road>(true),
                LaneData = GetComponentLookup<Lane>(true),
                Owners = GetComponentLookup<Owner>(true),
                Signals = GetComponentLookup<TrafficLights>(true),
                Upgrades = GetComponentLookup<Upgraded>(true),
                SubLanes = GetBufferLookup<SubLane>(true),
                Connections = GetBufferLookup<ConnectedEdge>(true),
                Approaches = GetBufferLookup<MGRStopApproach>(true),
                CarLanes = GetComponentLookup<CarLane>(false),
                Claims = claims.AsParallelWriter()
            }.Schedule(nodes, 8, listed);
            nodes.Dispose(lendJob);
            Dependency = lendJob;
            pending = true;
        }

        // Called by NativeApproachStopPreviewRestoreSystem after the native
        // readers. Its lookups carry that system's dependency on those readers.
        internal JobHandle ScheduleRestore(SystemBase owner, JobHandle input)
        {
            // Held until the apply/clear boundary; see Prepare.
            if (HoldUntilBoundary || !pending) return input;
            pending = false;
            restoreJob = new RestoreJob
            {
                Claims = claims,
                Entities = owner.GetEntityStorageInfoLookup(),
                Temps = owner.GetComponentLookup<Temp>(true),
                Owners = owner.GetComponentLookup<Owner>(true),
                CarLanes = owner.GetComponentLookup<CarLane>(false)
            }.Schedule(JobHandle.CombineDependencies(input, lendJob));
            return restoreJob;
        }

        // Synchronous restore: save, tool apply/clear, mode change, disposal.
        internal void Restore()
        {
            lendJob.Complete(); restoreJob.Complete(); pending = false;
            if (claims.IsEmpty()) return;
            while (claims.TryDequeue(out var claim))
            {
                var actor = claim.Actor;
                if (!EntityManager.Exists(actor) || !EntityManager.HasComponent<Temp>(actor)
                    || !EntityManager.HasComponent<CarLane>(actor) || !EntityManager.HasComponent<Owner>(actor)
                    || EntityManager.GetComponentData<Owner>(actor).m_Owner != claim.Owner
                    || EntityManager.GetComponentData<Temp>(actor).m_Original != claim.Original) continue;
                var lane = EntityManager.GetComponentData<CarLane>(actor);
                if (!ApproachStopPolicy.OwnsPriority(lane.m_Flags, claim.Applied)) continue;
                lane.m_Flags = (lane.m_Flags & ~ApproachStopPolicy.Mask) | claim.Before;
                EntityManager.SetComponentData(actor, lane);
            }
        }

        public void PreSerialize(Context context) => Restore();

        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        // A loaded city reuses entity IDs. The previous world's Temp lanes are
        // gone, so drop the claims without touching any entity.
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _recovery.Reset(this, () =>
            {
                lendJob.Complete(); restoreJob.Complete(); pending = false;
                if (claims.IsCreated) claims.Clear();
            });
        }
        protected override void OnDestroy()
        {
            Restore();
            if (claims.IsCreated) claims.Dispose();
            base.OnDestroy();
        }
    }

    public partial class NativeApproachStopPreviewRestoreSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            var lend = World.GetExistingSystemManaged<NativeApproachStopPreviewSystem>();
            if (lend != null) Dependency = lend.ScheduleRestore(this, Dependency);
        }
    }
}
