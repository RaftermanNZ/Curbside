using System.Collections.Generic;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    // Save without destroying the private parking definitions.
    //
    // The old save path pointed every parking lane back at its original
    // definition, removed Curbside setbacks, destroyed the private copies and
    // re-created them on the next scan. The new copies are new entities, so
    // line paint saw every parking lane change and rebuilt those roads after
    // every save.
    //
    // While the paint hold is planned, the coordinator callback (before
    // BeginPrefabSerialization) writes the same file contents without
    // destroying anything: lanes point at the original definitions, Curbside
    // setback entries leave the LaneOverlap buffers, and the private copies get
    // Disabled. BeginPrefabSerializationSystem, EndPrefabSerializationSystem,
    // PrimaryPrefabReferencesSystem and SerializerSystem all use default query
    // options, so a Disabled copy is neither indexed, referenced nor written.
    // At serializer exit (ReleasePaint, also on every save-end path) everything
    // is put back exactly, in the same native update, before any frame renders.
    // No Updated tag is added either way: the live state never changes.
    public partial class FixedParkingSystem
    {
        private struct HeldParkingReference { internal Entity Entity, Original, Copy; }
        private struct HeldSetback { internal Entity Lane; internal int Index; internal LaneOverlap Value; }

        private bool saveHeld;
        private readonly List<HeldParkingReference> heldReferences = new List<HeldParkingReference>();
        private readonly List<HeldSetback> heldSetbacks = new List<HeldSetback>();
        private readonly List<Entity> heldCopies = new List<Entity>();

        private void HoldForSave()
        {
            ReleaseSaveHold();
            { CompleteDependency(); Dependency = default; }
            EntityManager.CompleteAllTrackedJobs();
            try
            {
                // Setbacks: record each owned entry with its index, then remove
                // from the end so the recorded indices stay valid.
                var found = new List<HeldSetback>();
                var used = new HashSet<int>();
                foreach (var pair in _restrictions)
                {
                    var lane = pair.Key;
                    if (!EntityManager.Exists(lane) || !EntityManager.HasBuffer<LaneOverlap>(lane)) continue;
                    found.Clear(); used.Clear();
                    {
                        var current = EntityManager.GetBuffer<LaneOverlap>(lane, true);
                        foreach (var owned in pair.Value)
                            for (int i = 0; i < current.Length; i++)
                                if (!used.Contains(i) && current[i].Equals(owned))
                                { used.Add(i); found.Add(new HeldSetback { Lane = lane, Index = i, Value = current[i] }); break; }
                    }
                    if (found.Count == 0) continue;
                    found.Sort((a, b) => a.Index.CompareTo(b.Index));
                    var buffer = EntityManager.GetBuffer<LaneOverlap>(lane);
                    for (int k = found.Count - 1; k >= 0; k--) buffer.RemoveAt(found[k].Index);
                    heldSetbacks.AddRange(found);
                }

                // References, including any another native system copied.
                if (_copies.Count != 0)
                {
                    var reverse = new Dictionary<Entity, Entity>();
                    foreach (var pair in _copies) reverse[pair.Value] = pair.Key;
                    // Every entity with a prefab: read the references in bulk.
                    using (var entities = _references.ToEntityArray(Allocator.Temp))
                    using (var references = _references.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                        for (int i = 0; i < entities.Length; i++)
                        {
                            var entity = entities[i]; var copy = references[i].m_Prefab;
                            if (!reverse.TryGetValue(copy, out var original) || !EntityManager.Exists(original)) continue;
                            heldReferences.Add(new HeldParkingReference { Entity = entity, Original = original, Copy = copy });
                            EntityManager.SetComponentData(entity, new PrefabRef(original));
                        }
                    foreach (var copy in _copies.Values)
                        if (EntityManager.Exists(copy) && !EntityManager.HasComponent<Disabled>(copy)) heldCopies.Add(copy);
                    // The copies are enabled again before EndPrefabSerialization,
                    // which sets PrefabData.m_Index from LoadedIndex[0]. Begin skips
                    // a Disabled copy, so its LoadedIndex may still be the value
                    // copied from the original at load. Make it the live index so
                    // End leaves the copy exactly as it was.
                    foreach (var copy in heldCopies)
                        if (EntityManager.HasComponent<PrefabData>(copy) && EntityManager.HasBuffer<LoadedIndex>(copy))
                        {
                            var index = EntityManager.GetBuffer<LoadedIndex>(copy);
                            index.ResizeUninitialized(1);
                            index[0] = new LoadedIndex { m_Index = EntityManager.GetComponentData<PrefabData>(copy).m_Index };
                        }
                }
                saveHeld = true;
                if (heldCopies.Count != 0)
                    using (var copies = new NativeArray<Entity>(heldCopies.ToArray(), Allocator.Temp))
                        EntityManager.AddComponent(copies, ComponentType.ReadWrite<Disabled>());
            }
            catch
            {
                saveHeld = true;
                ReleaseSaveHold();
                throw;
            }
            Mod.Log.Info("Parking save hold: references=" + heldReferences.Count + " setbacks=" + heldSetbacks.Count
                + " definitions=" + heldCopies.Count + "; nothing destroyed or re-applied.");
        }

        // Serializer exit and every save-end path. Idempotent.
        internal void ReleaseSaveHold()
        {
            if (!saveHeld) { ClearSaveHold(); return; }
            saveHeld = false;
            EntityManager.CompleteAllTrackedJobs();
            try
            {
                var living = new List<Entity>(heldCopies.Count);
                foreach (var copy in heldCopies) if (EntityManager.Exists(copy) && EntityManager.HasComponent<Disabled>(copy)) living.Add(copy);
                if (living.Count != 0)
                    using (var copies = new NativeArray<Entity>(living.ToArray(), Allocator.Temp))
                        EntityManager.RemoveComponent(copies, ComponentType.ReadWrite<Disabled>());
                foreach (var held in heldReferences)
                {
                    if (!EntityManager.Exists(held.Entity) || !EntityManager.Exists(held.Copy)
                        || !EntityManager.HasComponent<PrefabRef>(held.Entity)
                        || EntityManager.GetComponentData<PrefabRef>(held.Entity).m_Prefab != held.Original) continue;
                    EntityManager.SetComponentData(held.Entity, new PrefabRef(held.Copy));
                }
                // Buffers last. Ascending index order per lane recreates the
                // original sequence (native parking expects it sorted).
                foreach (var held in heldSetbacks)
                {
                    if (!EntityManager.Exists(held.Lane) || !EntityManager.HasBuffer<LaneOverlap>(held.Lane)) continue;
                    var buffer = EntityManager.GetBuffer<LaneOverlap>(held.Lane);
                    buffer.Insert(held.Index <= buffer.Length ? held.Index : buffer.Length, held.Value);
                }
            }
            finally { ClearSaveHold(); }
        }

        private void ClearSaveHold()
        {
            heldReferences.Clear(); heldSetbacks.Clear(); heldCopies.Clear();
        }

        // A loaded city replaces every entity; drop records without touching them.
        private void ForgetSaveHold()
        {
            saveHeld = false;
            ClearSaveHold();
        }
    }
}
