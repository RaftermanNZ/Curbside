using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace MedianGrassReplacement.Systems
{
    // Two road upgrades: hide every stop line at a junction, or the one on the
    // selected approach. Left-click hides, right-click shows.
    public partial class StopLineVisibilityTool : ToolBaseSystem
    {
        internal const string AllAsset = "MGR Hide Stop Lines", OneAsset = "MGR Hide One Stop Line";
        private const float BarWidth = 1f;
        private PrefabBase _selected;
        private readonly UpgradeDrag _drag = new UpgradeDrag();
        private readonly List<StopLineVisibility.Bar> _bars = new List<StopLineVisibility.Bar>();
        private bool Single => _selected?.name == OneAsset;
        internal static bool IsAsset(string name) => name == AllAsset || name == OneAsset;

        public override string toolID => "MGRStopLineVisibility";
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
            if (!SectionUpgradeTargeting.TryRoad(EntityManager, hit.m_Owner, position, out var road)) return;
            var edge = EntityManager.GetComponentData<Edge>(road);
            Entity node = EntityManager.HasComponent<EdgeGeometry>(road)
                ? NativeCrosswalkTargeting.NearEnd(EntityManager.GetComponentData<EdgeGeometry>(road), position) ? edge.m_End : edge.m_Start
                : new UpgradeNetworkGraph(EntityManager).NearestNode(road, position);
            if (!UpgradeDragTarget.Live(EntityManager, node)) return;
            var target = new UpgradeDragTarget(node, Single ? road : Entity.Null);
            if (!_drag.Active) { if (ReadTarget(target)) DrawBars(); return; }
            // A drag starts on a stop line, then follows the road like stop signs do.
            if (!_drag.Anchored && !ReadTarget(target)) return;
            if (!_drag.RouteTo(EntityManager, _drag.Anchored ? new UpgradeDragTarget(node) : target, position)) return;
            var anchor = _drag.Anchor;
            AddTarget(anchor);
            var direction = Single ? ApproachStopSystem.Away(EntityManager, anchor.Part, anchor.Owner) : default;
            foreach (var step in _drag.Steps)
            {
                if (step.To == anchor.Owner) continue;
                if (!Single) { AddTarget(new UpgradeDragTarget(step.To)); continue; }
                var approach = ApproachStopSystem.MatchApproach(EntityManager, step.To, direction);
                if (approach != Entity.Null) AddTarget(new UpgradeDragTarget(step.To, approach));
            }
        }

        // Reads the target's stop lines. A saved choice whose line is gone (the
        // lights or sign were removed) can still be cleared.
        private bool ReadTarget(UpgradeDragTarget target)
        {
            StopLineVisibility.CopyBars(World, target.Owner, target.Part, _bars);
            return _bars.Count != 0 || (target.Part == Entity.Null ? StopLineVisibility.HasChoice(EntityManager, target.Owner, out _)
                : StopLineVisibility.Hides(EntityManager, target.Owner, target.Part));
        }

        private void AddTarget(UpgradeDragTarget target)
        {
            if (!UpgradeDragTarget.Live(EntityManager, target.Owner) || !ReadTarget(target) || !_drag.Add(target, default, 0f)) return;
            foreach (var bar in _bars) _drag.AddHighlight(bar.Curve, BarWidth);
        }

        // Green lines are visible, orange ones are already hidden.
        private void DrawBars()
        {
            if (_bars.Count == 0) return;
            var buffer = World.GetOrCreateSystemManaged<Game.Rendering.OverlayRenderSystem>().GetBuffer(out var pending);
            pending.Complete();
            foreach (var bar in _bars)
                buffer.DrawCurve(bar.Hidden ? new UnityEngine.Color(1f, .55f, .3f, .8f) : new UnityEngine.Color(.15f, 1f, .3f, .8f), bar.Curve, BarWidth);
        }

        private void ApplyDragTarget(UpgradeDragTarget target, bool show)
        {
            bool changed = target.Part == Entity.Null ? StopLineVisibility.SetAll(World, target.Owner, !show)
                : StopLineVisibility.SetApproach(World, target.Owner, target.Part, !show);
            if (!changed) return;
            Mod.Log.Info("Stop line visibility: " + _selected.name + " node=" + target.Owner + " show=" + show);
            UpgradeFeedback.Report(_selected.name, show ? "Stop lines shown again." : "Stop lines hidden. Vehicles still stop.");
        }
    }
}
