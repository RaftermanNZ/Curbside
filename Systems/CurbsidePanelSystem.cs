using Colossal.UI.Binding;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.UI;
using Unity.Entities;
namespace MedianGrassReplacement.Systems
{
    public partial class CurbsidePanelSystem : UISystemBase
    {
        internal sealed class Entry
        {
            internal readonly string Asset,Title,Group,Icon,Hint;
            internal Entry(string asset,string title,string group,string icon,string hint){Asset=asset;Title=title;Group=group;Icon=icon;Hint=hint;}
        }
        private const string DragHint = " Drag along a connected road, then release. Drag with the right button to remove or restore where supported.";
        private static string ToolHint(Entry entry)
        {
            if (entry.Group == "Crosswalks" || entry.Asset == RoadFeatureInspector.AssetName || entry.Asset == NodeSplitTool.AssetName)
                return entry.Hint;
            bool snap = LineShapePolicy.Style(entry.Asset) != 0 || entry.Asset == LineShapePolicy.Visibility;
            return entry.Hint + DragHint + (snap ? " Start on the line and on the segment or junction you want to edit." : "");
        }
        internal static readonly Entry[] Entries={
            new Entry(CrosswalkUpgradeSystem.LineName,"Lined crosswalk","Crosswalks","LineCrosswalk.svg","One crossing. Click creates or converts; right-click removes the crossing."),
            new Entry(CrosswalkUpgradeSystem.InvisibleName,"Invisible crosswalk","Crosswalks","InvisibleCrosswalk.svg","One crossing. Click keeps pedestrian function without paint; right-click restores previous paint."),
            new Entry(CrosswalkUpgradeSystem.MarkedName,"Marked parking bays","Parking","ParkingMarked.svg","One roadside. Fixed bays and boundary/T paint; right-click restores native layout."),
            new Entry(CrosswalkUpgradeSystem.UnmarkedName,"Unmarked parking bays","Parking","ParkingUnmarked.svg","One roadside. Spacing and junction setback without bay paint; right-click restores native layout."),
            new Entry(CrosswalkUpgradeSystem.TOnlyName,"T-mark parking bays","Parking","ParkingTs.svg","One roadside. Fixed bays with T markers; right-click restores native layout."),
            new Entry(CrosswalkUpgradeSystem.NotchedName,"Parking dividers to curb","Parking","ParkingNotched.svg","One roadside. Fixed bays with dividers; right-click restores native layout."),
            new Entry(ParkingBanPolicy.AssetName,"No parking","Parking","NoParking.svg","One roadside. Bans parking and ensures a curb line; right-click restores parking and its prior bay style."),
            new Entry(CenterlineUpgradePolicy.Single,"Single centerline","Markings","SingleYellow.svg","Section or supported node. Adds or replaces the center marking, or median pavement edges, in the resolved theme; right-click removes the centerline, including native paint."),
            new Entry(CenterlineUpgradePolicy.Double,"Double centerline","Markings","DoubleYellow.svg","Section or supported node. Adds or replaces paired center/median pavement markings in the resolved theme; right-click removes the centerline, including native paint."),
            new Entry(StreetLightingSystem.AssetName,"Street lights","Decoration","StreetLights.svg","Hover a segment or junction to target its lamps independently. Click enables authored lighting; right-click hides only lamps owned by that target. Traffic signals are unchanged."),
            new Entry(CenterlineVisibility.AssetName,"Hide centerline","Visibility","HideCenterline.svg","Section or node. Hides native and existing Curbside center paint; later additions can replace it. Right-click restores underlying center markings."),
            new Entry(NodeLineUpgradeTool.AssetName,"Hide junction lines","Visibility","HideNodeLines.svg","One junction and its connections. Keeps crossings and stop bars; right-click restores lines."),
            new Entry("RDC Hide Arrows","Hide lane arrows","Visibility","HideArrows.svg","One roadside. Right-click restores arrows; other markings remain."),
            new Entry("RDC Hide Speed Decals","Hide speed decals","Visibility","HideSpeed.svg","One roadside. Right-click restores speed decals."),
            new Entry("RDC Hide Both","Hide arrows and speed decals","Visibility","HideBoth.svg","One roadside. Right-click restores these decals."),
            new Entry(ApproachStopTool.SingleAssetName,"One-way stop","Traffic","OneWayStop.svg","One junction approach. Right-click clears that approach; signal junctions are excluded."),
            new Entry(ApproachStopTool.AssetName,"Two-way stops","Traffic","TwoWayStop.svg","Selected approach and aligned opposite. Right-click clears that pair; signal junctions are excluded."),
            new Entry(ApproachStopTool.SingleYieldAssetName,"One-way yield","Traffic","OneWayYield.svg","One junction approach. Right-click clears that approach; signal junctions are excluded."),
            new Entry(ApproachStopTool.YieldAssetName,"Two-way yields","Traffic","TwoWayYield.svg","Selected approach and aligned opposite. Right-click clears that pair; signal junctions are excluded."),
            new Entry(GardenCityLightPolicy.AssetName,"Garden City traffic lights","Traffic","FarSideLights.svg","One junction. Fits Garden City signals to approaching lanes and places them far side. Right-click removes traffic lights."),
            new Entry(GardenCityLightPolicy.WireAsset,"Span-wire traffic lights","Traffic","FarSideLights.svg","One junction. Suspended vertical signals over approaching lanes. Right-click removes traffic lights."),
            new Entry(GardenCityLightPolicy.MastAsset,"Rigid mast-arm traffic lights","Traffic","FarSideLights.svg","One junction. Galvanized mast arms and yellow vertical signals, fitted to approaching lanes. Right-click removes traffic lights."),
            new Entry(FarSideLightUpgradeTool.AssetName,"Far-side traffic lights","Traffic","FarSideLights.svg","One junction. Adds lights if needed and moves them far side; right-click removes traffic lights."),
            new Entry(RoadSideUpgrades.DecalAsset,"Road-wear decals","Decoration","CurbsideDecals.svg","One roadside by default; enable both sides in Options. Right-click removes the highlighted target. Maximum decals can be adjusted in Options â†’ The Curbside Mod â†’ Textures."),
            new Entry(VisualPowerlineSystem.AssetName,"Decorative powerlines","Decoration","VisualPowerlines.svg","One roadside. Decorative poles and wires only; right-click removes the selected run."),
            new Entry(SegmentUpgradePolicy.All,"Hide all road lines","Visibility","HideAllLines.svg","Selected section or node: native and existing Curbside lane, center and edge paint. Keeps crossings and stop bars. Right-click restores visibility."),
            new Entry(SegmentUpgradePolicy.Lanes,"Hide lane and edge lines","Visibility","HideLaneLines.svg","Selected section or node: native and existing Curbside divider/edge paint hidden; center and median kept. Right-click restores visibility."),
            new Entry(SegmentUpgradePolicy.Edges,"Hide edge lines","Visibility","HideEdgeLines.svg","Native and existing Curbside section or node edge paint hidden; later additions can replace it. Right-click restores visibility."),
            new Entry(SegmentUpgradePolicy.ResetLines,"Restore line defaults","Restore","ResetLines.svg","Click clears selected section or node line style and visibility overrides. Keeps parking behavior and global settings. Right-click does nothing."),
            new Entry(SegmentUpgradePolicy.ResetParking,"Restore parking defaults","Restore","ResetParking.svg","Click restores native parking on both sides and removes Curbside bay/no-parking upgrades. Right-click does nothing."),
            new Entry(SegmentUpgradePolicy.ResetAll,"Reset Curbside upgrades","Restore","ResetSection.svg","Click clears this section's Curbside upgrades and its approach choices. Shared junction hide/reverse upgrades also reset. Keeps native crossings and global settings. Right-click does nothing."),
            new Entry(RoadFeatureInspector.AssetName,"Inspect road","Markings","InspectRoad.svg","Hover to see applied Curbside tools."),
            new Entry(NodeLineUpgradeTool.EdgeAssetName,"Junction edge lines","Markings","JunctionEdges.svg","One junction. Connects road edge lines at their curb offset, including over hidden native junction paint. Right-click removes junction edge paint, including native lines."),
            new Entry(SegmentUpgradePolicy.Native,"Hide vanilla lines","Visibility","HideNativeLines.svg","Section or selected node. Hides native road-line paint while keeping Curbside additions, crossings and stop bars. Right-click restores native paint."),
            new Entry(SignalVisibilityTool.AllAsset,"Hide all traffic lights","Visibility","HideTrafficLights.svg","One junction. Hides every traffic light model; signals keep controlling traffic and pedestrians. Right-click shows them again."),
            new Entry(SignalVisibilityTool.OneAsset,"Hide one traffic light","Visibility","HideOneTrafficLight.svg","The traffic light nearest the cursor, with any others on the same pole. Signals keep controlling traffic. Right-click shows it again."),
            new Entry(CenterlineUpgradePolicy.WhiteSingle,"White line","Markings","CenterSingleWhite.svg","Hover the center, either edge or lane dividers to select it. Works on sections and supported junction/transition paths. Click adds; right-click removes only the highlighted line category, including native paint."),
            new Entry(CenterlineUpgradePolicy.WhiteDouble,"Double white line","Markings","CenterDoubleWhite.svg","Hover the center, either edge or lane dividers to select it. Works on sections and supported junction/transition paths. Click adds; right-click removes only the highlighted line category, including native paint."),
            new Entry(CenterlineUpgradePolicy.YellowSingle,"Yellow line","Markings","CenterSingle.svg","Hover the center, either edge or lane dividers to select it. Works on sections and supported junction/transition paths. Click adds; right-click removes only the highlighted line category, including native paint."),
            new Entry(CenterlineUpgradePolicy.YellowDouble,"Double yellow line","Markings","CenterDouble.svg","Hover the center, either edge or lane dividers to select it. Works on sections and supported junction/transition paths. Click adds; right-click removes only the highlighted line category, including native paint."),
            new Entry(LaneDividerPolicy.Short,"White short-dash line","Markings","WhiteDashShort.svg","Hover center, edges or dividers on a section or supported node. Click adds short white dashes; right-click removes highlighted category."),
            new Entry(LaneDividerPolicy.Long,"White long-dash line","Markings","WhiteDashLong.svg","Hover center, edges or dividers on a section or supported node. Click adds long white dashes; right-click removes highlighted category."),
            new Entry(LaneDividerPolicy.AssetName,"White standard-dash line","Markings","WhiteDashStandard.svg","Hover center, edges or dividers on a section or supported node. Click adds white standard dashes; right-click removes highlighted category."),
            new Entry(SectionEdgePolicy.AssetName,"White edge line","Markings","SectionEdges.svg","Hover one section side or a whole intersection/transition node. Click applies white edge paint; right-click removes its edge category, including native paint."),
            new Entry(EdgeUpgradePolicy.Yellow,"Yellow edge line","Markings","YellowEdges.svg","One section side or a whole intersection/transition node. Click applies; right-click removes edge paint."),
            new Entry(EdgeUpgradePolicy.DoubleWhite,"Double white edge line","Markings","DoubleWhiteEdges.svg","One section side or a whole intersection/transition node. Click applies; right-click removes edge paint."),
            new Entry(EdgeUpgradePolicy.DoubleYellow,"Double yellow edge line","Markings","DoubleYellowEdges.svg","One section side or a whole intersection/transition node. Click applies; right-click removes edge paint."),
            new Entry(CrosswalkUpgradeSystem.FullTName,"Full-depth T parking bays","Parking","ParkingTs.svg","One roadside. Full-depth T dividers without a continuous lane line. Right-click restores native bays."),
            new Entry(CrosswalkUpgradeSystem.DividerOnlyName,"Parking dividers only","Parking","ParkingNotched.svg","One roadside. Transverse bay dividers without a continuous lane line. Right-click restores native bays."),
            new Entry(ParkingHatchPolicy.AssetName,"Parking-end hatching","Parking","ParkingHatch.svg","One roadside. End length uses Parking setback in settings, without whole-bay rounding. Paints excluded space only; optional commercial entrances. Right-click removes hatching only. Does not change parking/access.")
            ,new Entry(LaneDividerPolicy.Yellow,"Yellow standard-dash line","Markings","YellowDashStandard.svg","Hover center, edges or dividers on a section or supported node. Click adds yellow standard dashes; right-click removes highlighted category."),
            new Entry(LaneDividerPolicy.YellowShort,"Yellow short-dash line","Markings","YellowDashShort.svg","Hover center, edges or dividers on a section or supported node. Click adds yellow short dashes; right-click removes highlighted category."),
            new Entry(LaneDividerPolicy.YellowLong,"Yellow long-dash line","Markings","YellowDashLong.svg","Hover center, edges or dividers on a section or supported node. Click adds yellow long dashes; right-click removes highlighted category.")
            ,new Entry(LineShapePolicy.Visibility,"Hide selected line","Visibility","HideAllLines.svg","Hover center, either edge or lane dividers on a section or supported node. Click hides highlighted category including Curbside paint; right-click restores its default paint."),
            new Entry(ParkingHatchPolicy.Yellow,"Yellow parking-end hatching","Parking","ParkingHatchYellow.svg","One roadside. Yellow end hatching uses the same setback and access rules. Right-click removes hatching of either color on this side; parking kept.")
            ,new Entry(PassingLinePolicy.White,"White passing line","Markings","PassingWhite.svg","Hover center, edges or dividers on roads or supported nodes. Click adds solid/dashed pair with dashes toward the road or node center. Right-click removes highlighted category."),
            new Entry(PassingLinePolicy.Yellow,"Yellow passing line","Markings","PassingYellow.svg","Hover center, edges or dividers on roads or supported nodes. Click adds solid/dashed pair with dashes toward the road or node center. Right-click removes highlighted category."),
            new Entry(GardenCityLightPolicy.MetalWireAsset,"Metal-pole span-wire signals","Traffic","FarSideLights.svg","Vertical signal heads on galvanized metal span-wire poles. Right-click removes traffic lights."),
            new Entry(GardenCityLightPolicy.FloridaAsset,"Florida horizontal traffic lights","Traffic","FarSideLights.svg","Horizontal black signals on rigid mast arms. Uses existing lane anchors and retains native lights where sign clearance or signal spacing does not fit. Right-click removes traffic lights."),
            new Entry(VanillaDividerPolicy.Asset,"Vanilla white dashed line","Markings","LaneDividers.svg",
                "Applies stock white dashed paint to supported centerlines, edges, and lane dividers. Right-click removes the selected paint.")
        };
        private ToolSystem _tools;private PrefabSystem _prefabs;
        private ValueBinding<string> _features;private float _nextInspect;
        private RawValueBinding _catalog;private ValueBinding<string> _status;private ValueBinding<int> _active;
        private ValueBinding<bool> _curbsidePreviews;
        internal void UpdatePreviewMode(bool enabled) => _curbsidePreviews?.Update(enabled);
        private void SetPreviewModeFromPanel(bool enabled)
        {
            if (Mod.Settings != null) Mod.Settings.CurbsidePreviews = enabled;
        }
        private RawValueBinding _translations;
        private int _translationRevision = -1;
        private bool _open;private float _nextRefresh;
        private bool _signalMenuReadyLogged;
        private readonly byte[] _catalogStates = new byte[Entries.Length];
        private int _catalogCount, _publishedActive = -1;
        private string _publishedStatus, _publishedFeatures;
        public override GameMode gameMode=>GameMode.GameOrEditor;
        protected override void OnCreate()
        {
            base.OnCreate();_tools=World.GetOrCreateSystemManaged<ToolSystem>();_prefabs=World.GetOrCreateSystemManaged<PrefabSystem>();
            _publishedFeatures = "Choose Inspect road and hover a section.";
            _publishedStatus = "Choose a tool. Click once or drag across targets. Release to apply.";
            AddBinding(_features=new ValueBinding<string>("curbside","roadFeatures",_publishedFeatures));

            AddBinding(_translations=new RawValueBinding("curbside","translations",WriteTranslations));
            AddBinding(_catalog=new RawValueBinding("curbside","tools",WriteCatalog));
            AddBinding(_status=new ValueBinding<string>("curbside","status",_publishedStatus));
            AddBinding(_active=new ValueBinding<int>("curbside","active",-1));
            AddBinding(new TriggerBinding<bool>("curbside","setOpen",SetOpen));
            AddBinding(new TriggerBinding<int>("curbside","select",Select));
            AddBinding(new TriggerBinding("curbside","leaveTool",() => TryLeave()));
            AddBinding(_curbsidePreviews=new ValueBinding<bool>("curbside","curbsidePreviews",Mod.Settings?.CurbsidePreviews==true));
            AddBinding(new TriggerBinding<bool>("curbside","setCurbsidePreviews",SetPreviewModeFromPanel));
        }
        private PrefabBase Find(string name)=>World.GetOrCreateSystemManaged<UpgradeAssetsSystem>().FindAsset(name)??World.GetOrCreateSystemManaged<CrosswalkUpgradeSystem>().FindAsset(name);
        private bool Available(PrefabBase prefab)
        {
            return prefab!=null&&_prefabs.TryGetEntity(prefab,out var entity)&&EntityManager.Exists(entity)&&!EntityManager.HasComponent<Deleted>(entity)&&(!EntityManager.HasComponent<Locked>(entity)||!EntityManager.IsComponentEnabled<Locked>(entity));
        }
        internal static bool CatalogVisible(string asset)
        {
            if (!RoadFeatureInspector.AvailableInBuild && asset == RoadFeatureInspector.AssetName) return false;
            return asset!=NodeLineUpgradeTool.EdgeAssetName&&asset!=NodeLineUpgradeTool.AssetName&&SurfaceUpgradePolicy.Slot(asset)==0&&asset!=CenterlineUpgradePolicy.Single&&asset!=CenterlineUpgradePolicy.Double&&EdgeUpgradePolicy.Style(asset)==0&&asset!=CenterlineVisibility.AssetName&&asset!=SegmentUpgradePolicy.Edges&&asset!=SegmentUpgradePolicy.Lanes;
        }
        internal static int CatalogCount(){int count=0;foreach(var entry in Entries)if(CatalogVisible(entry.Asset))count++;return count;}
        private const byte Hidden = 0, Pending = 1, LockedTool = 2, Ready = 3;

