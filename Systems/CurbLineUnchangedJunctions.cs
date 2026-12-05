using System.Collections.Generic;
using Game.Net;
using Unity.Entities;
using Unity.Mathematics;

namespace MedianGrassReplacement.Systems
{
    public partial class CurbLineEmissionSystem
    {
        // A road rebuilt with identical output, paint ownership and junction caps
        // leaves its junctions exactly as they were. Rebuilding them would still
        // re-request every line and crosswalk source at those junctions, which is
        // the rework seen after a save or a parking re-apply. Only nodes this
        // rebuild marked are released; any earlier reason to rebuild them stays.
        private void KeepUnchangedJunctions(Entity road, Edge ends, List<JoinCap> before, bool startWasDirty, bool endWasDirty)
        {
            if (ends.m_Start == Entity.Null || before == null || !_caps.TryGetValue(road, out var after)) return;
            if (!SameCaps(before, after)) return;
            if (!startWasDirty) _dirtyNodes.Remove(ends.m_Start);
            if (!endWasDirty) _dirtyNodes.Remove(ends.m_End);
        }

        private static bool SameCaps(List<JoinCap> a, List<JoinCap> b)
        {
            if (ReferenceEquals(a, b) || a.Count != b.Count) return ReferenceEquals(a, b);
            for (int i = 0; i < a.Count; i++)
            {
                var x = a[i]; var y = b[i];
                if (x.Node != y.Node || x.Prefab != y.Prefab || !math.all(x.Point == y.Point) || !math.all(x.Outward == y.Outward)
                    || x.Kind != y.Kind || x.Side != y.Side || x.Boundary != y.Boundary) return false;
            }
            return true;
        }
    }
}
