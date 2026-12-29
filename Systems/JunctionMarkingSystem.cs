using System;

using Colossal.Serialization.Entities;

using Game;

using Game.Common;

using Game.Net;

using Game.Prefabs;

using Game.Serialization;

using Unity.Collections;

using Unity.Entities;



namespace MedianGrassReplacement.Systems

{

    // Tracks only Hidden flags added by this mod; pre-existing flags are untouched.

    public struct MGRHiddenJunctionLine : IComponentData, IEmptySerializable { }



    public partial class JunctionMarkingSystem : GameSystemBase, IPreSerialize

    {
        private static readonly ComponentType[] LineChanges={ComponentType.ReadOnly<Curve>(),ComponentType.ReadOnly<PrefabRef>()};


        private EntityQuery _lines, _hidden, _changedNodes, _revealedHidden, _changedHidden;
        private readonly System.Collections.Generic.HashSet<Entity> _visibilityWork=new System.Collections.Generic.HashSet<Entity>();

        // These zero-sized flags describe one visibility transition. Add/remove
        // them together to avoid an intermediate archetype/chunk move.
        private static readonly ComponentTypeSet OwnedHiddenFlags = new ComponentTypeSet(
            ComponentType.ReadWrite<MGRHiddenJunctionLine>(), ComponentType.ReadWrite<Game.Tools.Hidden>());
        private readonly System.Collections.Generic.List<Entity> _laneWork = new System.Collections.Generic.List<Entity>();
        private readonly NotificationLookup<Entity> _hiddenOwners = new NotificationLookup<Entity>();
        private readonly System.Collections.Generic.HashSet<Entity> _hiddenCandidates = new System.Collections.Generic.HashSet<Entity>();
        private EntityQuery _hiddenStructuralChanges, _hiddenOwnerChanges;
        private bool _hiddenOwnersReady, _ownsHiddenStructuralQuery, _ownsHiddenOwnerQuery;
        private static readonly bool HiddenLookupSupported = ReviewedRuntime.Entities(typeof(EntityQuery).Module.ModuleVersionId);
        private delegate void HiddenQueryVersionSetter(ref EntityQuery query, uint version);
        private static readonly HiddenQueryVersionSetter SetHiddenQueryVersion = CreateHiddenQueryVersionSetter();
        private static HiddenQueryVersionSetter CreateHiddenQueryVersionSetter()
        {
            if (!HiddenLookupSupported) return null;
            try
            {
                // This installed-version method is internal; bind it once rather
                // than allocating reflection arguments on every update.
                var method = typeof(EntityQuery).GetMethod("SetChangedFilterRequiredVersion",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                    null, new[] { typeof(uint) }, null);
                return method == null ? null : (HiddenQueryVersionSetter)Delegate.CreateDelegate(typeof(HiddenQueryVersionSetter), method);
            }
            catch { return null; }
        }



        private PrefabSystem _prefabs;

        private bool _active, _initial = true, _previousEnabled, _previousCurbs, _previousParkingCurbs;

        private static bool _refresh;

        private static readonly System.Collections.Generic.HashSet<Entity> RequestedNodes = new System.Collections.Generic.HashSet<Entity>();

        private readonly System.Collections.Generic.HashSet<Entity> _nodeWork = new System.Collections.Generic.HashSet<Entity>();

        internal static void RequestNodeRefresh(Entity node) { RequestedNodes.Add(node); }



        internal static void RequestNodeRefresh() { _refresh = true; }

        internal static void RequestRefresh() { _refresh = true; }

        protected override void OnCreate()

        {

            base.OnCreate();

            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();

            var description = new EntityQueryDesc

            {

                All = new[] { ComponentType.ReadOnly<Game.Net.Lane>(), ComponentType.ReadOnly<Owner>(),

                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Curve>() },

                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<MGRCurbMarking>(), ComponentType.ReadOnly<MGRIntersectionPaint>() }

            };

            _lines = GetEntityQuery(description);



            _hidden = GetEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>());