        private void RefreshCatalog()
        {
            bool optional = GardenCityLightPolicy.Ready(_prefabs, EntityManager);
            bool present = optional || GardenCityLightPolicy.PackPresent();
            bool florida = GardenCityLightPolicy.FloridaReady(_prefabs, EntityManager);
            if (optional && !_signalMenuReadyLogged)
            {
                _signalMenuReadyLogged = true;
                Mod.Log.Info("Signal menu ready: game uptime seconds=" + UnityEngine.Time.realtimeSinceStartup);
            }

            bool changed = false;
            _catalogCount = 0;
            for (int i = 0; i < Entries.Length; i++)
            {
                var entry = Entries[i];
                byte state = Hidden;
                bool signal = GardenCityLightPolicy.IsAsset(entry.Asset);
                if (CatalogVisible(entry.Asset) && (!signal || (entry.Asset == GardenCityLightPolicy.FloridaAsset ? florida : present)))
                {
                    state = signal && !optional ? Pending
                        : entry.Asset != NodeSplitTool.AssetName && Available(Find(entry.Asset)) ? Ready : LockedTool;
                    _catalogCount++;
                }
                changed |= _catalogStates[i] != state;
                _catalogStates[i] = state;
            }
            if (changed) _catalog.Update();
        }

        private void WriteCatalog(IJsonWriter writer)
        {
            writer.ArrayBegin(_catalogCount);
            for (int i = 0; i < Entries.Length; i++)
            {
                byte state = _catalogStates[i];
                if (state == Hidden) continue;
                var entry = Entries[i];
                writer.TypeBegin("curbside.Tool");
                writer.PropertyName("id"); writer.Write(i);
                writer.PropertyName("title"); writer.Write(state == Pending ? entry.Title + " (loading)" : entry.Title);
                writer.PropertyName("group"); writer.Write(entry.Group);
                writer.PropertyName("icon"); writer.Write("coui://mgr-icons/" + entry.Icon);
                writer.PropertyName("hint"); writer.Write(state == Pending
                    ? "Signal pack is loading. This upgrade will become available automatically." : ToolHint(entry));
                writer.PropertyName("available"); writer.Write(state == Ready);
                writer.TypeEnd();
            }
            writer.ArrayEnd();
        }
        private static void WriteCatalogEntries(IJsonWriter writer,System.Func<Entry,bool> available)
        {
            writer.ArrayBegin(CatalogCount());
            for(int i=0;i<Entries.Length;i++)
            {
                var e=Entries[i];if(!CatalogVisible(e.Asset))continue;writer.TypeBegin("curbside.Tool");writer.PropertyName("id");writer.Write(i);writer.PropertyName("title");writer.Write(e.Title);writer.PropertyName("group");writer.Write(e.Group);writer.PropertyName("icon");writer.Write("coui://mgr-icons/"+e.Icon);writer.PropertyName("hint");writer.Write(e.Hint);writer.PropertyName("available");writer.Write(available(e));writer.TypeEnd();
            }
            writer.ArrayEnd();
        }
        private void WriteTranslations(IJsonWriter writer)
        {
            var table = Localization.LocalizationService.Selected == "en-US" ? null : Localization.LocalizationService.Table("en-US");
            writer.MapBegin(table?.Count ?? 0);
            if(table != null) foreach(var pair in table) { writer.Write(pair.Key); writer.Write(Localization.LocalizationService.NativeText(pair.Key)); }
            writer.MapEnd();
        }
        private void SetOpen(bool open)
        {
            if (_open == open) return;
            _open = open;
            if (!open) return;
            RefreshCatalog();
            _nextRefresh = UnityEngine.Time.realtimeSinceStartup + 2f;
        }

