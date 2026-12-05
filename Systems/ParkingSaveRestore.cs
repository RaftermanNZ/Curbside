using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    public partial class FixedParkingSystem
    {
        // A save removes parking setbacks and private definitions, and the next
        // scan applies them again. Line paint is not rebuilt in between, so an
        // identical setback needs no line work. Remember what the save removed
        // and which roads still carry the paint built before the save.
        private static readonly Dictionary<Entity, List<LaneOverlap>> _savedSetbacks = new Dictionary<Entity, List<LaneOverlap>>();
        private static readonly HashSet<Entity> _savedSetbackRoads = new HashSet<Entity>();

        // Called by line paint for every road it rebuilds. A road rebuilt after
        // the save may have seen the restored native state, so it must be queued.
        internal static void PaintRebuilt(Entity road)
        {
            if (_savedSetbackRoads.Count != 0) _savedSetbackRoads.Remove(road);
        }

        private static void ForgetSavedSetbacks()
        {
            _savedSetbacks.Clear();
            _savedSetbackRoads.Clear();
        }

        private void RememberSavedSetbacks()
        {
            ForgetSavedSetbacks();
            foreach (var pair in _restrictions)
            {
                var lane = pair.Key;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)
                    || !EntityManager.HasComponent<Owner>(lane)) continue;
                _savedSetbacks[lane] = new List<LaneOverlap>(pair.Value);
                _savedSetbackRoads.Add(EntityManager.GetComponentData<Owner>(lane).m_Owner);
            }
        }

        // True only for the first re-apply after a save, with the same entries
        // in the same order, on a road whose paint has not been rebuilt since.
        private bool SameAsSavedSetback(Entity lane, Entity road, List<LaneOverlap> additions)
        {
            if (!_savedSetbacks.TryGetValue(lane, out var saved)) return false;
            _savedSetbacks.Remove(lane);
            if (!_savedSetbackRoads.Contains(road) || saved.Count != additions.Count) return false;
            for (int i = 0; i < saved.Count; i++)
                if (!saved[i].Equals(additions[i])) return false;
            return true;
        }
    }
}