            _revealedHidden=GetEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>(),ComponentType.Exclude<Game.Tools.Hidden>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Game.Tools.Temp>());
            _changedHidden=GetEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>(),ComponentType.ReadOnly<PrefabRef>(),ComponentType.ReadOnly<Owner>());
            _changedHidden.SetChangedVersionFilter(new[]{ComponentType.ReadOnly<PrefabRef>(),ComponentType.ReadOnly<Owner>()});

            _changedNodes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.Node>(), ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.ReadOnly<Game.Net.SubLane>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());

            _changedNodes.SetChangedVersionFilter(new[] { ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.ReadOnly<Game.Net.SubLane>() });
            CreateHiddenOwnerQueries();
            InitializeStopLines();

        }

        private void CreateHiddenOwnerQueries()
        {
            if (SetHiddenQueryVersion == null) return;
            // System.GetEntityQuery caches identical descriptions. Private
            // queries keep these filters isolated from the full restore query.
            try
            {
                _hiddenStructuralChanges = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>());
                _ownsHiddenStructuralQuery = true;
                _hiddenOwnerChanges = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>(), ComponentType.ReadOnly<Owner>());
                _ownsHiddenOwnerQuery = true;
                _hiddenStructuralChanges.SetOrderVersionFilter();
                _hiddenOwnerChanges.SetChangedVersionFilter(ComponentType.ReadOnly<Owner>());
            }
            catch { DisposeHiddenOwnerQueries(); }
        }
        private void DisposeHiddenOwnerQueries()
        {
            if (_ownsHiddenStructuralQuery)
            {
                try { if (World.IsCreated) _hiddenStructuralChanges.Dispose(); } catch { }
                finally { _ownsHiddenStructuralQuery = false; }
            }
            if (_ownsHiddenOwnerQuery)
            {
                try { if (World.IsCreated) _hiddenOwnerChanges.Dispose(); } catch { }
                finally { _ownsHiddenOwnerQuery = false; }
            }
        }
        protected override void OnDestroy()
        {
            _hiddenOwners.Clear(); _hiddenCandidates.Clear(); _hiddenOwnersReady = false;
            DisposeHiddenOwnerQueries();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode) { base.OnGamePreload(purpose, mode); _cityStart.Reset(this, () => { _externalPaint.Clear(); _active = false; Restore(); }); }

        private readonly CityLoadStart _cityStart = new CityLoadStart();
        protected override void OnGameLoaded(Context serializationContext) { base.OnGameLoaded(serializationContext); _cityStart.StartEarly(GetType().Name, () => StartCity(serializationContext.purpose, CityLoadStart.Mode)); }
        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode) { base.OnGameLoadingComplete(purpose, mode); if (_cityStart.AtLoadingComplete(this)) StartCity(purpose, mode); }
        private void StartCity(Purpose purpose, GameMode mode)
        {
            Restore(); RequestedNodes.Clear();CurbsideChangePipeline.For(World).Clear(ChangeConsumer.Junction);

            _active = (mode & GameMode.GameOrEditor) != GameMode.None;

            _initial = true;

            // Start the first full pass a few frames after load, between signals
            // (+4) and powerlines (+8), so it does not share the curb-line frame.
            _loadDelayUntil = UnityEngine.Time.frameCount + 6;

        }

        private int _loadDelayUntil;

        private readonly JunctionReadBatch<Entity> _junctionReadBatch = new JunctionReadBatch<Entity>();
        private Func<Entity,int> _readConnectedRoadCount;
        private int RoadCount(Entity node)
        {
            if(_readConnectedRoadCount==null) _readConnectedRoadCount=ReadConnectedRoadCount;
            return _junctionReadBatch.RoadCount(node,_readConnectedRoadCount);
        }
        private int ReadConnectedRoadCount(Entity node)

        {

            if (!EntityManager.HasComponent<Game.Net.Node>(node) || EntityManager.HasComponent<Deleted>(node)

                || !EntityManager.HasBuffer<ConnectedEdge>(node)) return 0;

            int count = 0;

            foreach (var edge in EntityManager.GetBuffer<ConnectedEdge>(node, true))

                if (EntityManager.HasComponent<Road>(edge.m_Edge) && !EntityManager.HasComponent<Deleted>(edge.m_Edge)

                    && !EntityManager.HasComponent<Game.Tools.Temp>(edge.m_Edge)) count++;

            return count;

        }

        private readonly ExternalPaintOwnership _externalPaint=new ExternalPaintOwnership();

        private bool ShouldHide(Entity line)

        {

            if (!EntityManager.Exists(line) || EntityManager.HasComponent<Deleted>(line)

                || !EntityManager.HasComponent<Owner>(line) || !EntityManager.HasComponent<PrefabRef>(line)) return false;

            var owner = EntityManager.GetComponentData<Owner>(line).m_Owner;

            if (!EntityManager.HasComponent<Game.Net.Node>(owner)) return HidesStopLine(owner, line);

            // Native secondary semantics protect modded stop bars too; display names are not ownership.
            if (World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().IsStopDefinition(EntityManager.GetComponentData<PrefabRef>(line).m_Prefab)) return false;

            if(_externalPaint.Contains(EntityManager,line))return false;
            if(EntityManager.HasBuffer<MGRIndividualDivider>(owner)){var individual=World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
            if(individual.KeepsIndividualDivider(owner,line))return false;
            if(individual.OwnsIndividualDivider(owner,line))return true;}
            // Defensive simulation guard: never hide a lane used by vehicles/pedestrians.

            if (EntityManager.HasComponent<Game.Net.CarLane>(line) || EntityManager.HasComponent<Game.Net.ParkingLane>(line)

                || EntityManager.HasComponent<Game.Net.PedestrianLane>(line) || EntityManager.HasComponent<Game.Net.TrackLane>(line)) return false;

            if (!_prefabs.TryGetPrefab<NetLaneGeometryPrefab>(EntityManager.GetComponentData<PrefabRef>(line).m_Prefab, out var prefab) || prefab == null) return false;
            // Vehicle/path lanes and non-paint prefabs cannot reach the generic
            // junction rules. Preserve the individual-divider override above,
            // then admit only paint geometry to connected-road validation.
            int roads = RoadCount(owner);
            if(World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().OwnsHighwayNodePaint(owner,line))return true;
            if(EntityManager.HasComponent<Curve>(line)&&NodeLinePolicy.IsLineGeometry(prefab)&&HighwayNodePaintPolicy.Role(prefab.name,World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().IsYellowNodeBoundary(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier))==1&&World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().OwnsExplicitNodeCenter(owner))return true;
            if((NodeLinePolicy.IsLineGeometry(prefab)||(SegmentUpgradePolicy.Mode(EntityManager,owner)&SegmentUpgradePolicy.HideNative)!=0&&NodeLinePolicy.IsPaintFill(prefab.name))&&!NodeLinePolicy.IsProtected(prefab.name)&&EntityManager.HasComponent<Curve>(line))
            {
                var emitter=World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();bool center=prefab.name.IndexOf("Center Line",System.StringComparison.OrdinalIgnoreCase)>=0||emitter.IsYellowNodeBoundary(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier);
                if((SegmentUpgradePolicy.Mode(EntityManager,owner)&SegmentUpgradePolicy.HideNative)!=0||SegmentUpgradePolicy.Hides(EntityManager,owner,center,prefab.name.IndexOf("Edge Line",System.StringComparison.OrdinalIgnoreCase)>=0)||center&&EntityManager.HasComponent<MGRHideCenterline>(owner))return true;
            }
            if(EntityManager.HasComponent<Curve>(line)&&NodeLinePolicy.IsLineGeometry(prefab)&&World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().RemovesNodeDivider(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier))return true;
            if((EntityManager.HasComponent<MGRRemoveJunctionEdges>(owner)||EntityManager.HasComponent<MGRJunctionEdgeLines>(owner))&&EntityManager.HasComponent<Curve>(line)&&NodeLinePolicy.IsLineGeometry(prefab)&&!NodeLinePolicy.IsProtected(prefab.name))
            {
                var edgePaint=World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
                if(edgePaint.HighwayEdgeSource(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier)&&(EntityManager.HasComponent<MGRRemoveJunctionEdges>(owner)||edgePaint.CoversNativeNodePaint(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier,false)))return true;
            }
            if(EntityManager.HasComponent<Curve>(line)&&!NodeLinePolicy.IsProtected(prefab.name)&&(NodeLinePolicy.IsLineGeometry(prefab)||NodeLinePolicy.IsPaintFill(prefab.name))&&SegmentUpgradePolicy.HidesNode(EntityManager,owner,EntityManager.GetComponentData<Curve>(line).m_Bezier,false,false,true))return true;

            if(EntityManager.HasComponent<MGRRemoveJunctionEdges>(owner)&&EntityManager.HasComponent<Curve>(line)&&NodeLinePolicy.IsLineGeometry(prefab)&&prefab.name.IndexOf("Edge Line",System.StringComparison.OrdinalIgnoreCase)>=0
                &&!World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().IsYellowNodeBoundary(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier))return true;
            if (EntityManager.HasComponent<MGRHideNodeLines>(owner))

            {

                if (NodeLinePolicy.IsProtected(prefab.name)) return false;

                if (NodeLinePolicy.IsLaneLine(prefab.name)) return true;

                // Some paint-only variants keep a generic lane name. Inspect only

                // decal meshes; asphalt, curbs and other physical geometry stay intact.

                if (prefab.m_Meshes == null || prefab.m_Meshes.Length == 0) return false;

                bool paint = NodeLinePolicy.IsPaintFill(prefab.name), any = false;

                foreach (var mesh in prefab.m_Meshes)

                {

                    if (mesh?.m_Mesh == null) continue;

                    if (!mesh.m_Mesh.Has<DecalProperties>() || NodeLinePolicy.IsProtected(mesh.m_Mesh.name)) return false;

                    any = true;

                    paint |= NodeLinePolicy.IsLaneLine(mesh.m_Mesh.name) || NodeLinePolicy.IsPaintFill(mesh.m_Mesh.name);

                }

                return any && paint;

            }

            if(EntityManager.HasComponent<MGRJunctionEdgeLines>(owner)&&EntityManager.HasComponent<Curve>(line))
            {
                var marking=World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
                if(marking.OwnsReplacedJunctionStripe(owner,prefab,EntityManager.GetComponentData<Curve>(line).m_Bezier))return true;
            }
            // Explicit visibility/replacement choices above still win. Leave
            // unsolicited junction cleanup to the native game when opted in.
            if(AutomaticMarkingPolicy.PreservesNode(EntityManager,owner))return false;
            bool highway=roads>=3;
            if(highway)foreach(var connection in EntityManager.GetBuffer<ConnectedEdge>(owner,true))if(EntityManager.HasComponent<Road>(connection.m_Edge)&&!RoadSurfacePolicy.IsHighway(EntityManager,connection.m_Edge)){highway=false;break;}
            if(highway)return World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().OwnsHighwayNodePaint(owner,line);
            if(roads==2&&EntityManager.HasComponent<Curve>(line)&&ExternalPaintPolicy.IsBoundary(prefab.name))
            {
                var marking=World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
                if(marking.OwnsNodeUTurnPaint(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier))return true;
                bool center=prefab.name.IndexOf("Center Line",StringComparison.OrdinalIgnoreCase)>=0||marking.IsYellowNodeBoundary(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier);
                return center&&marking.OwnsNodeCenterRole(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier)||marking.CoversNativeNodePaint(owner,EntityManager.GetComponentData<Curve>(line).m_Bezier,center);
            }

            if (!AutomaticMarkingPolicy.Adjusts(EntityManager,owner)) return false;
            if (roads < 2 || (roads == 2 && Mod.Settings.CurbWhiteLines && !World.GetOrCreateSystemManaged<CurbLineEmissionSystem>().HasNodeJoin(owner))) return false;

            return JunctionMarkingPolicy.Suppress(prefab.name, roads, true);

        }

        private bool TrackHiddenOwner(Entity line)
        {
            try
            {
                if (!EntityManager.Exists(line) || !EntityManager.HasComponent<MGRHiddenJunctionLine>(line))
                    _hiddenOwners.Remove(line);
                else
                    _hiddenOwners.Replace(line, EntityManager.HasComponent<Owner>(line)
                        ? EntityManager.GetComponentData<Owner>(line).m_Owner : Entity.Null);
                return true;
            }
            catch { _hiddenOwners.Clear(); _hiddenOwnersReady = false; return false; }
        }
        private void RebuildHiddenOwners()
        {
            _hiddenOwnersReady = false; _hiddenOwners.Clear();
            using (var hidden = _hidden.ToEntityArray(Allocator.Temp))
                foreach (var line in hidden) if (!TrackHiddenOwner(line)) return;
            _hiddenOwnersReady = true;
        }
        private void SyncHiddenOwners()
        {
            if (!HiddenLookupSupported || SetHiddenQueryVersion == null || !_ownsHiddenStructuralQuery || !_ownsHiddenOwnerQuery) { _hiddenOwners.Clear(); _hiddenOwnersReady = false; return; }
            try
            {
                if (!_hiddenOwnersReady || _initial) { RebuildHiddenOwners(); return; }
                // Private queries are not advanced by SystemState's cache.
                SetHiddenQueryVersion(ref _hiddenStructuralChanges, LastSystemVersion);
                SetHiddenQueryVersion(ref _hiddenOwnerChanges, LastSystemVersion);
                // Structural events also include Owner removal/new loaded tags;
                // Owner-value writes need their separate change-version query.
                using (var changed = _hiddenStructuralChanges.ToEntityArray(Allocator.Temp))
                    foreach (var line in changed) if (!TrackHiddenOwner(line)) return;
                using (var changed = _hiddenOwnerChanges.ToEntityArray(Allocator.Temp))
                    foreach (var line in changed) if (!TrackHiddenOwner(line)) return;
                // Direct destruction is absent from a current query. A count
                // mismatch also detects destroy+create batches after new keys
                // have been added above; reseed from authoritative membership.
                if (_hiddenOwners.Count != _hidden.CalculateEntityCount()) RebuildHiddenOwners();
            }
            catch { _hiddenOwners.Clear(); _hiddenOwnersReady = false; }
        }
        private void RecheckHiddenOwners()
        {
            if (_initial || !_hiddenOwnersReady)
            {
                using (var hidden = _hidden.ToEntityArray(Allocator.Temp))
                    foreach (var line in hidden)
                        if ((_initial || !EntityManager.HasComponent<Owner>(line)
                            || _nodeWork.Contains(EntityManager.GetComponentData<Owner>(line).m_Owner))
                            && !ShouldHide(line)) Reveal(line);
                return;
            }
            _hiddenCandidates.Clear();
            try
            {
                // Ownerless records were always reconsidered on a node edit.
                _hiddenOwners.Collect(Entity.Null, _hiddenCandidates);
                foreach (var node in _nodeWork) _hiddenOwners.Collect(node, _hiddenCandidates);
                foreach (var line in _hiddenCandidates)
                    if (EntityManager.Exists(line) && EntityManager.HasComponent<MGRHiddenJunctionLine>(line)
                        && (!EntityManager.HasComponent<Owner>(line)
                            || _nodeWork.Contains(EntityManager.GetComponentData<Owner>(line).m_Owner))
                        && !ShouldHide(line)) Reveal(line);
            }
            finally { _hiddenCandidates.Clear(); }
        }

        private bool HideIfNeeded(Entity line)

        {

            if (!EntityManager.Exists(line) || EntityManager.HasComponent<Deleted>(line) || EntityManager.HasComponent<Game.Tools.Temp>(line) || EntityManager.HasComponent<MGRCurbMarking>(line) || EntityManager.HasComponent<MGRIntersectionPaint>(line) || EntityManager.HasComponent<MGRHiddenJunctionLine>(line) || !ShouldHide(line) || EntityManager.HasComponent<Game.Tools.Hidden>(line)) return false;

            EntityManager.AddComponent(line, OwnedHiddenFlags);PreviewPaintInheritanceSystem.SourceChanged(World,line);

            if (!EntityManager.HasComponent<BatchesUpdated>(line)) EntityManager.AddComponent<BatchesUpdated>(line);
            TrackHiddenOwner(line); return true;

        }

        private void Reveal(Entity line)

        {

            if (!EntityManager.Exists(line) || !EntityManager.HasComponent<MGRHiddenJunctionLine>(line)) { _hiddenOwners.Remove(line); return; }

            bool parentHidden = EntityManager.HasComponent<Owner>(line) && EntityManager.HasComponent<Game.Tools.Hidden>(EntityManager.GetComponentData<Owner>(line).m_Owner);

            if (EntityManager.HasComponent<Game.Tools.Hidden>(line) && !parentHidden && !EntityManager.HasComponent<MGRReplacedPaint>(line))
                EntityManager.RemoveComponent(line, OwnedHiddenFlags);
            else
                EntityManager.RemoveComponent<MGRHiddenJunctionLine>(line);
            _hiddenOwners.Remove(line);
            PreviewPaintInheritanceSystem.SourceChanged(World,line);

            if (!EntityManager.HasComponent<Deleted>(line) && !EntityManager.HasComponent<BatchesUpdated>(line)) EntityManager.AddComponent<BatchesUpdated>(line);

        }

        internal void Restore()

        {

            { CompleteDependency(); Dependency = default; }

            try { using (var lines = _hidden.ToEntityArray(Allocator.Temp)) foreach (var line in lines) Reveal(line); }
            finally { _hiddenOwners.Clear(); _hiddenCandidates.Clear(); _hiddenOwnersReady = false; }

            _initial = true;

        }

        // Paint hold: native lines stay hidden (Hidden is not saved); the hold
        // removes MGRHiddenJunctionLine for the file and restores it after.
        public void PreSerialize(Context context) { if (GeneratedVisualSaveSystem.HoldsPaint(World)) return; Restore(); }

        protected override void OnUpdate()
        {
            long started=ModDiagnostics.RuntimeCosts.Begin();
            // This system only changes line visibility/ownership tags. It does
            // not write Node, Road, ConnectedEdge, Temp or Deleted topology.
            // Cache integer counts only; structural line-tag edits retain no
            // borrowed buffers or native component views in the memo.
            _junctionReadBatch.Clear();
            try{UpdatePerformanceCore();}finally{_junctionReadBatch.Clear();ModDiagnostics.RuntimeCosts.End("JunctionMarkingSystem",started);}
        }
        private void UpdatePerformanceCore()
        {

            if (Mod.Saving)
            {
                if (_active) GeneratedVisualSaveSystem.RehideWhileSaving(World, _revealedHidden, line => _externalPaint.Contains(EntityManager, line));
                _savePaused = true;
                return;
            }

            if (!_active) return;
            if (UnityEngine.Time.frameCount < _loadDelayUntil) return;
            CurbsideChangePipeline.For(World).Drain(ChangeConsumer.Junction, RequestedNodes);



            // Junction cleanup is independent of whether custom edge lines are visible.

            bool enabled = Mod.Settings != null;

            if (enabled && (_previousCurbs != Mod.Settings.CurbWhiteLines || _previousParkingCurbs != Mod.Settings.CurbLinesBesideParking))

            {

                _initial = true; _previousCurbs = Mod.Settings.CurbWhiteLines; _previousParkingCurbs = Mod.Settings.CurbLinesBesideParking;

            }

            if (!enabled) { if (_previousEnabled) Restore(); _previousEnabled = false; return; }

            if (!_previousEnabled || _refresh) _initial = true;

            _previousEnabled = true; _refresh = false;

            _nodeWork.Clear(); foreach (var node in RequestedNodes) _nodeWork.Add(node); RequestedNodes.Clear();CurbsideChangePipeline.For(World).Clear(ChangeConsumer.Junction);

            if(World.GetExistingSystemManaged<CurbLineEmissionSystem>()?.UsesMarkingSpecificChanges != true)
                using (var nodes = _changedNodes.ToEntityArray(Allocator.Temp)) foreach (var node in nodes) _nodeWork.Add(node);

            AddStopLineWork();
            bool nodeChange = _nodeWork.Count > 0;

            _lines.ResetFilter();

            if (!_initial) _lines.SetChangedVersionFilter(LineChanges);

            var query = _lines;

            if (query.IsEmpty && !nodeChange && _hidden.IsEmpty) { _hiddenOwners.Clear(); _hiddenCandidates.Clear(); _hiddenOwnersReady = false; _initial = false; return; }

            // Public ECS APIs below join the component types they access.

            try

            {
                SyncHiddenOwners();

                // LaneHiddenSystem removes per-lane Hidden when the parent is

                // visible. Run AFTER ModificationBarrier5, immediately before

                // PreCulling, and repair only our small tracked set. BatchesUpdated

                // explicitly refreshes the renderer without rebuilding lane geometry.

                using (var visibility = new EntityCommandBuffer(Allocator.Temp))

                {

                    _visibilityWork.Clear();
                    using(var revealed=_revealedHidden.ToEntityArray(Allocator.Temp))foreach(var line in revealed)_visibilityWork.Add(line);
                    using(var changed=_changedHidden.ToEntityArray(Allocator.Temp))foreach(var line in changed)_visibilityWork.Add(line);
                        foreach (var line in _visibilityWork)

                        {

                            if (EntityManager.HasComponent<Deleted>(line)) continue;
                            if(_externalPaint.Contains(EntityManager,line)){Reveal(line);continue;}

                            if (!EntityManager.HasComponent<Game.Tools.Hidden>(line))

                            {

                                visibility.AddComponent<Game.Tools.Hidden>(line);

                                if (!EntityManager.HasComponent<BatchesUpdated>(line)) visibility.AddComponent<BatchesUpdated>(line);

                            }

                        }

                    if(!visibility.IsEmpty)visibility.Playback(EntityManager);

                }

                // Recheck owned flags when the node topology changes or refresh is pressed.

                if (_initial || nodeChange) RecheckHiddenOwners();

                int added = 0;

                using (var lines = query.ToEntityArray(Allocator.Temp))

                    foreach (var line in lines)

                    {

                        if (HideIfNeeded(line)) added++;

                    }

                foreach (var node in _nodeWork) if (EntityManager.Exists(node) && EntityManager.HasBuffer<Game.Net.SubLane>(node))

                    {

                        _laneWork.Clear(); foreach (var entry in EntityManager.GetBuffer<Game.Net.SubLane>(node, true)) _laneWork.Add(entry.m_SubLane);

                        foreach (var lane in _laneWork) if (HideIfNeeded(lane)) added++;

                    }

                if (_initial || added > 0) Mod.Debug($"Junction cleanup: {added} edge lines hidden; {_hidden.CalculateEntityCount()} owned flags. Crosswalks/stop bars retained.");

                _initial = false;

            }

            catch (Exception error) { _cityStart.Fail(this, error, "Junction cleanup paused.", Restore); }

            finally
            {
                _laneWork.Clear();
                // Process large foreign graphs in full without retaining an
                // unbounded peak-capacity snapshot after the update.
                if (_laneWork.Capacity > 2048) _laneWork.Capacity = 2048;
                _lines.ResetFilter();
            }

        }

    }

}