        private void SetStatus(string status)
        {
            if (_publishedStatus == status) return;
            _publishedStatus = status;
            _status.Update(status);
        }

        private void SetFeatures(string features)
        {
            if (_publishedFeatures == features) return;
            _publishedFeatures = features;
            _features.Update(features);
        }

        private void SetActive(int index)
        {
            if (_publishedActive == index) return;
            _publishedActive = index;
            _active.Update(index);
        }

        private void Select(int index)
        {
            if (ModDiagnostics.TraceBuffer.Enabled) ModDiagnostics.TraceBuffer.Record("tool.select", "index=" + index + " saving=" + Mod.Saving);
            if (Mod.Saving || (uint)index >= (uint)Entries.Length) return;
            var entry = Entries[index];
            if (!RoadFeatureInspector.AvailableInBuild && entry.Asset == RoadFeatureInspector.AssetName) return;
            if (entry.Asset == NodeSplitTool.AssetName)
            {
                SetStatus("Split road section is temporarily unavailable while building access is repaired.");
                return;
            }
            var asset = Find(entry.Asset);
            if (!Available(asset))
            {
                SetStatus("Tool unavailable: the native road-service asset is still loading or locked.");
                RefreshCatalog();
                return;
            }

            bool activated;
            if (entry.Asset == CrosswalkUpgradeSystem.LineName || entry.Asset == CrosswalkUpgradeSystem.InvisibleName)
            {
                var crossings = World.GetOrCreateSystemManaged<CrosswalkUpgradeSystem>();
                activated = entry.Asset == CrosswalkUpgradeSystem.LineName
                    ? crossings.LaunchNativeCrosswalk() : crossings.LaunchNativeInvisibleCrosswalk();
            }
            else activated = ActivateUpgrade(asset);

            if (ModDiagnostics.TraceBuffer.Enabled) ModDiagnostics.TraceBuffer.Record("tool.activation", entry.Asset + " activated=" + activated);
            if (activated)
            {
                SetStatus(ToolHint(entry));
                SetActive(index);
                _nextInspect = 0f;
            }
            else if ((entry.Asset == CrosswalkUpgradeSystem.LineName || entry.Asset == CrosswalkUpgradeSystem.InvisibleName)
                && World.GetOrCreateSystemManaged<CrosswalkUpgradeSystem>().NeedsReviewedBuild)
                SetStatus(CrosswalkUpgradeSystem.UnreviewedBuildStatus); // Waiting for loading would not help.
            else SetStatus("This tool could not be activated. Try again after the city finishes loading.");
        }

