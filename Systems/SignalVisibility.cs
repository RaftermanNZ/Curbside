using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ObjectLight = Game.Objects.TrafficLight;

namespace MedianGrassReplacement.Systems
{
    // Hidden traffic lights are saved in the junction's existing approach list
    // (MGRStopApproach), so the save layout is unchanged. Every reader of that
    // list, including earlier releases, skips values above 2.
    internal static class SignalHidePolicy
    {
        internal const byte One = 3, All = 4;
        // The game recreates signal props whenever the junction changes. A saved
        // light is found again by its native position relative to the junction.
        internal const float MatchDistance = 3f;
        // Heads sharing a pole are separate props at the same position.
        internal const float SamePole = .75f;

        internal static bool Owns(byte value) => value == One || value == All;

        internal static bool SharesPole(float3 first, float3 second)
            => math.distancesq(first.xz, second.xz) <= SamePole * SamePole;

        // Each saved light claims the nearest free signal within reach.
        internal static int Match(float3 offset, IList<float3> signals, ICollection<int> claimed)
        {
            int winner = -1; float best = MatchDistance * MatchDistance;
            for (int i = 0; i < signals.Count; i++)
            {
                if (claimed.Contains(i)) continue;
                float distance = math.distancesq(offset.xz, signals[i].xz);
                if (distance < best) { best = distance; winner = i; }
            }
            return winner;
        }
    }

    // Only the prop's model changes, through the same controller-only prefab
    // used for redundant native signals. The junction, its phases, lane signals
    // and the prop's own traffic-light state stay native and keep working.
    public partial class FarSideLightSystem
    {
        internal struct JunctionSignal { internal Entity Actor; internal float3 Position; internal bool Hidden; }

        private EntityQuery _hideChoices, _hideChoiceEvents;
        private readonly HashSet<Entity> _choiceHidden = new HashSet<Entity>(), _choiceNodes = new HashSet<Entity>(), _choicePending = new HashSet<Entity>();
        // Where each hidden light stood when it was hidden. A styled light returns
        // to its native spot, so its own position no longer shows its pole.
        private readonly Dictionary<Entity, float3> _choicePositions = new Dictionary<Entity, float3>();
        private readonly HashSet<Entity> _choiceWanted = new HashSet<Entity>();
        private readonly List<Entity> _choiceSignals = new List<Entity>(), _choiceChildren = new List<Entity>();
        private readonly List<float3> _choiceOffsets = new List<float3>();
        private readonly HashSet<int> _choiceClaims = new HashSet<int>();

