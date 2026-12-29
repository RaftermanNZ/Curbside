using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace MedianGrassReplacement.Systems
{
    // Hidden stop lines are saved in the junction's existing approach list
    // (MGRStopApproach), so the save layout is unchanged. Every reader of that
    // list, including earlier releases, skips values above 2.
    internal static class StopLineHidePolicy
    {
        // One approach, matched by its direction like stop signs, or all of them.
        internal const byte One = 3, All = 4;
        internal static bool Owns(byte value) => value == One || value == All;
    }

    // The game draws a stop line on the incoming road, for traffic lights, stop
    // signs and level crossings alike. Only the paint is hidden: lane flags,
    // signals and priorities are never touched.
    internal static class StopLineVisibility
    {
        internal struct Bar { internal Entity Road; internal Bezier4x3 Curve; internal bool Hidden; }

        internal static bool HasChoice(EntityManager manager, Entity node, out bool all)
        {
            all = false; bool any = false;
            if (!manager.HasBuffer<MGRStopApproach>(node)) return false;
            foreach (var choice in manager.GetBuffer<MGRStopApproach>(node, true))
            {
                any |= StopLineHidePolicy.Owns(choice.Stop);
                all |= choice.Stop == StopLineHidePolicy.All;
            }
            return any;
        }

        internal static bool Hides(EntityManager manager, Entity node, Entity road)
        {
            if (!HasChoice(manager, node, out bool all)) return false;
            if (all) return true;
            foreach (var choice in manager.GetBuffer<MGRStopApproach>(node, true))
                if (choice.Stop == StopLineHidePolicy.One && Matches(manager, node, road, choice.Outward)) return true;
            return false;
        }

        // Stop signs refuse roads that leave in the same direction, because
        // they cannot be told apart after a rebuild. Their stop lines hide and
        // show together instead.
        private static bool Matches(EntityManager manager, Entity node, Entity road, float3 direction)
        {
            if (!Connects(manager, road, node)) return false;
            float own = ApproachDirection.Alignment(direction, ApproachStopSystem.Away(manager, road, node));
            if (!(own > ApproachDirection.MinimumAlignment)) return false;
            foreach (var entry in manager.GetBuffer<ConnectedEdge>(node, true))
                if (entry.m_Edge != road && Connects(manager, entry.m_Edge, node)
                    && ApproachDirection.Alignment(direction, ApproachStopSystem.Away(manager, entry.m_Edge, node)) - own > ApproachDirection.TieTolerance) return false;
            return true;
        }

        // The junction a stop line on this road belongs to.
        internal static Entity Junction(EntityManager manager, Entity road, Bezier4x3 bar)
        {
            var edge = manager.GetComponentData<Edge>(road);
            var middle = ((bar.a + bar.d) * .5f).xz; float2 start, end;
            if (manager.HasComponent<EdgeGeometry>(road))
            {
                var geometry = manager.GetComponentData<EdgeGeometry>(road);
                start = ((geometry.m_Start.m_Left.a + geometry.m_Start.m_Right.a) * .5f).xz;
                end = ((geometry.m_End.m_Left.d + geometry.m_End.m_Right.d) * .5f).xz;
            }
            else if (manager.HasComponent<Curve>(road))
            {
                var curve = manager.GetComponentData<Curve>(road).m_Bezier;
                start = curve.a.xz; end = curve.d.xz;
            }
            else return Entity.Null;
            return math.distancesq(middle, start) <= math.distancesq(middle, end) ? edge.m_Start : edge.m_End;
        }

        internal static bool Connects(EntityManager manager, Entity road, Entity node)
        {
            if (!UpgradeDragTarget.Live(manager, road) || !manager.HasComponent<Road>(road) || !manager.HasComponent<Edge>(road)) return false;
            var edge = manager.GetComponentData<Edge>(road);
            return (edge.m_Start == node) != (edge.m_End == node);
        }

        // Stop lines at a junction, from one road or from all of them.
        internal static void CopyBars(World world, Entity node, Entity only, List<Bar> output)
        {
            output.Clear();
            var manager = world.EntityManager;
            if (!manager.HasBuffer<ConnectedEdge>(node)) return;
            var markings = world.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
            foreach (var entry in manager.GetBuffer<ConnectedEdge>(node, true))
            {
                var road = entry.m_Edge;
                if (only != Entity.Null && road != only || !Connects(manager, road, node) || !manager.HasBuffer<Game.Net.SubLane>(road)) continue;
                bool hidden = Hides(manager, node, road);
                foreach (var item in manager.GetBuffer<Game.Net.SubLane>(road, true))
                {
                    var lane = item.m_SubLane;
                    if (!UpgradeDragTarget.Live(manager, lane) || !manager.HasComponent<Curve>(lane) || !manager.HasComponent<PrefabRef>(lane)
                        || manager.HasComponent<MGRCurbMarking>(lane)
                        || !markings.IsStopDefinition(manager.GetComponentData<PrefabRef>(lane).m_Prefab)) continue;
                    var curve = manager.GetComponentData<Curve>(lane).m_Bezier;
                    if (Junction(manager, road, curve) == node) output.Add(new Bar { Road = road, Curve = curve, Hidden = hidden });
                }
            }
        }

        internal static bool SetAll(World world, Entity node, bool hidden)
        {
            var manager = world.EntityManager;
            if (Mod.Saving || !UpgradeDragTarget.Live(manager, node) || !manager.HasBuffer<ConnectedEdge>(node)) return false;
            bool chosen = HasChoice(manager, node, out bool all);
            if (hidden ? all : !chosen) return false;
            var choices = Copy(manager, node, false);
            if (hidden) choices.Add(new MGRStopApproach { Stop = StopLineHidePolicy.All });
            Write(world, node, choices);
            return true;
        }

        internal static bool SetApproach(World world, Entity node, Entity road, bool hidden)
        {
            var manager = world.EntityManager;
            if (Mod.Saving || !UpgradeDragTarget.Live(manager, node) || !manager.HasBuffer<ConnectedEdge>(node)
                || !Connects(manager, road, node) || Hides(manager, node, road) == hidden) return false;
            HasChoice(manager, node, out bool all);
            var choices = Copy(manager, node, !all);
            if (hidden) choices.Add(Choice(manager, node, road));
            else if (all)
            {
                // Showing one line keeps the others hidden, now one by one.
                foreach (var entry in manager.GetBuffer<ConnectedEdge>(node, true))
                {
                    if (entry.m_Edge == road || !Connects(manager, entry.m_Edge, node)) continue;
                    var choice = Choice(manager, node, entry.m_Edge);
                    if (!Matches(manager, node, road, choice.Outward)) choices.Add(choice);
                }
            }
            else choices.RemoveAll(choice => choice.Stop == StopLineHidePolicy.One
                && Matches(manager, node, road, choice.Outward));
            Write(world, node, choices);
            return true;
        }

        private static MGRStopApproach Choice(EntityManager manager, Entity node, Entity road)
            => new MGRStopApproach { Outward = ApproachStopSystem.Away(manager, road, node), Stop = StopLineHidePolicy.One };

        // Stop and yield signs in the same list are always kept.
        private static List<MGRStopApproach> Copy(EntityManager manager, Entity node, bool hides)
        {
            var result = new List<MGRStopApproach>();
            if (manager.HasBuffer<MGRStopApproach>(node))
                foreach (var choice in manager.GetBuffer<MGRStopApproach>(node, true))
                    if (hides || !StopLineHidePolicy.Owns(choice.Stop)) result.Add(choice);
            return result;
        }

        private static void Write(World world, Entity node, List<MGRStopApproach> choices)
        {
            var manager = world.EntityManager;
            if (choices.Count == 0) manager.RemoveComponent<MGRStopApproach>(node);
            else
            {
                if (!manager.HasBuffer<MGRStopApproach>(node)) manager.AddBuffer<MGRStopApproach>(node);
                var buffer = manager.GetBuffer<MGRStopApproach>(node); buffer.Clear();
                foreach (var choice in choices) buffer.Add(choice);
            }
            foreach (var entry in manager.GetBuffer<ConnectedEdge>(node, true))
            {
                if (!Connects(manager, entry.m_Edge, node)) continue;
                JunctionMarkingSystem.RequestNodeRefresh(entry.m_Edge); // The game's line.
                CurbLineEmissionSystem.QueueRoad(entry.m_Edge); // Curbside's extension to the curb.
            }
        }
    }

    public partial class JunctionMarkingSystem
    {
        private EntityQuery _stopChoices;
        private int _stopCatalog = -1;
        private bool _savePaused, _hasStopChoices;

        private void InitializeStopLines()
        {
            _stopChoices = GetEntityQuery(ComponentType.ReadOnly<MGRStopApproach>(), ComponentType.ReadOnly<Game.Net.Node>(), ComponentType.ReadOnly<ConnectedEdge>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
        }

        private bool HidesStopLine(Entity road, Entity line)
        {
            if (!_hasStopChoices || !EntityManager.HasComponent<Edge>(road) || !EntityManager.HasComponent<Curve>(line)) return false;
            var edge = EntityManager.GetComponentData<Edge>(road);
            if (!StopLineVisibility.HasChoice(EntityManager, edge.m_Start, out _) && !StopLineVisibility.HasChoice(EntityManager, edge.m_End, out _)) return false;
            if (!World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().IsStopDefinition(EntityManager.GetComponentData<PrefabRef>(line).m_Prefab)
                || EntityManager.HasComponent<Game.Net.CarLane>(line) || _externalPaint.Contains(EntityManager, line)) return false;
            var node = StopLineVisibility.Junction(EntityManager, road, EntityManager.GetComponentData<Curve>(line).m_Bezier);
            return node != Entity.Null && StopLineVisibility.Hides(EntityManager, node, road);
        }

        // Stop lines belong to roads, so a junction with hidden ones also checks
        // its roads. All such junctions are checked once the line definitions
        // are known, and after a save, when changes could not be handled.
        private void AddStopLineWork()
        {
            bool every = _savePaused || _stopCatalog != CurbLineEmissionSystem.CatalogRevision;
            _savePaused = false; _stopCatalog = CurbLineEmissionSystem.CatalogRevision;
            _hasStopChoices = !_stopChoices.IsEmptyIgnoreFilter;
            if (!_hasStopChoices) return;
            _laneWork.Clear();
            if (every) { using (var nodes = _stopChoices.ToEntityArray(Allocator.Temp)) foreach (var node in nodes) _laneWork.Add(node); }
            else foreach (var node in _nodeWork) _laneWork.Add(node);
            foreach (var node in _laneWork)
                if (EntityManager.HasBuffer<ConnectedEdge>(node) && StopLineVisibility.HasChoice(EntityManager, node, out _))
                    foreach (var entry in EntityManager.GetBuffer<ConnectedEdge>(node, true)) _nodeWork.Add(entry.m_Edge);
            _laneWork.Clear();
        }
    }
}