        private bool ActivateUpgrade(PrefabBase asset)
        {
            string name = asset.name;
            ToolBaseSystem tool;
            if (CrosswalkUpgradeSystem.IsParkingName(name))
                tool = World.GetOrCreateSystemManaged<ParkingUpgradeTool>();
            else if (name == ApproachStopTool.AssetName || name == ApproachStopTool.SingleAssetName
                || name == ApproachStopTool.YieldAssetName || name == ApproachStopTool.SingleYieldAssetName)
                tool = World.GetOrCreateSystemManaged<ApproachStopTool>();
            else if (name == FarSideLightUpgradeTool.AssetName || GardenCityLightPolicy.IsAsset(name))
                tool = World.GetOrCreateSystemManaged<FarSideLightUpgradeTool>();
            else if (SignalVisibilityTool.IsAsset(name))
                tool = World.GetOrCreateSystemManaged<SignalVisibilityTool>();
            else if (name == NodeLineUpgradeTool.AssetName || name == NodeLineUpgradeTool.EdgeAssetName)
                tool = World.GetOrCreateSystemManaged<NodeLineUpgradeTool>();
            else tool = World.GetOrCreateSystemManaged<DecalUpgradeTool>();

            if (!tool.TrySetPrefab(asset)) return false;
            _tools.activeTool = tool;
            return _tools.activeTool == tool && tool.GetPrefab() == asset;
        }

