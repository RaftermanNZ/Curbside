using Game;

using Game.Prefabs;

using Unity.Collections;

using Unity.Entities;

namespace MedianGrassReplacement.Systems

{

    public partial class UpgradeAssetsSystem : GameSystemBase

    {

        internal static readonly string[] Names = { "RDC Hide Arrows", "RDC Hide Speed Decals", "RDC Hide Both", NodeLineUpgradeTool.AssetName, FarSideLightUpgradeTool.AssetName, GardenCityLightPolicy.AssetName, GardenCityLightPolicy.WireAsset, GardenCityLightPolicy.MastAsset, RoadSideUpgrades.DecalAsset, VisualPowerlineSystem.AssetName, ParkingBanPolicy.AssetName, ApproachStopTool.AssetName, ApproachStopTool.SingleAssetName, CenterlineVisibility.AssetName, ApproachStopTool.YieldAssetName, ApproachStopTool.SingleYieldAssetName, CenterlineUpgradePolicy.Single, CenterlineUpgradePolicy.Double, CenterlineUpgradePolicy.WhiteSingle, CenterlineUpgradePolicy.WhiteDouble, CenterlineUpgradePolicy.YellowSingle, CenterlineUpgradePolicy.YellowDouble, StreetLightingSystem.AssetName, SegmentUpgradePolicy.All, SegmentUpgradePolicy.Lanes, SegmentUpgradePolicy.Edges, SegmentUpgradePolicy.ResetLines, SegmentUpgradePolicy.ResetParking, SegmentUpgradePolicy.ResetAll, RoadFeatureInspector.AssetName, NodeLineUpgradeTool.EdgeAssetName, SegmentUpgradePolicy.Native, LaneDividerPolicy.AssetName, LaneDividerPolicy.Short, LaneDividerPolicy.Long, SectionEdgePolicy.AssetName, EdgeUpgradePolicy.Yellow, EdgeUpgradePolicy.DoubleWhite, EdgeUpgradePolicy.DoubleYellow, CrosswalkUpgradeSystem.FullTName, CrosswalkUpgradeSystem.DividerOnlyName, ParkingHatchPolicy.AssetName, LaneDividerPolicy.Yellow,LaneDividerPolicy.YellowShort,LaneDividerPolicy.YellowLong,LineShapePolicy.Visibility,ParkingHatchPolicy.Yellow,PassingLinePolicy.White,PassingLinePolicy.Yellow, GardenCityLightPolicy.MetalWireAsset, GardenCityLightPolicy.FloridaAsset, VanillaDividerPolicy.Asset, SignalVisibilityTool.AllAsset, SignalVisibilityTool.OneAsset };

        private readonly PrefabBase[] _assets = new PrefabBase[Names.Length]; private EntityQuery _sources; private PrefabSystem _prefabs; private UIGroupPrefab _group; private Entity _source; private bool _created, _registered, _missingLogged;
        private int _waitUntil, _nextLockCheck;

        internal PrefabBase FindAsset(string name) { for(int i=0;i<Names.Length;i++)if(Names[i]==name)return _assets[i];return null; }

        internal static byte Mask(string name) { for (int i = 0; i < 3; i++) if (name == Names[i]) return (byte)(i + 1); return 0; }

