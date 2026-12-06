using System.Collections.Generic;
using Game.Prefabs;
using Unity.Entities;
using ObjectTransform = Game.Objects.Transform;
using ObjectLight = Game.Objects.TrafficLight;

namespace MedianGrassReplacement.Systems
{
    // Signal save hold. The old save path undid every controlled signal, lamp
    // and suppressed prop, forgot all tracking and redid the whole city after
    // the save. With the hold planned (SaveVisualHold), the save callback
    // writes the same vanilla values the old undo wrote (prefab, pose, relative
    // attachment, pedestrian mask, lamp state) straight into the components,
    // and serializer exit writes the applied values back. Both happen in the
    // native save update before any frame renders, so no change tag, batch
    // refresh or re-apply is needed and the tracking survives the save.
    // Signal wires are held with the paint (Disabled). Generated lamps still
    // retire for the file; only their junctions are redone after the save.
    public partial class FarSideLightSystem
    {
        private struct HeldSignal
        {
            internal Entity Prop, Prefab;
            internal ObjectTransform Transform;
            internal bool PrefabChanged, TransformChanged, RelativeAdded, LightChanged, LampChanged;
            internal ObjectLight Light;
            internal Game.Objects.StreetLight Lamp;
        }

        private readonly List<HeldSignal> heldSignals = new List<HeldSignal>();
        private bool signalsHeldForSave;

        private void HoldSignalsForSave()
        {
            ReleaseSaveHold();
            { CompleteDependency(); Dependency = default; }
            EntityManager.CompleteAllTrackedJobs();
            int lampNodes = _generatedLamps.Count;
            try
            {
                // Generated lamps are Curbside entities owned by a junction; they
                // leave the file as before and only their junctions are redone.
                var nodes = new List<Entity>(_generatedLamps.Keys);
                ClearGeneratedLamps(true);
                foreach (var node in nodes) Requested.Add(node);

                signalsHeldForSave = true;
                foreach (var item in _moved) HoldProp(item.Key, item.Value);
                foreach (var item in _lamps) HoldProp(item.Key, item.Value);
                foreach (var item in _hiddenSignals)
                {
                    var prop = item.Key;
                    if (!_suppressedPrefabs.TryGetValue(prop, out var saved) || !Live(prop) || !EntityManager.HasComponent<PrefabRef>(prop)) continue;
                    if (EntityManager.GetComponentData<PrefabRef>(prop).m_Prefab != saved.Applied || saved.Applied == saved.Original) continue;
                    heldSignals.Add(new HeldSignal { Prop = prop, Prefab = saved.Applied, PrefabChanged = true });
                    EntityManager.SetComponentData(prop, new PrefabRef { m_Prefab = saved.Original });
                }
            }
            catch
            {
                ReleaseSaveHold();
                throw;
            }
            Mod.Log.Info("Signal save hold: props=" + heldSignals.Count + " controlled=" + _moved.Count + " lamps=" + _lamps.Count
                + " suppressed=" + _hiddenSignals.Count + " generatedLampJunctions=" + lampNodes + "; nothing undone or re-applied.");
        }

        // Same conditions and values as Undo(prop, moved, true), recorded first.
        private void HoldProp(Entity prop, Moved moved)
        {
            if (!Live(prop) || !EntityManager.HasComponent<ObjectTransform>(prop) || !EntityManager.HasComponent<PrefabRef>(prop)) return;
            var current = EntityManager.GetComponentData<PrefabRef>(prop).m_Prefab;
            if (current != moved.Prefab && current != moved.AppliedPrefab) return;
            var held = new HeldSignal { Prop = prop, Prefab = current, Transform = EntityManager.GetComponentData<ObjectTransform>(prop) };
            var owner = EntityManager.HasComponent<Game.Common.Owner>(prop) ? EntityManager.GetComponentData<Game.Common.Owner>(prop).m_Owner : Entity.Null;
            bool ownsPose = FarSideLightPolicy.CanRestorePose(owner, moved.Owner, current, moved.Prefab, moved.AppliedPrefab, held.Transform.Equals(moved.Applied));

            if (_originalLampStates.TryGetValue(prop, out var originalLamp) && EntityManager.HasComponent<Game.Objects.StreetLight>(prop))
            {
                held.Lamp = EntityManager.GetComponentData<Game.Objects.StreetLight>(prop);
                held.LampChanged = true;
            }
            if (EntityManager.HasComponent<ObjectLight>(prop))
            {
                var light = EntityManager.GetComponentData<ObjectLight>(prop);
                if (light.m_GroupMask1 == moved.AppliedPedMask && moved.AppliedPedMask != moved.OriginalPedMask) { held.Light = light; held.LightChanged = true; }
            }
            held.PrefabChanged = current == moved.AppliedPrefab && moved.AppliedPrefab != moved.Prefab;
            held.RelativeAdded = ownsPose && moved.HadRelative && !EntityManager.HasComponent<Game.Objects.Relative>(prop);
            held.TransformChanged = ownsPose && !held.Transform.Equals(moved.Original);
            if (!held.LampChanged && !held.LightChanged && !held.PrefabChanged && !held.RelativeAdded && !held.TransformChanged) return;

            // Record before writing, so a failure part-way is still released.
            heldSignals.Add(held);
            if (held.LampChanged) EntityManager.SetComponentData(prop, originalLamp);
            if (held.LightChanged) { var light = held.Light; light.m_GroupMask1 = moved.OriginalPedMask; EntityManager.SetComponentData(prop, light); }
            if (held.PrefabChanged) EntityManager.SetComponentData(prop, new PrefabRef { m_Prefab = moved.Prefab });
            if (held.RelativeAdded) EntityManager.AddComponentData(prop, moved.OriginalRelative);
            if (held.TransformChanged) EntityManager.SetComponentData(prop, moved.Original);
        }

        // Serializer exit and every save-end path (via SaveVisualHold). Idempotent.
        internal void ReleaseSaveHold()
        {
            if (!signalsHeldForSave) { heldSignals.Clear(); return; }
            signalsHeldForSave = false;
            try
            {
                for (int i = heldSignals.Count - 1; i >= 0; i--)
                {
                    var held = heldSignals[i];
                    if (!EntityManager.Exists(held.Prop)) continue;
                    if (held.TransformChanged && EntityManager.HasComponent<ObjectTransform>(held.Prop)) EntityManager.SetComponentData(held.Prop, held.Transform);
                    if (held.RelativeAdded && EntityManager.HasComponent<Game.Objects.Relative>(held.Prop)) EntityManager.RemoveComponent<Game.Objects.Relative>(held.Prop);
                    if (held.PrefabChanged && EntityManager.HasComponent<PrefabRef>(held.Prop)) EntityManager.SetComponentData(held.Prop, new PrefabRef { m_Prefab = held.Prefab });
                    if (held.LightChanged && EntityManager.HasComponent<ObjectLight>(held.Prop)) EntityManager.SetComponentData(held.Prop, held.Light);
                    if (held.LampChanged && EntityManager.HasComponent<Game.Objects.StreetLight>(held.Prop)) EntityManager.SetComponentData(held.Prop, held.Lamp);
                }
            }
            finally { heldSignals.Clear(); }
        }

        // A loaded city replaces every entity; drop records without touching them.
        private void ForgetSaveHold()
        {
            signalsHeldForSave = false;
            heldSignals.Clear();
        }
    }
}
