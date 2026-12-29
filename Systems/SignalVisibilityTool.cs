using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace MedianGrassReplacement.Systems
{
    // Two road upgrades: hide every light at a junction, or the light nearest
    // the cursor. Left-click hides, right-click shows.
    public partial class SignalVisibilityTool : ToolBaseSystem
    {
        internal const string AllAsset = "MGR Hide Traffic Lights", OneAsset = "MGR Hide One Traffic Light";
        private const float BrushDistance = 6f;
        private PrefabBase _selected;
        private readonly UpgradeDrag _drag = new UpgradeDrag();
        private readonly List<FarSideLightSystem.JunctionSignal> _signals = new List<FarSideLightSystem.JunctionSignal>();
        private bool Single => _selected?.name == OneAsset;
        internal static bool IsAsset(string name) => name == AllAsset || name == OneAsset;

        public override string toolID => "MGRSignalVisibility";
        public override PrefabBase GetPrefab() => _selected;
        public override bool TrySetPrefab(PrefabBase prefab)
        {
            if (prefab == null || !IsAsset(prefab.name)) return false;
            if (_selected != prefab) { _selected = prefab; m_ToolSystem.EventPrefabChanged?.Invoke(prefab); }
            return true;
        }
        protected override void OnStartRunning() { base.OnStartRunning(); applyAction.shouldBeEnabled = true; secondaryApplyAction.shouldBeEnabled = true; cancelAction.shouldBeEnabled = true; }
        protected override void OnStopRunning() { _drag.Reset(); base.OnStopRunning(); }
        public override void InitializeRaycast()
        {
            base.InitializeRaycast();
            m_ToolRaycastSystem.typeMask = TypeMask.Net;
            m_ToolRaycastSystem.netLayerMask = Layer.Road;
            m_ToolRaycastSystem.collisionMask = CollisionMask.OnGround | CollisionMask.Overground;
        }

        protected override JobHandle OnUpdate(JobHandle deps)
        {
            if (m_ToolSystem.activeTool != this || Mod.Saving) { _drag.Reset(); return deps; }
            if (UpgradeInputPolicy.CancelPressed(cancelAction.WasPressedThisFrame()))
            {
                _drag.Reset();
                m_ToolSystem.activeTool = m_DefaultToolSystem;
                return deps;
            }
            var phase = _drag.Read(_selected, m_HasFocus, applyAction.WasPressedThisFrame(),
                secondaryApplyAction.WasPressedThisFrame(), applyAction.IsPressed(), secondaryApplyAction.IsPressed(), rawPrimary: true);
            if (phase == UpgradeDrag.Phase.Commit)
            {
                if (_drag.Count != 0) { deps.Complete(); deps = default; }
                _drag.Commit(ApplyDragTarget);
                return deps;
            }
            UpdateHover();
            if (phase == UpgradeDrag.Phase.Collect) _drag.Draw(World.GetOrCreateSystemManaged<Game.Rendering.OverlayRenderSystem>());
            return deps;
        }

        private void UpdateHover()
        {
            if (!m_HasFocus || UpgradeInputPolicy.PointerBlocked || !m_ToolRaycastSystem.GetRaycastResult(out var hit)) return;
            var position = hit.m_Hit.m_HitPosition;
            if (!TryJunction(hit.m_Owner, position, out var node)) return;
            var signals = World.GetOrCreateSystemManaged<FarSideLightSystem>();
            if (Single)
            {
                if (!CanTarget(node) || !TryNearest(signals, node, position, out var light)) return;
                if (!_drag.Active) DrawLights(light);
                else if (_drag.Count == 0 || math.distance(light.Position.xz, position.xz) <= BrushDistance)
                    _drag.Add(new UpgradeDragTarget(node, light.Actor), light.Position, 1.5f);
                return;
            }
            if (!_drag.Active)
            {
                if (!CanTarget(node)) return;
                signals.CopyJunctionSignals(node, _signals);
                DrawLights(_signals.ToArray());
                return;
            }
            if (!_drag.RouteTo(EntityManager, new UpgradeDragTarget(node), position)) return;
            AddJunction(_drag.Anchor.Owner);
            var steps = _drag.Steps;
            for (int i = 0; i < steps.Count; i++) AddJunction(steps[i].To);
        }

        private void AddJunction(Entity node) { if (CanTarget(node)) _drag.AddNode(EntityManager, node); }

        private bool TryJunction(Entity hit, float3 position, out Entity node)
        {
            node = hit;
            if (EntityManager.HasComponent<Temp>(node)) node = EntityManager.GetComponentData<Temp>(node).m_Original;
            for (int i = 0; i < 8 && !EntityManager.HasComponent<Node>(node) && !EntityManager.HasComponent<Edge>(node) && EntityManager.HasComponent<Owner>(node); i++)
                node = EntityManager.GetComponentData<Owner>(node).m_Owner;
            if (EntityManager.HasComponent<Edge>(node))
            {
                var edge = EntityManager.GetComponentData<Edge>(node);
                if (EntityManager.HasComponent<EdgeGeometry>(node))
                    node = NativeCrosswalkTargeting.NearEnd(EntityManager.GetComponentData<EdgeGeometry>(node), position) ? edge.m_End : edge.m_Start;
                else node = new UpgradeNetworkGraph(EntityManager).NearestNode(node, position);
            }
            return UpgradeDragTarget.Live(EntityManager, node) && EntityManager.HasComponent<Node>(node) && EntityManager.HasBuffer<ConnectedEdge>(node);
        }

        // Rail crossings and movable bridges use the same component for barriers.
        // A junction that lost its lights can still be cleared of a saved choice.
        private bool CanTarget(Entity node) => UpgradeDragTarget.Live(EntityManager, node) && (!EntityManager.HasComponent<TrafficLights>(node)
            ? FarSideLightSystem.HidesSignals(EntityManager, node, out _) : (EntityManager.GetComponentData<TrafficLights>(node).m_Flags & (TrafficLightFlags.LevelCrossing | TrafficLightFlags.MoveableBridge)) == 0);

        private bool TryNearest(FarSideLightSystem system, Entity node, float3 position, out FarSideLightSystem.JunctionSignal nearest)
        {
            nearest = default; float best = float.MaxValue;
            system.CopyJunctionSignals(node, _signals);
            foreach (var signal in _signals)
            {
                float distance = math.distancesq(signal.Position.xz, position.xz);
                if (distance < best) { best = distance; nearest = signal; }
            }
            return nearest.Actor != Entity.Null;
        }

        // Green lights are visible, orange ones are already hidden.
        private void DrawLights(params FarSideLightSystem.JunctionSignal[] lights)
        {
            if (lights.Length == 0) return;
            var buffer = World.GetOrCreateSystemManaged<Game.Rendering.OverlayRenderSystem>().GetBuffer(out var pending);
            pending.Complete();
            foreach (var light in lights)
                buffer.DrawCircle(light.Hidden ? new UnityEngine.Color(1f, .55f, .3f, .8f) : new UnityEngine.Color(.15f, 1f, .3f, .8f), light.Position, 1.5f);
        }

        private void ApplyDragTarget(UpgradeDragTarget target, bool show)
        {
            var node = target.Owner;
            if (!CanTarget(node)) return;
            var signals = World.GetOrCreateSystemManaged<FarSideLightSystem>();
            bool changed = target.Part == Entity.Null ? signals.SetEverySignalHidden(node, !show) : signals.SetSignalHidden(node, target.Part, !show);
            if (!changed) return;
            Mod.Log.Info("Traffic light visibility: " + _selected.name + " node=" + node + " show=" + show);
            UpgradeFeedback.Report(_selected.name, show ? "Traffic lights shown again." : "Traffic lights hidden. The junction still follows its signals.");
        }
    }
}
