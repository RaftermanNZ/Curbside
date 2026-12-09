using System;

using System.Collections.Generic;

using Colossal.Serialization.Entities;

using Game;

using Game.Common;

using Game.Net;

using Game.Prefabs;

using Game.Serialization;

using Game.Vehicles;

using Unity.Collections;

using Unity.Entities;

using Unity.Mathematics;



namespace MedianGrassReplacement.Systems

{

    // Runtime-only tracking; no new prefab is registered with PrefabSystem.

    public partial class FixedParkingSystem : GameSystemBase, IPreSerialize

    {

        private EntityQuery _lanes, _changedLanes, _references, _changedOwners,_changedNodes, _parkingEvents, _readyParkingDefinitions;

        private bool _scanAll = true;

        private static bool _scanRequested;

        internal static void RequestScan() { _scanRequested = true; }

        private static readonly HashSet<Entity> _queuedOwners = new HashSet<Entity>();

        internal static void QueueRoad(Entity road) { _queuedOwners.Add(road); }
        internal static void QueueRoad(World world, Entity road)
            => CurbsideChangePipeline.For(world).Publish(ChangeConsumer.Parking, road);

        private readonly HashSet<Entity> _waiting = new HashSet<Entity>();

        private readonly HashSet<Entity> _pendingLanes = new HashSet<Entity>();
        private static readonly ComponentType[] LaneChanges = { ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() };

        private readonly Dictionary<Entity, Entity> _originals = new Dictionary<Entity, Entity>();

        private readonly Dictionary<Entity, Entity> _copies = new Dictionary<Entity, Entity>();

        private float _length = -1f, _setback = -1f;

        private readonly Dictionary<Entity, List<LaneOverlap>> _restrictions = new Dictionary<Entity, List<LaneOverlap>>();

        private bool _active;



        protected override void OnCreate()

        {

            base.OnCreate();

            _lanes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.ParkingLane>(), ComponentType.ReadOnly<PrefabRef>(),

                ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Curve>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());

            // Load discovery must include lanes whose native components are
            // still arriving. Complete-input _lanes remains the apply query.
            _changedLanes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.ParkingLane>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            _readyParkingDefinitions = GetEntityQuery(ComponentType.ReadOnly<ParkingLaneData>(),
                ComponentType.ReadOnly<NetLaneData>(), ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<MGRPrivateVisualPrefab>());
            _readyParkingDefinitions.SetOrderVersionFilter();



            _changedOwners = GetEntityQuery(new EntityQueryDesc

            {

                All = new[] { ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<Game.Net.SubLane>() },

                Any = new[] { ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>() },

                // Preview copies never own recorded parking lanes; without this
                // every road/bulldozer hover frame enumerated them.
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>() }

            });