        protected override void OnCreate() { base.OnCreate(); _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>(); _sources = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<PlaceableNetData>()); _waitUntil = int.MaxValue; }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if ((mode & GameMode.GameOrEditor) != GameMode.None) { Enabled = true; _registered = false; _missingLogged = false; _waitUntil = UnityEngine.Time.frameCount + 600; }
        }

        // Every Curbside tool is a copy of the game's Crosswalk road upgrade, but
        // it does not share its milestone lock: Curbside tools are available from
        // the start of a new city. Another mod may move Crosswalk out of its
        // toolbar group or strip its UI entry; the tools still register then.
        private bool _relockLogged;

        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode) { base.OnGamePreload(purpose, mode); _recovery.Reset(this, null); }
        protected override void OnUpdate()
        {
            try
            {
                if (!_created)
                {
                    NetPrefab found = null; Entity foundEntity = Entity.Null;
                    using (var items = _sources.ToEntityArray(Allocator.Temp)) foreach (var entity in items)
                        {
                            if (!_prefabs.TryGetPrefab<NetPrefab>(entity, out var candidate) || candidate == null || candidate.name != "Crosswalk") continue;
                            bool grouped = candidate.GetComponent<UIObject>()?.m_Group != null;
                            if (found == null || grouped) { found = candidate; foundEntity = entity; }
                            if (grouped) break;
                        }
                    if (found == null)
                    {
                        if (!_missingLogged && UnityEngine.Time.frameCount >= _waitUntil)
                        {
                            _missingLogged = true;
                            Mod.Log.Warn("Curbside tools unavailable: the game's Crosswalk road upgrade was not found. Another mod may have removed or replaced it.");
                        }
                        return;
                    }
                    var source = found; var original = source.GetComponent<UIObject>();
                    _group = original?.m_Group; _source = foundEntity; var icons = new[] { "HideArrows.svg", "HideSpeed.svg", "HideBoth.svg", "HideNodeLines.svg", "FarSideLights.svg", "FarSideLights.svg", "FarSideLights.svg", "FarSideLights.svg", "CurbsideDecals.svg", "VisualPowerlines.svg", "NoParking.svg", "TwoWayStop.svg", "OneWayStop.svg", "HideCenterline.svg", "TwoWayYield.svg", "OneWayYield.svg", "SingleYellow.svg", "DoubleYellow.svg", "CenterSingleWhite.svg", "CenterDoubleWhite.svg", "CenterSingle.svg", "CenterDouble.svg", "StreetLights.svg", "HideAllLines.svg", "HideLaneLines.svg", "HideEdgeLines.svg", "ResetLines.svg", "ResetParking.svg", "ResetSection.svg", "InspectRoad.svg", "JunctionEdges.svg", "HideNativeLines.svg", "LaneDividers.svg", "LaneDividers.svg", "LaneDividers.svg", "SectionEdges.svg", "YellowEdges.svg", "DoubleWhiteEdges.svg", "DoubleYellowEdges.svg", "ParkingTs.svg", "ParkingNotched.svg", "ParkingHatch.svg", "YellowDashStandard.svg", "YellowDashShort.svg", "YellowDashLong.svg","HideAllLines.svg","ParkingHatchYellow.svg","PassingWhite.svg","PassingYellow.svg", "FarSideLights.svg", "FarSideLights.svg", "LaneDividers.svg", "HideTrafficLights.svg", "HideOneTrafficLight.svg" };
                    int priority = original != null ? original.m_Priority : 0;
                    for (int i = 0; i < Names.Length; i++) { var asset = source.Clone(Names[i]); var ui = asset.GetComponent<UIObject>() ?? asset.AddComponent<UIObject>(); ui.m_Group = null; ui.m_Priority = priority + 20 + i; ui.m_Icon = "coui://mgr-icons/" + icons[i]; _assets[i] = asset; _prefabs.AddPrefab(asset); }
                    _created = true;
                }

                if (!_registered)
                {
                    bool hasGroup = _group != null && _prefabs.TryGetEntity(_group, out var groupEntity) && EntityManager.HasBuffer<UIGroupElement>(groupEntity);
                    Entity group = hasGroup && _prefabs.TryGetEntity(_group, out var g) ? g : Entity.Null;
                    for (int i = 0; i < Names.Length; i++)
                        if (!_prefabs.TryGetEntity(_assets[i], out var entity) || !EntityManager.HasComponent<UIObjectData>(entity))
                        {
                            if (!_missingLogged && UnityEngine.Time.frameCount >= _waitUntil)
                            {
                                _missingLogged = true;
                                Mod.Log.Warn("Curbside tools are still waiting for the game to initialize " + Names[i] + "; they stay unavailable until it does.");
                            }
                            return;
                        }
                    for (int i = 0; i < Names.Length; i++)
                    {
                        _prefabs.TryGetEntity(_assets[i], out var entity);
                        if (group != Entity.Null) { var elements=EntityManager.GetBuffer<UIGroupElement>(group);for(int index=elements.Length-1;index>=0;index--)if(elements[index].m_Prefab==entity)elements.RemoveAt(index); }
                        var data = EntityManager.GetComponentData<UIObjectData>(entity); data.m_Group = Entity.Null; EntityManager.SetComponentData(entity, data);
                    }
                    _registered = true;
                    int cleared = Unlock();
                    Mod.Log.Info("Curbside tools registered: " + Names.Length + " from the game's Crosswalk road upgrade (toolbar group=" + (_group != null ? _group.name : "none") + ", unlocked from milestone 0; cleared " + cleared + " copied locks).");
                    _nextLockCheck = UnityEngine.Time.frameCount + 60;
                    return;
                }

                // The copies keep Crosswalk's unlock requirement, so the game may lock
                // them again when it re-evaluates milestones. Clear that each second.
                if (UnityEngine.Time.frameCount < _nextLockCheck) return;
                _nextLockCheck = UnityEngine.Time.frameCount + 60;
                int relocked = Unlock();
                if (relocked == 0 || _relockLogged) return;
                _relockLogged = true;
                Mod.Log.Info("Curbside tools: the game locked " + relocked + " Curbside tools again; they were unlocked. Logged once per session.");
            }
            catch (System.Exception error) { _recovery.Fail(this, error, "Curbside tool registration stopped."); }
        }

        // Returns how many tools were locked. Lock state is the Locked flag alone.
        // Unlock is the game's one-frame event naming an unlocked prefab; it never
        // belongs on a prefab entity.
        private int Unlock()
        {
            int cleared = 0;
            for (int i = 0; i < Names.Length; i++)
                if (_prefabs.TryGetEntity(_assets[i], out var entity)) cleared += Unlock(EntityManager, entity);
            // The crosswalk and parking tools are separate Crosswalk copies.
            var crossings = World.GetExistingSystemManaged<CrosswalkUpgradeSystem>();
            if (crossings == null) return cleared;
            foreach (var asset in crossings.ToolAssets())
                if (asset != null && _prefabs.TryGetEntity(asset, out var entity)) cleared += Unlock(EntityManager, entity);
            return cleared;
        }

        internal static int Unlock(EntityManager manager, Entity entity)
        {
            if (!manager.Exists(entity) || !manager.HasComponent<Locked>(entity) || !manager.IsComponentEnabled<Locked>(entity)) return 0;
            manager.SetComponentEnabled<Locked>(entity, false);
            return 1;
        }
    }

}