        private bool TryLeave()
        {
            var tool = _tools.activeTool;
            if (tool == null) return false;
            if (tool.GetType().Assembly != typeof(CurbsidePanelSystem).Assembly)
            {
                if (!(tool is NetToolSystem net) || ReferenceEquals(net.prefab, null)) return false;
                var crossing = World.GetExistingSystemManaged<CrosswalkUpgradeSystem>();
                if (crossing == null || (!crossing.NativeLineMode && !crossing.NativeInvisibleMode)
                    || crossing.NativeCrosswalkPrefab == null
                    || !ReferenceEquals(net.prefab, crossing.NativeCrosswalkPrefab)) return false;
            }
            if (Mod.Saving) return false;
            _tools.ActivatePrefabTool(null);
            SetActive(-1);
            SetStatus("Tool closed. Existing upgrades are unchanged.");
            return true;
        }

        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _recovery.Reset(this, () =>
            {
                _open = false;
                SetActive(-1);
                _nextInspect = 0f;
                SetFeatures("Choose Inspect road and hover a section.");
                System.Array.Clear(_catalogStates, 0, _catalogStates.Length);
                _catalogCount = 0;
                _catalog.Update();
            });
        }
        private string _wearStatusSource,_wearStatusText;
        private bool _wearStatusBoth;
        protected override void OnUpdate()
        {
            try
            {
                base.OnUpdate();
                if(_translationRevision != Localization.LocalizationService.Revision) { _translationRevision = Localization.LocalizationService.Revision; _translations.Update(); }
                if (UnityEngine.InputSystem.Keyboard.current?.escapeKey.wasPressedThisFrame == true && TryLeave()) return;
                if(!_open)return;
                var current = _tools.activeTool?.GetPrefab()?.name;
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (RoadFeatureInspector.AvailableInBuild && current == RoadFeatureInspector.AssetName && !Mod.Saving && !UpgradeInputPolicy.PointerBlocked && now >= _nextInspect)
                {
                    _nextInspect = now + .25f;
                    var ray = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
                    if (ray.GetRaycastResult(out var hit) && SectionUpgradeTargeting.TryMarking(EntityManager,
                        hit.m_Hit.m_HitEntity, hit.m_Owner, hit.m_Hit.m_HitPosition, out var road))
                        SetFeatures(RoadFeatureInspector.Describe(EntityManager, road));
                    else SetFeatures("No road highlighted. Choose Inspect road and hover a section.");
                }
                else if (RoadFeatureInspector.AvailableInBuild && current != RoadFeatureInspector.AssetName) SetFeatures("Choose Inspect road and hover a section.");
                int selected = -1;
                for(int i=0;i<Entries.Length;i++)if(Entries[i].Asset==current){selected=i;break;}
                if(current=="Crosswalk") {var crossing=World.GetOrCreateSystemManaged<CrosswalkUpgradeSystem>();if(crossing.NativeLineMode)selected=0;else if(crossing.NativeInvisibleMode)selected=1;SetStatus(crossing.CrossingStatus);}
                if(current==RoadSideUpgrades.DecalAsset)
                {
                    if(_wearStatusText==null||_wearStatusSource!=CurbDecalSystem.Status||_wearStatusBoth!=Mod.Settings.DecalsBothSides)
                    {
                        _wearStatusSource=CurbDecalSystem.Status;_wearStatusBoth=Mod.Settings.DecalsBothSides;
                        _wearStatusText=(_wearStatusBoth?"Both roadsides. ":"Highlighted roadside. ")+_wearStatusSource;
                    }
                    SetStatus(_wearStatusText);
                }
                else if(current==UpgradeFeedback.Asset&&UpgradeFeedback.Text!=null)SetStatus(UpgradeFeedback.Text);
                SetActive(selected);
                if (now >= _nextRefresh) { _nextRefresh = now + 2f; RefreshCatalog(); }
            }
            catch (System.Exception error) { _recovery.Fail(this, error, "Curbside panel updates stopped."); }
        }
    }
}