        private void InitializeSignalChoices()
        {
            _hideChoices = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<MGRStopApproach>(), ComponentType.ReadOnly<TrafficLights>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            _hideChoiceEvents = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<MGRStopApproach>() },
                Any = SignalEventTags,
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>() }
            });
        }

        private void ClearSignalChoiceTracking() { _choiceHidden.Clear(); _choicePositions.Clear(); _choiceNodes.Clear(); _choicePending.Clear(); }

        internal static bool HidesSignals(EntityManager manager, Entity node, out bool all)
        {
            all = false; bool any = false;
            if (!manager.HasBuffer<MGRStopApproach>(node)) return false;
            foreach (var choice in manager.GetBuffer<MGRStopApproach>(node, true))
            {
                any |= SignalHidePolicy.Owns(choice.Stop);
                all |= choice.Stop == SignalHidePolicy.All;
            }
            return any;
        }

        private bool HasSignalChoice(Entity node, out bool all)
        {
            all = false;
            return Live(node) && EntityManager.HasComponent<TrafficLights>(node) && HidesSignals(EntityManager, node, out all);
        }
        private bool HasSignalChoice(Entity node) => HasSignalChoice(node, out _);
        private bool HidesEverySignal(Entity node) => HidesSignals(EntityManager, node, out bool all) && all;

        private void GatherSignalChoices(HashSet<Entity> nodes, bool initial, bool retry)
        {
            if (initial && !_hideChoices.IsEmptyIgnoreFilter)
                using (var items = _hideChoices.ToEntityArray(Allocator.Temp))
                    foreach (var node in items) if (HasSignalChoice(node)) nodes.Add(node);
            if (!_hideChoiceEvents.IsEmptyIgnoreFilter)
                using (var items = _hideChoiceEvents.ToEntityArray(Allocator.Temp))
                    foreach (var node in items) if (HasSignalChoice(node)) nodes.Add(node);
            // The invisible model registers through the game's prefab pipeline.
            if (retry && _choicePending.Count != 0) { nodes.UnionWith(_choicePending); _choicePending.Clear(); }
        }

        // Signals owned by the junction, and road-owned median signals on its side
        // of a connected road (the same test the redundant-signal cleanup uses).
        private void CollectJunctionSignals(Entity node, List<Entity> output)
        {
            output.Clear();
            if (!Live(node) || !EntityManager.HasComponent<Node>(node)) return;
            CopySignalChildren(node, _choiceChildren);
            foreach (var actor in _choiceChildren) if (SignalProp(actor, node)) output.Add(actor);
            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return;
            var centre = EntityManager.GetComponentData<Node>(node).m_Position;
            foreach (var connection in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                var road = connection.m_Edge;
                if (!Live(road) || !EntityManager.HasComponent<Edge>(road) || !HasSignalChildren(road)) continue;
                var ends = EntityManager.GetComponentData<Edge>(road);
                if (ends.m_Start != node && ends.m_End != node) continue;
                var other = ends.m_Start == node ? ends.m_End : ends.m_Start;
                if (!EntityManager.HasComponent<Node>(other)) continue;
                var opposite = EntityManager.GetComponentData<Node>(other).m_Position;
                CopySignalChildren(road, _choiceChildren);
                foreach (var actor in _choiceChildren)
                {
                    if (!SignalProp(actor, road)) continue;
                    var point = OriginalTransform(actor).m_Position; float distance = math.distancesq(point.xz, centre.xz);
                    if (distance <= 2500 && distance < math.distancesq(point.xz, opposite.xz) && math.abs(point.y - centre.y) <= 2) output.Add(actor);
                }
            }
        }

        private void ReadSignalOffsets(Entity node, List<Entity> signals)
        {
            var centre = EntityManager.GetComponentData<Node>(node).m_Position;
            _choiceOffsets.Clear();
            foreach (var actor in signals) _choiceOffsets.Add(OriginalTransform(actor).m_Position - centre);
        }

        private void SelectHiddenSignals(Entity node, List<Entity> signals)
        {
            _choiceWanted.Clear();
            if (!HasSignalChoice(node, out bool all)) return;
            if (all) { _choiceWanted.UnionWith(signals); return; }
            ReadSignalOffsets(node, signals); _choiceClaims.Clear();
            foreach (var choice in EntityManager.GetBuffer<MGRStopApproach>(node, true))
            {
                if (choice.Stop != SignalHidePolicy.One) continue;
                int index = SignalHidePolicy.Match(choice.Outward, _choiceOffsets, _choiceClaims);
                if (index < 0) continue;
                _choiceClaims.Add(index); _choiceWanted.Add(signals[index]);
            }
        }

        // Runs before a junction's style is applied, so a light that is shown
        // again is native (or restyled) in the same update.
        private void ReleaseUnchosenSignals(Entity node)
        {
            if (!_choiceNodes.Contains(node)) return;
            CollectJunctionSignals(node, _choiceSignals); SelectHiddenSignals(node, _choiceSignals);
            foreach (var actor in _choiceSignals)
                if (_choiceHidden.Contains(actor) && !_choiceWanted.Contains(actor)) ReleaseHiddenSignal(actor);
            if (!HasSignalChoice(node)) _choiceNodes.Remove(node);
        }

        // Runs after a junction's style is applied; the player's choice wins.
        private void HideChosenSignals(Entity node)
        {
            if (!HasSignalChoice(node, out bool all)) return;
            _choiceNodes.Add(node);
            CollectJunctionSignals(node, _choiceSignals); SelectHiddenSignals(node, _choiceSignals);
            var prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            foreach (var actor in _choiceSignals)
            {
                if (!_choiceWanted.Contains(actor)) continue;
                // Keep the current model until the invisible one is initialized.
                var original = OriginalPrefab(actor);
                if (GardenCityLightPolicy.SelectSuppressed(prefabs, EntityManager, node, original) == original
                    || EntityManager.HasComponent<Game.Tools.Hidden>(actor)) { _choicePending.Add(node); continue; }
                if (!_choiceHidden.Contains(actor)) _choicePositions[actor] = EntityManager.GetComponentData<Transform>(actor).m_Position;
                if (_moved.TryGetValue(actor, out var moved)) { Undo(actor, moved); ForgetMoved(actor); }
                HideSignal(actor, node);
                if (_hiddenSignals.ContainsKey(actor)) _choiceHidden.Add(actor);
            }
            if (all) World.GetOrCreateSystemManaged<SignalWireSystem>().Remove(node);
        }

        // Tool interface. Positions are where the player sees the lights now.
        internal void CopyJunctionSignals(Entity node, List<JunctionSignal> output)
        {
            output.Clear(); CollectJunctionSignals(node, _choiceSignals);
            foreach (var actor in _choiceSignals)
            {
                bool hidden = _choiceHidden.Contains(actor);
                // Native lights a junction style already replaced are not the player's to hide.
                if (!hidden && _hiddenSignals.ContainsKey(actor)) continue;
                output.Add(new JunctionSignal { Actor = actor, Position = ShownPosition(actor), Hidden = hidden });
            }
        }

        private float3 ShownPosition(Entity actor) => _choiceHidden.Contains(actor) && _choicePositions.TryGetValue(actor, out var position)
            ? position : EntityManager.GetComponentData<Transform>(actor).m_Position;

        internal bool SetEverySignalHidden(Entity node, bool hidden)
        {
            if (Mod.Saving || !Live(node) || !EntityManager.HasComponent<Node>(node)) return false;
            if (hidden && !EntityManager.HasComponent<TrafficLights>(node)) return false;
            bool chosen = HidesSignals(EntityManager, node, out bool all);
            if (hidden ? all : !chosen) return false;
            var choices = CopyOtherChoices(node);
            if (hidden) choices.Add(new MGRStopApproach { Stop = SignalHidePolicy.All });
            WriteChoices(node, choices);
            return true;
        }

        internal bool SetSignalHidden(Entity node, Entity signal, bool hidden)
        {
            if (Mod.Saving || !HasNodeSignals(node, signal)) return false;
            HidesSignals(EntityManager, node, out bool all);
            if (hidden && all) return false;
            // Hide all suspends the junction style, so which lights share a styled
            // pole is unknown. Show them together instead of a pole without its lights.
            if (!hidden && all && EntityManager.HasComponent<MGRFarSideLights>(node)) return SetEverySignalHidden(node, false);
            SelectHiddenSignals(node, _choiceSignals); ReadSignalOffsets(node, _choiceSignals);
            var pole = ShownPosition(signal); bool changed = false;
            foreach (var actor in _choiceSignals)
                if (SignalHidePolicy.SharesPole(pole, ShownPosition(actor)))
                    changed |= hidden ? _choiceWanted.Add(actor) : _choiceWanted.Remove(actor);
            if (!changed) return false;
            var choices = CopyOtherChoices(node);
            for (int i = 0; i < _choiceSignals.Count; i++)
                if (_choiceWanted.Contains(_choiceSignals[i])) choices.Add(new MGRStopApproach { Outward = _choiceOffsets[i], Stop = SignalHidePolicy.One });
            WriteChoices(node, choices);
            return true;
        }

        private bool HasNodeSignals(Entity node, Entity signal)
        {
            if (!Live(node) || !EntityManager.HasComponent<TrafficLights>(node)) return false;
            CollectJunctionSignals(node, _choiceSignals);
            return _choiceSignals.Contains(signal);
        }

        private List<MGRStopApproach> CopyOtherChoices(Entity node)
        {
            var result = new List<MGRStopApproach>();
            if (EntityManager.HasBuffer<MGRStopApproach>(node))
                foreach (var choice in EntityManager.GetBuffer<MGRStopApproach>(node, true)) if (!SignalHidePolicy.Owns(choice.Stop)) result.Add(choice);
            return result;
        }

        private void WriteChoices(Entity node, List<MGRStopApproach> choices)
        {
            if (choices.Count == 0) EntityManager.RemoveComponent<MGRStopApproach>(node);
            else
            {
                if (!EntityManager.HasBuffer<MGRStopApproach>(node)) EntityManager.AddBuffer<MGRStopApproach>(node);
                var buffer = EntityManager.GetBuffer<MGRStopApproach>(node); buffer.Clear();
                foreach (var choice in choices) buffer.Add(choice);
            }
            Queue(World, node);
        }
    }
}