            _parkingEvents=GetEntityQuery(new EntityQueryDesc
            {
                All=new[]{ComponentType.ReadOnly<Game.Net.ParkingLane>()},
                Any=new[]{ComponentType.ReadOnly<Created>(),ComponentType.ReadOnly<Updated>(),ComponentType.ReadOnly<Deleted>()},
                None=new[]{ComponentType.ReadOnly<Game.Tools.Temp>()}
            });
            _changedNodes=GetEntityQuery(ComponentType.ReadOnly<Node>(),ComponentType.ReadOnly<ConnectedEdge>(),ComponentType.ReadOnly<Updated>(),ComponentType.Exclude<Deleted>(),ComponentType.Exclude<Game.Tools.Temp>());
            _references = GetEntityQuery(ComponentType.ReadWrite<PrefabRef>());

        }



        protected override void OnGamePreload(Purpose purpose, GameMode mode) { _cityStart.Reset(); base.OnGamePreload(purpose, mode); _active = false; ForgetSaveHold(); RestoreAndDestroy(true); _queuedOwners.Clear();CurbsideChangePipeline.For(World).Clear(ChangeConsumer.Parking); }

        private readonly CityLoadStart _cityStart = new CityLoadStart();
        protected override void OnGameLoaded(Context serializationContext) { base.OnGameLoaded(serializationContext); _cityStart.StartEarly(GetType().Name, () => StartCity(serializationContext.purpose, CityLoadStart.Mode)); }
        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode) { base.OnGameLoadingComplete(purpose, mode); if (_cityStart.AtLoadingComplete(this)) StartCity(purpose, mode); }
        private void StartCity(Purpose purpose, GameMode mode)
        {
            RestoreAndDestroy(true); _queuedOwners.Clear();CurbsideChangePipeline.For(World).Clear(ChangeConsumer.Parking);

            _active = (mode & GameMode.GameOrEditor) != GameMode.None;

        }



        internal void RestoreReferences()

        {

            if ((_originals.Count == 0 && _restrictions.Count == 0) || _changedOwners.IsEmpty&&_changedNodes.IsEmpty) return;

            var repairOwners=_restoreOwners;repairOwners.Clear();
            using(var owners=_changedOwners.ToEntityArray(Allocator.Temp))foreach(var owner in owners)repairOwners.Add(owner);
            using(var nodes=_changedNodes.ToEntityArray(Allocator.Temp))foreach(var node in nodes)
                foreach(var edge in EntityManager.GetBuffer<ConnectedEdge>(node,true))if(EntityManager.HasComponent<Road>(edge.m_Edge)&&EntityManager.HasBuffer<Game.Net.SubLane>(edge.m_Edge)&&!EntityManager.HasComponent<Deleted>(edge.m_Edge)&&!EntityManager.HasComponent<Game.Tools.Temp>(edge.m_Edge))repairOwners.Add(edge.m_Edge);
            foreach(var owner in repairOwners)
                {
                    _restoreLanes.Clear();
                    _parkingOwners.CopyOwner(owner, _restoreLanes);
                    // Native updates also include roads whose parking we never
                    // changed. They need neither restoration nor a parking scan.
                    if (_restoreLanes.Count == 0 && !HasParkingChoice(owner)) continue;
                    // EntityManager owns the component/buffer dependency fences.
                    // No system-wide join is needed for these managed records.
                    // Regeneration can replace only LaneOverlap, leaving Curve/PrefabRef unchanged.
                    // Reapply this owner after the native lane jobs finish.
                    _queuedOwners.Add(owner);
                    if (_restoreLanes.Count == 0) continue;
                    _restoreMembers.Clear();
                    foreach (var entry in EntityManager.GetBuffer<Game.Net.SubLane>(owner, true))
                        _restoreMembers.Add(entry.m_SubLane);
                    foreach(var lane in _restoreLanes)

                    {

                        // Match the old current-buffer membership contract. A
                        // stale index must not restore a reparented foreign lane.
                        if (!_restoreMembers.Contains(lane)) continue;

                        // Native LaneOverlapSystem clears and rebuilds overlaps
                        // for updated roads and their affected neighbors. Keep
                        // our ranges until then; ApplySetback reconciles them
                        // afterward, including a producer that leaves them intact.
                        // Deletion still releases our existing ownership records.
                        if (EntityManager.HasComponent<Deleted>(owner) || EntityManager.HasComponent<Deleted>(lane))
                            RestoreRestriction(lane);

                        if (!_originals.TryGetValue(lane, out var original) || !EntityManager.Exists(lane)

                            || !EntityManager.HasComponent<PrefabRef>(lane) || !EntityManager.Exists(original)) continue;

                        Entity current = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;

                        if (_copies.TryGetValue(original, out var copy) && current == copy)

                            SetParkingDefinition(lane,original);

                    }
                }

        }



        internal void RestoreAndDestroy(bool forget)

        {

            { CompleteDependency(); Dependency = default; }

            // forget=false is the save round trip (PreSerialize only).
            if (forget) ForgetSavedSetbacks(); else RememberSavedSetbacks();

            foreach (var lane in new List<Entity>(_restrictions.Keys)) RestoreRestriction(lane);

            if (_copies.Count == 0)

            {

                if (forget) { _originals.Clear(); ClearParkingReadiness(); _parkingOwners.Clear(); }

                _scanAll = true;

                return;

            }

            // Restore every reference, including any references another native

            // system copied, before destroying private definitions for saving.

            var reverse = new Dictionary<Entity, Entity>();

            foreach (var pair in _copies) reverse[pair.Value] = pair.Key;

            // Every entity with a prefab: read the references in bulk.
            using (var entities = _references.ToEntityArray(Allocator.Temp))
            using (var references = _references.ToComponentDataArray<PrefabRef>(Allocator.Temp))

                for (int index = 0; index < entities.Length; index++)

                {

                    var entity = entities[index]; var reference = references[index];

                    if (reverse.TryGetValue(reference.m_Prefab, out var original) && EntityManager.Exists(original))
                    {
                        SetParkingDefinition(entity,original);
                        // A save puts these references back on the next scan
                        // and line paint is not rebuilt in between. Queuing the
                        // road would force line and crosswalk rework after
                        // every save, so only a real restore requests paint.
                        if (forget) RequestRestoredParkingPaint(entity,original);
                    }

                }

            foreach(var copy in _copies.Values)GeneratedVisualLifecycle.RetireDefinition(World,copy,reverse[copy]);

            _copies.Clear();

            if (forget) { _originals.Clear(); ClearParkingReadiness(); _parkingOwners.Clear(); }

            _scanAll = true;

            // Known committed parking references queue their exact road above.
            // Foreign/ambiguous references keep the original global fallback.

        }



        public void PreSerialize(Context context)

        {

            // Runs BEFORE BeginPrefabSerializationSystem, whose prefab-index

            // array must never contain two entities with the same PrefabData.
            // With the save hold planned, the copies are Disabled instead
            // (ParkingSaveHold) and put back at serializer exit.
            if (GeneratedVisualSaveSystem.HoldsParking(World)) { HoldForSave(); return; }

            RestoreAndDestroy(false);

            Mod.Debug("Fixed parking: restored original references and removed private definitions before serialization.");

        }



        protected override void OnUpdate()
        {
            long started=ModDiagnostics.RuntimeCosts.Begin();
            try{UpdateMeasured();}finally{ModDiagnostics.RuntimeCosts.End("FixedParkingSystem",started);}
        }
        private void UpdateMeasured()

        {

            if (Mod.Saving) return;

            if (!_active || Mod.Settings == null)

            {

                if (_copies.Count != 0 || _originals.Count != 0 || _restrictions.Count != 0) RestoreAndDestroy(true);

                _scanAll = true;

                return;

            }

            try { ApplyBays(); }

            catch (Exception error)

            {

                RestoreAndDestroy(true);

                Enabled = false; _cityStart.Stopped();

                Mod.Log.Error("Fixed parking stopped: " + error);

            }

        }



        private void ApplyBays()
        {
            parkingRoadInputs.Clear();
            try { ApplyBaysCore(); }
            finally { parkingRoadInputs.Clear(); }
        }

        private void ApplyBaysCore()
        {
            parkingCatalogChecked = false;

            if (_scanRequested) { _scanAll = true; _scanRequested = false; }

            float length = ParkingBayPolicy.Length(Mod.Settings.FixedParkingBayLength);

            if (_length != length || _setback != Mod.Settings.ParkingIntersectionSetback)

            { RestoreAndDestroy(true); _length = length; _setback = Mod.Settings.ParkingIntersectionSetback; }

            var pending = _pendingLanes; pending.Clear();

            _lanes.ResetFilter();
            if(MarkingChangeNotifications.Supported)
            {
                // Initial load/settings/save restore retains the existing full
                // parking scan. Ordinary updates use native lane lifecycle tags,
                // not a global Curve/PrefabRef writer fence on every callback.
                var inputs=_scanAll?_changedLanes:_parkingEvents;
                using(var changed=inputs.ToEntityArray(Allocator.Temp))foreach(var lane in changed)pending.Add(lane);
            }
            else
            {
            _lanes.ResetFilter();

            if (!_scanAll) _lanes.SetChangedVersionFilter(LaneChanges);

            try { using (var changed = _lanes.ToEntityArray(Allocator.Temp)) foreach (var lane in changed) pending.Add(lane); }

            finally { _lanes.ResetFilter(); }

            }

            CurbsideChangePipeline.For(World).Drain(ChangeConsumer.Parking, _queuedOwners);
            foreach (var owner in _queuedOwners) if (EntityManager.Exists(owner) && EntityManager.HasBuffer<Game.Net.SubLane>(owner))

                    foreach (var entry in EntityManager.GetBuffer<Game.Net.SubLane>(owner, true))

                    {

                        var lane = entry.m_SubLane;

                        // Reject preview/deleted members before registering
                        // native prefab/curve reads for the committed pass.
                        if (!EntityManager.HasComponent<Deleted>(lane) && !EntityManager.HasComponent<Game.Tools.Temp>(lane) && EntityManager.HasComponent<Game.Net.ParkingLane>(lane) && EntityManager.HasComponent<PrefabRef>(lane) && EntityManager.HasComponent<Curve>(lane) && EntityManager.HasComponent<Owner>(lane)) pending.Add(lane);

                    }

            _queuedOwners.Clear();CurbsideChangePipeline.For(World).Clear(ChangeConsumer.Parking);

            CollectReadyParking(pending);

            if (pending.Count == 0) { _scanAll = false; return; }

            CleanupParkingRecords(pending);

            foreach (var lane in pending)

            {

                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)
                    || EntityManager.HasComponent<Game.Tools.Temp>(lane))
                { ForgetParkingReadiness(lane); continue; }
                if (!EntityManager.HasComponent<Owner>(lane) || !EntityManager.HasComponent<PrefabRef>(lane)
                    || !EntityManager.HasComponent<Curve>(lane))
                { DeferParkingInputs(lane); continue; }
                var owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;

                if (!EntityManager.HasComponent<Road>(owner) || EntityManager.HasComponent<Deleted>(owner))
                { ForgetParkingReadiness(lane); continue; }

                byte mode = ParkingLaneReadPolicy.Mode(EntityManager, owner, lane);
                bool marked = mode >= 2;

                if (!marked)

                {
                    ForgetParkingReadiness(lane);

                    if (mode == 0) RestoreRestriction(lane);

                    if (_originals.TryGetValue(lane, out var saved) && EntityManager.Exists(saved))

                    {

                        // Restore our copy only. If native road regeneration already

                        // supplied a newer vanilla definition, preserve that definition.

                        var currentReference = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;

                        if (_copies.TryGetValue(saved, out var privateCopy) && currentReference == privateCopy)

                            SetParkingDefinition(lane,saved);

                        _originals.Remove(lane);
                        ForgetParkingIfUnused(lane);

                        if (!EntityManager.HasComponent<Updated>(lane)) EntityManager.AddComponent<Updated>(lane);

                        CurbLineEmissionSystem.QueueParkingRoad(owner);

                    }

                    // Native spacing, with the user's intersection setback retained.

                    if (mode != 0) ApplySetback(lane, owner); continue;

                }

                var parking = EntityManager.GetComponentData<Game.Net.ParkingLane>(lane);

                if ((parking.m_Flags & (ParkingLaneFlags.VirtualLane | ParkingLaneFlags.SpecialVehicles | ParkingLaneFlags.ParkingDisabled)) != 0)
                { ForgetParkingReadiness(lane); continue; }

                Entity current = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;

                bool known = _originals.TryGetValue(lane, out var original);

                if (known && current != original && (!_copies.TryGetValue(original, out var oldCopy) || current != oldCopy))

                { _originals.Remove(lane); ForgetParkingIfUnused(lane); known = false; }

                if (!known) original = current;

                if (!EntityManager.Exists(original) || !EntityManager.HasComponent<ParkingLaneData>(original)
                    || !EntityManager.HasComponent<NetLaneData>(original))
                { DeferParkingDefinition(lane, original); continue; }

                var data = EntityManager.GetComponentData<ParkingLaneData>(original);

                if (!math.isfinite(data.m_SlotAngle) || math.abs(data.m_SlotAngle) > 0.01f)
                { ForgetParkingReadiness(lane); continue; }

                ApplySetback(lane, owner);

                // Apply native slots to existing roads too. Parked cars keep

                // their transforms; occupancy blocks their current space and

                // subsequent arrivals use the fixed slot grid.

                ForgetParkingReadiness(lane);

                if (!_copies.TryGetValue(original, out var copy) || !EntityManager.Exists(copy))

                {

                    copy = EntityManager.Instantiate(original);
                    World.GetOrCreateSystemManaged<VisualLifecycleSystem>().TrackDefinition(copy, original, "fixed-parking");
                    EntityManager.AddComponent<MGRPrivateVisualPrefab>(copy);

                    // Do not register/reinitialize a managed prefab. Only

                    // this private ECS copy's parking data is changed.

                    if (EntityManager.HasComponent<Created>(copy)) EntityManager.RemoveComponent<Created>(copy);

                    if (EntityManager.HasComponent<Updated>(copy)) EntityManager.RemoveComponent<Updated>(copy);

                    data.m_SlotInterval = ParkingBayPolicy.NativeInterval(length);

                    data.m_SlotSize = new float2(EntityManager.GetComponentData<NetLaneData>(original).m_Width, length);

                    data.m_MaxCarLength = math.max(0f, length - 0.50f);

                    EntityManager.SetComponentData(copy, data);

                    _copies[original] = copy;

                }

                if (current != copy) SetParkingDefinition(lane,copy);

                _originals[lane] = original;
                _parkingOwners.Add(owner, lane);

                if (!known)

                {

                    if (!EntityManager.HasComponent<Updated>(lane)) EntityManager.AddComponent<Updated>(lane);

                    CurbLineEmissionSystem.QueueParkingRoad(owner);

                }

            }

            _scanAll = false;

        }



        private void RestoreRestriction(Entity lane)

        {

            if (!_restrictions.TryGetValue(lane, out var added)) return;

            bool removed = false;

            if (EntityManager.Exists(lane) && EntityManager.HasBuffer<LaneOverlap>(lane))

            {

                // A native/foreign producer may already have replaced these
                // entries. Inspect before obtaining a writable buffer or marking
                // the lane Updated; neither is needed if nothing is removed.
                if (ContainsOwnedOverlap(EntityManager.GetBuffer<LaneOverlap>(lane, true), added))
                {
                    var buffer = EntityManager.GetBuffer<LaneOverlap>(lane);
                    foreach (var owned in added)
                        for (int i = buffer.Length - 1; i >= 0; i--)
                            if (buffer[i].Equals(owned)) { buffer.RemoveAt(i); removed = true; break; }
                }

            }

            _restrictions.Remove(lane);
            ForgetParkingIfUnused(lane);
            if(removed&&EntityManager.Exists(lane)&&!EntityManager.HasComponent<Deleted>(lane)&&!EntityManager.HasComponent<Updated>(lane))EntityManager.AddComponent<Updated>(lane);

        }



        private bool Junction(Entity node)

        {

            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return false;

            int count = 0;

            foreach (var connection in EntityManager.GetBuffer<ConnectedEdge>(node, true))

                if (EntityManager.HasComponent<Road>(connection.m_Edge) && !EntityManager.HasComponent<Deleted>(connection.m_Edge)

                    && !EntityManager.HasComponent<Game.Tools.Temp>(connection.m_Edge)) count++;

            return count >= 3;

        }



        private void ApplySetback(Entity lane, Entity road)

        {

            bool banned=ParkingBanPolicy.Banned(EntityManager,road,Colossal.Mathematics.MathUtils.Position(EntityManager.GetComponentData<Curve>(lane).m_Bezier,.5f));
            if (!banned && _setback <= 0f) { RestoreRestriction(lane); return; }

            if (!EntityManager.HasBuffer<LaneOverlap>(lane)

                || !EntityManager.HasBuffer<Game.Net.SubLane>(road) || !EntityManager.HasComponent<Game.Net.Edge>(road)) return;

            float lower = 0f, upper = 1f;

            var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;

            var marking = World.GetOrCreateSystemManaged<CurbLineEmissionSystem>();
            // Native parking notifications without an applicable choice do not
            // need the marking catalog. Refresh once only when setback/ban
            // calculation actually needs the current stop-mark definitions.
            if (!parkingCatalogChecked)
            {
                marking.RefreshDefinitionsIfNeeded();
                parkingCatalogChecked = true;
            }

            var inputs = ReadParkingRoadInputs(road);
            Entity blocker = inputs.Blocker;
            if (blocker == Entity.Null) return;
            bool roadStartJunction = inputs.StartJunction, roadEndJunction = inputs.EndJunction;

            float2 delta = new float2(float.NaN);

            if (EntityManager.HasComponent<EdgeLane>(lane)) delta = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;

            float firstRoadPosition = float.NaN, lastRoadPosition = float.NaN;

            if (inputs.HasCurve)
            {
                var roadCurve = inputs.Curve.m_Bezier;

                Colossal.Mathematics.MathUtils.Distance(roadCurve, curve.a, out firstRoadPosition);

                Colossal.Mathematics.MathUtils.Distance(roadCurve, curve.d, out lastRoadPosition);

            }

            bool start = ParkingSetback.JunctionEnd(delta.x, firstRoadPosition, roadStartJunction, roadEndJunction);

            bool end = ParkingSetback.JunctionEnd(delta.y, lastRoadPosition, roadStartJunction, roadEndJunction);

            bool forward = marking.LaneForward(road, lane, curve);
            var stops = inputs.Stops;
            if (stops == null)
            {
                stops = marking.CaptureParkingStops(road);
                // Foreign stop/parking hybrids retain a fresh read per lane:
                // private parking-prefab replacement can change their membership.
                if (stops.Reusable) inputs.Stops = stops;
            }
            stops.Range(curve, forward, out lower, out upper);

            bool available = ParkingSetback.TryLimits(curve, lower, upper, start, end, _setback, out float first, out float last);

            var additions = new List<LaneOverlap>();

            if (banned || !available) additions.Add(new LaneOverlap(blocker, new float4(0f, 1f, 0f, 1f), OverlapFlags.Road, 0f, 0));

            else

            {

                if (first > 0f) { var overlap = new LaneOverlap(blocker, new float4(0f, first, 0f, 1f), OverlapFlags.Road, 0f, 0); overlap.m_ThisEnd = (byte)math.clamp(math.ceil(first * 255f), 0f, 255f); additions.Add(overlap); }

                if (last < 1f) { var overlap = new LaneOverlap(blocker, new float4(last, 1f, 0f, 1f), OverlapFlags.Road, 0f, 0); overlap.m_ThisStart = (byte)math.clamp(math.floor(last * 255f), 0f, 255f); additions.Add(overlap); }

            }

            if (additions.Count == 0) { RestoreRestriction(lane); return; }

            if (_restrictions.TryGetValue(lane, out var existing) && existing.Count == additions.Count)

            {

                bool same = true;

                var currentBuffer = EntityManager.GetBuffer<LaneOverlap>(lane, true);

                for (int i = 0; i < additions.Count; i++)

                {

                    bool present = false;

                    foreach (var current in currentBuffer) if (current.Equals(additions[i])) { present = true; break; }

                    if (!existing[i].Equals(additions[i]) || !present) { same = false; break; }

                }

                if (same) return;

            }

            RestoreRestriction(lane);

            var overlaps = EntityManager.GetBuffer<LaneOverlap>(lane);

            foreach (var overlap in additions) overlaps.Add(overlap);

            // Native parking expects overlap ranges ordered by their start.

            for (int i = 1; i < overlaps.Length; i++)

            {

                var value = overlaps[i]; int j = i - 1;

                while (j >= 0 && overlaps[j].CompareTo(value) > 0) { overlaps[j + 1] = overlaps[j]; j--; }

                overlaps[j + 1] = value;

            }

            bool unchangedSinceSave = SameAsSavedSetback(lane, road, additions);
            _restrictions[lane] = additions;
            _parkingOwners.Add(road, lane);
            if(!EntityManager.HasComponent<Updated>(lane))EntityManager.AddComponent<Updated>(lane);

            if (!unchangedSinceSave) CurbLineEmissionSystem.QueueParkingRoad(road);

        }





    }



    public partial class FixedParkingRestoreSystem : GameSystemBase

    {

        protected override void OnUpdate() { if (!Mod.Saving) World.GetOrCreateSystemManaged<FixedParkingSystem>().RestoreReferences(); }

    }

}
