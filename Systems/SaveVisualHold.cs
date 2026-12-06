using System.Collections.Generic;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    // Save without tearing down Curbside paint.
    //
    // The old save path deleted every Curbside line and crosswalk before the
    // save, revealed the native markings and rebuilt everything afterwards,
    // so players saw default markings flash and a rebuild stall.
    //
    // Native facts this relies on (Game.dll / Colossal.Core.dll, audited for
    // the module identities in MarkingSerializationProfile):
    // - SaveGameSystem runs the whole Serialize phase (this coordinator,
    //   BeginPrefabSerialization, SerializerSystem, EndPrefabSerialization,
    //   WriteSystem) inside ONE OnUpdate call. No frame renders in between.
    // - SerializerSystem.m_Query and PrimaryPrefabReferencesSystem use default
    //   query options, so entities tagged Unity.Entities.Disabled are neither
    //   written nor counted as prefab references (MarkingSerializationQuery
    //   re-checks the serializer query at save start).
    // - BinaryWriter.Write(Entity) writes -1 for an entity outside the saved
    //   set, so a saved road must not list a held lane in its Game.Net.SubLane buffer.
    // - Game.Tools.Hidden is not serializable; native markings can stay hidden.
    //
    // Hold: at the coordinator (before BeginPrefabSerialization) committed
    // Curbside paint actors get Disabled and leave their owners' Game.Net.SubLane
    // buffers, and the derived tags the old path removed from native entities
    // (MGRReplacedPaint, MGRHiddenJunctionLine, RDCHiddenDecal) are removed.
    // The file therefore matches the old path's file. Release: right after
    // SerializerSystem (the existing paired exit hook), everything is put
    // back exactly, before any frame renders. Curbside paint definitions are
    // registered prefabs with their own index; with no saved reference they
    // are simply not written, as before.
    //
    // Visual powerlines (poles and wires) use the same hold: poles have no
    // owner, wires are plain utility lanes without flow mapping, and the
    // scaled pole definitions carry the Prefab tag with PrefabData disabled,
    // so no default query (prefab index or serializer) sees them.
    // Fixed parking keeps its private definitions too (ParkingSaveHold).
    // Signals keep their applied props too (SignalSaveHold): values are swapped
    // to vanilla for the file only, and signal wires are held like powerlines.
    // Street lighting still uses the old teardown.
    public partial class GeneratedVisualSaveSystem
    {
        private struct DetachedLane
        {
            internal Entity Owner;
            internal int Index;
            internal Game.Net.SubLane Element;
        }

        private bool paintHoldPlanned;
        private bool paintHeld;
        private readonly List<Entity> heldPaint = new List<Entity>();
        private readonly List<DetachedLane> detachedLanes = new List<DetachedLane>();
        private readonly List<Entity> strippedReplaced = new List<Entity>();
        private readonly List<Entity> strippedJunction = new List<Entity>();
        private readonly List<KeyValuePair<Entity, RDCHiddenDecal>> strippedDecals = new List<KeyValuePair<Entity, RDCHiddenDecal>>();
        private EntityQuery heldPaintQuery, heldVisualQuery, replacedQuery, junctionQuery, decalQuery;
        private bool powerlinesHeld, parkingHeld, signalsHeld;
        // Paint only, or paint and visual powerlines when the serializer skips Prefab-tagged definitions.
        private EntityQuery HeldQuery => powerlinesHeld || signalsHeld ? heldVisualQuery : heldPaintQuery;
        // heldVisualQuery also matches families that fell back to the old path.
        private bool InHold(Entity entity)
            => EntityManager.HasComponent<MGRVisualPowerlineRuntime>(entity) ? powerlinesHeld
             : EntityManager.HasComponent<MGRSignalWire>(entity) ? signalsHeld : true;

        // Paint systems ask this in their save callbacks: true means "keep
        // your state and visuals; the hold covers the file".
        internal static bool HoldsPaint(World world)
            => world?.GetExistingSystemManaged<GeneratedVisualSaveSystem>()?.paintHoldPlanned == true;

        internal bool PaintHoldPlanned => paintHoldPlanned;

        // Asked by the powerline and parking save callbacks: true means keep
        // state and definitions; the hold covers the file.
        internal static bool HoldsPowerlines(World world)
        {
            var save = world?.GetExistingSystemManaged<GeneratedVisualSaveSystem>();
            return save != null && save.paintHoldPlanned && save.powerlinesHeld;
        }
        internal static bool HoldsSignals(World world)
        {
            var save = world?.GetExistingSystemManaged<GeneratedVisualSaveSystem>();
            return save != null && save.paintHoldPlanned && save.signalsHeld;
        }
        internal static bool HoldsParking(World world)
        {
            var save = world?.GetExistingSystemManaged<GeneratedVisualSaveSystem>();
            return save != null && save.paintHoldPlanned && save.parkingHeld;
        }

        // Native SubObjectHiddenSystem and LaneHiddenSystem (Modification5)
        // remove Hidden every frame from owned objects and lanes whose owner is
        // visible. Decal, junction-line and replaced-paint systems put it back
        // before PreCulling, but they pause for the whole save window. While
        // the hold keeps their markers, keep only that repair running in the
        // frames around the Serialize update, so hidden native arrows, speed
        // limits and markings do not show while a save is in progress. Hidden
        // is not saved; no frame runs between hold and release.
        internal static int RehideWhileSaving(World world, EntityQuery revealed, System.Predicate<Entity> skip = null)
        {
            if (!HoldsPaint(world) || revealed.IsEmpty) return 0;
            var manager = world.EntityManager;
            int count = 0;
            using (var entities = revealed.ToEntityArray(Allocator.Temp))
            using (var visibility = new EntityCommandBuffer(Allocator.Temp))
            {
                foreach (var entity in entities)
                {
                    if (!manager.Exists(entity) || manager.HasComponent<Deleted>(entity) || manager.HasComponent<Temp>(entity)
                        || manager.HasComponent<Hidden>(entity) || (skip != null && skip(entity))) continue;
                    visibility.AddComponent<Hidden>(entity);
                    if (!manager.HasComponent<BatchesUpdated>(entity)) visibility.AddComponent<BatchesUpdated>(entity);
                    count++;
                }
                if (count != 0) visibility.Playback(manager);
            }
            return count;
        }

        private void CreateHoldQueries()
        {
            heldPaintQuery = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<MGRCurbMarking>(), ComponentType.ReadOnly<MGRIntersectionPaint>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<MGRTemporaryPreviewPaint>() }
            });
            heldVisualQuery = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<MGRCurbMarking>(), ComponentType.ReadOnly<MGRIntersectionPaint>(), ComponentType.ReadOnly<MGRVisualPowerlineRuntime>(), ComponentType.ReadOnly<MGRSignalWire>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<MGRTemporaryPreviewPaint>() }
            });
            replacedQuery = GetEntityQuery(ComponentType.ReadOnly<MGRReplacedPaint>());
            junctionQuery = GetEntityQuery(ComponentType.ReadOnly<MGRHiddenJunctionLine>());
            decalQuery = GetEntityQuery(ComponentType.ReadOnly<RDCHiddenDecal>());
        }

        // Paint the hold can keep: plain marking lanes (no traffic role, so no
        // native lane references them) on a live, non-disposable definition.
        private bool Holdable(Entity entity)
        {
            if (!EntityManager.HasComponent<PrefabRef>(entity)) return false;
            if (EntityManager.HasComponent<Owner>(entity) && !EntityManager.HasComponent<Game.Net.Lane>(entity)) return false;
            if (EntityManager.HasComponent<Game.Net.CarLane>(entity) || EntityManager.HasComponent<Game.Net.ParkingLane>(entity)
                || EntityManager.HasComponent<Game.Net.PedestrianLane>(entity) || EntityManager.HasComponent<Game.Net.TrackLane>(entity)
                || EntityManager.HasComponent<Game.Net.SecondaryLane>(entity) || EntityManager.HasComponent<Game.Net.MasterLane>(entity)
                || EntityManager.HasComponent<Game.Net.SlaveLane>(entity) || EntityManager.HasComponent<Game.Net.ConnectionLane>(entity)) return false;
            var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            return EntityManager.Exists(prefab) && !EntityManager.HasComponent<Deleted>(prefab)
                && !EntityManager.HasComponent<MGRPrivateVisualPrefab>(prefab);
        }

        // Powerline poles are created from the native pole archetype. A native
        // child (a generated sub-lane or sub-object) would be saved with an
        // owner the file does not contain, so a powerline actor with children
        // is not held: powerlines then use the old teardown for that save.
        private bool PowerlineHoldable(Entity entity)
        {
            if (!Holdable(entity)) return false;
            if (EntityManager.HasBuffer<Game.Net.SubLane>(entity) && EntityManager.GetBuffer<Game.Net.SubLane>(entity, true).Length != 0) return false;
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(entity) && EntityManager.GetBuffer<Game.Objects.SubObject>(entity, true).Length != 0) return false;
            return true;
        }

        // Signal wires are native cable lanes spawned like powerline wires.
        private bool HoldableActor(Entity entity)
            => EntityManager.HasComponent<MGRVisualPowerlineRuntime>(entity) || EntityManager.HasComponent<MGRSignalWire>(entity) ? PowerlineHoldable(entity) : Holdable(entity);

        // Save start, before the native GPU-frame wait. Plan the hold only when
        // every committed paint actor qualifies; otherwise the old path runs
        // unchanged for the whole save.
        private void PlanPaintHold()
        {
            paintHoldPlanned = false; powerlinesHeld = false; parkingHeld = false; signalsHeld = false;
            if (paintHeld) ReleasePaint();
            if (!MarkingSerializationProfile.Supported)
            {
                Mod.Log.Warn("Save paint hold not used: unreviewed native modules; Curbside paint is rebuilt after this save.");
                return;
            }
            if (!MarkingSerializationQuery.Supports(World))
            {
                Mod.Log.Warn("Save paint hold not used: the native serializer query no longer excludes held actors.");
                return;
            }
            NativeVisualInvalidation.CompleteReaders(World);
            powerlinesHeld = MarkingSerializationQuery.SupportsPrefabTags(World);
            parkingHeld = MarkingSerializationQuery.SupportsHeldDefinitions(World);
            if (!powerlinesHeld) Mod.Log.Warn("Save powerline hold not used: the native serializer query no longer skips prefab definitions.");
            if (!parkingHeld) Mod.Log.Warn("Save parking hold not used: a native prefab save query no longer skips disabled definitions.");
            // Signal props only swap component values; their wires need the
            // same checks as powerline wires.
            signalsHeld = true;
            using (var actors = heldVisualQuery.ToEntityArray(Allocator.Temp))
                foreach (var actor in actors)
                    if (EntityManager.HasComponent<MGRSignalWire>(actor) && !PowerlineHoldable(actor))
                    {
                        Mod.Log.Warn("Save signal hold not used: wire " + actor + " cannot be held; signals are redone after this save.");
                        signalsHeld = false;
                        break;
                    }
            if (powerlinesHeld)
                using (var actors = heldVisualQuery.ToEntityArray(Allocator.Temp))
                    foreach (var actor in actors)
                        if (EntityManager.HasComponent<MGRVisualPowerlineRuntime>(actor) && !PowerlineHoldable(actor))
                        {
                            // Powerlines fall back to the old teardown alone.
                            Mod.Log.Warn("Save powerline hold not used: actor " + actor + " cannot be held; powerlines are rebuilt after this save.");
                            powerlinesHeld = false;
                            break;
                        }
            using (var actors = heldPaintQuery.ToEntityArray(Allocator.Temp))
                foreach (var actor in actors)
                    if (!Holdable(actor))
                    {
                        Mod.Log.Warn("Save paint hold not used: paint actor " + actor + " cannot be held; Curbside paint is rebuilt after this save.");
                        return;
                    }
            paintHoldPlanned = true;
        }

        // Early retirement skips paint the hold will keep.
        private bool HeldByPlan(Entity entity)
            => paintHoldPlanned && HeldQuery.Matches(entity) && InHold(entity);

        // Coordinator, before BeginPrefabSerialization (same native update as
        // the serializer). Every committed paint actor is held; one that no
        // longer qualifies is retired like the old final sweep does.
        private void HoldPaint()
        {
            if (!paintHoldPlanned || paintHeld) return;
            EntityManager.CompleteAllTrackedJobs();
            var actors = new List<Entity>();
            using (var all = HeldQuery.ToEntityArray(Allocator.Temp))
                foreach (var actor in all)
                {
                    if (!InHold(actor)) continue;
                    if (HoldableActor(actor)) actors.Add(actor);
                    else
                    {
                        Mod.Log.Warn("Save paint hold: actor " + actor + " changed during the save wait and is rebuilt after the save.");
                        // The powerline system keeps its records through a hold;
                        // a retired pole or wire means it must start over.
                        if (EntityManager.HasComponent<MGRVisualPowerlineRuntime>(actor)) VisualPowerlineSystem.RequestRebuildAfterSave();
                        if (EntityManager.HasComponent<MGRSignalWire>(actor)) SignalWireSystem.RequestRebuildAfterSave(World, actor);
                        GeneratedVisualLifecycle.RetireNow(World, actor);
                    }
                }

            // Derived tags the old path removed from native entities.
            using (var entities = replacedQuery.ToEntityArray(Allocator.Temp)) strippedReplaced.AddRange(entities);
            using (var entities = junctionQuery.ToEntityArray(Allocator.Temp)) strippedJunction.AddRange(entities);
            using (var entities = decalQuery.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                    strippedDecals.Add(new KeyValuePair<Entity, RDCHiddenDecal>(entity, EntityManager.GetComponentData<RDCHiddenDecal>(entity)));

            // Owner Game.Net.SubLane membership, recorded with positions (buffers are
            // read before any structural change below).
            var held = new HashSet<Entity>(actors);
            var owners = new HashSet<Entity>();
            foreach (var actor in actors)
                if (EntityManager.HasComponent<Owner>(actor)) owners.Add(EntityManager.GetComponentData<Owner>(actor).m_Owner);
            foreach (var owner in owners)
            {
                if (!EntityManager.Exists(owner) || !EntityManager.HasBuffer<Game.Net.SubLane>(owner)) continue;
                bool found = false;
                {
                    var probe = EntityManager.GetBuffer<Game.Net.SubLane>(owner, true);
                    for (int i = 0; i < probe.Length; i++) if (held.Contains(probe[i].m_SubLane)) { found = true; break; }
                }
                if (!found) continue;
                var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(owner);
                for (int i = 0; i < lanes.Length; i++)
                    if (held.Contains(lanes[i].m_SubLane))
                        detachedLanes.Add(new DetachedLane { Owner = owner, Index = i, Element = lanes[i] });
                for (int i = lanes.Length - 1; i >= 0; i--)
                    if (held.Contains(lanes[i].m_SubLane)) lanes.RemoveAt(i);
            }

            heldPaint.AddRange(actors);
            paintHeld = true;
            try
            {
                Strip<MGRReplacedPaint>(strippedReplaced);
                Strip<MGRHiddenJunctionLine>(strippedJunction);
                var decals = new List<Entity>(strippedDecals.Count);
                foreach (var pair in strippedDecals) decals.Add(pair.Key);
                Strip<RDCHiddenDecal>(decals);
                using (var array = new NativeArray<Entity>(heldPaint.ToArray(), Allocator.Temp))
                    EntityManager.AddComponent(array, ComponentType.ReadWrite<Disabled>());
            }
            catch
            {
                ReleasePaint();
                throw;
            }
            int poles = 0, wires = 0;
            foreach (var actor in heldPaint)
                if (EntityManager.HasComponent<MGRVisualPowerlineRuntime>(actor)) poles++;
                else if (EntityManager.HasComponent<MGRSignalWire>(actor)) wires++;
            Mod.Log.Info("Save paint hold: actors=" + heldPaint.Count + " (powerlines=" + (powerlinesHeld ? poles.ToString() : "old teardown")
                + ", parking=" + (parkingHeld ? "held" : "old teardown") + ", signalWires=" + (signalsHeld ? wires.ToString() : "old teardown") + ") laneLinks=" + detachedLanes.Count
                + " nativeTags=" + (strippedReplaced.Count + strippedJunction.Count + strippedDecals.Count) + "; nothing deleted or rebuilt.");
        }

        private void Strip<T>(List<Entity> entities) where T : unmanaged, IComponentData
        {
            if (entities.Count == 0) return;
            using (var array = new NativeArray<Entity>(entities.ToArray(), Allocator.Temp))
                EntityManager.RemoveComponent(array, ComponentType.ReadWrite<T>());
        }

        private List<Entity> Living(List<Entity> entities)
        {
            var result = new List<Entity>(entities.Count);
            foreach (var entity in entities) if (EntityManager.Exists(entity)) result.Add(entity);
            return result;
        }

        // Serializer exit (and every save-end/disposal path): put everything
        // back exactly. Idempotent.
        internal void ReleasePaint()
        {
            // Parking definitions are held by their own system; release them
            // on every path that releases paint.
            World.GetExistingSystemManaged<FixedParkingSystem>()?.ReleaseSaveHold();
            World.GetExistingSystemManaged<FarSideLightSystem>()?.ReleaseSaveHold();
            if (!paintHeld) { ClearHoldRecords(); return; }
            paintHeld = false;
            EntityManager.CompleteAllTrackedJobs();
            try
            {
                var actors = Living(heldPaint);
                if (actors.Count != 0)
                    using (var array = new NativeArray<Entity>(actors.ToArray(), Allocator.Temp))
                        EntityManager.RemoveComponent(array, ComponentType.ReadWrite<Disabled>());
                Restore<MGRReplacedPaint>(strippedReplaced);
                Restore<MGRHiddenJunctionLine>(strippedJunction);
                foreach (var pair in strippedDecals)
                {
                    if (!EntityManager.Exists(pair.Key)) continue;
                    if (!EntityManager.HasComponent<RDCHiddenDecal>(pair.Key)) EntityManager.AddComponentData(pair.Key, pair.Value);
                    else EntityManager.SetComponentData(pair.Key, pair.Value);
                }
                // Buffers last: no structural change follows. Ascending index
                // order recreates each owner's original sequence.
                foreach (var link in detachedLanes)
                {
                    if (!EntityManager.Exists(link.Owner) || !EntityManager.HasBuffer<Game.Net.SubLane>(link.Owner)
                        || !EntityManager.Exists(link.Element.m_SubLane)) continue;
                    var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(link.Owner);
                    bool present = false;
                    for (int i = 0; i < lanes.Length; i++) if (lanes[i].m_SubLane == link.Element.m_SubLane) { present = true; break; }
                    if (present) continue;
                    lanes.Insert(link.Index <= lanes.Length ? link.Index : lanes.Length, link.Element);
                }
            }
            finally { ClearHoldRecords(); }
        }

        private void Restore<T>(List<Entity> entities) where T : unmanaged, IComponentData
        {
            var living = new List<Entity>(entities.Count);
            foreach (var entity in entities) if (EntityManager.Exists(entity) && !EntityManager.HasComponent<T>(entity)) living.Add(entity);
            if (living.Count == 0) return;
            using (var array = new NativeArray<Entity>(living.ToArray(), Allocator.Temp))
                EntityManager.AddComponent(array, ComponentType.ReadWrite<T>());
        }

        private void ClearHoldRecords()
        {
            heldPaint.Clear(); detachedLanes.Clear();
            strippedReplaced.Clear(); strippedJunction.Clear(); strippedDecals.Clear();
        }

        // Save end: the plan covers exactly one save.
        private void EndPaintHold()
        {
            ReleasePaint();
            paintHoldPlanned = false; powerlinesHeld = false; parkingHeld = false; signalsHeld = false;
        }

        // A loaded city replaces every entity; drop records without touching them.
        private void ForgetPaintHold()
        {
            paintHeld = false; paintHoldPlanned = false; powerlinesHeld = false; parkingHeld = false; signalsHeld = false;
            ClearHoldRecords();
        }
    }
}
