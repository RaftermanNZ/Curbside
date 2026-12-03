using System;
using System.Reflection;

// Game 1.7 surface identities: the shared road material and network grass
// were renamed. Only the exact native identities may gain a role.
class SurfaceIdentity17Checks
{
    static readonly Assembly A = Assembly.LoadFrom("MedianGrassReplacement.dll");
    static readonly Type Policy = A.GetType("MedianGrassReplacement.Systems.GlobalSurfacePolicy", true);
    static readonly Type Grass = A.GetType("MedianGrassReplacement.Systems.MedianMaterialSystem", true);
    static int count;
    static void Check(bool ok, string text) { count++; if (!ok) throw new Exception(text); }
    static int Kind(string name) => (int)Policy.GetMethod("Kind", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { name, "BH/NetCompositionMeshLitShader" });
    static bool Sidewalk(string texture) => (bool)Policy.GetMethod("SharedRoad17SidewalkSource", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { texture });
    static bool GrassName(string name) => (bool)Grass.GetMethod("IsRoadGrassMaterialName", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { name });
    static void Main()
    {
        Check(Kind("Batch (Asphalt_d74ffe82ee95e2cdef1ca37aa95e5ff6)") == 3, "1.7 shared road must carry road and sidewalk");
        Check(Kind("Batch (road_0123456789abcdef0123456789abcdef)") == 3, "1.6 shared road rule changed");
        Check(Kind("Batch (Asphalt_00000000000000000000000000000000)") == 1, "Other asphalt materials must stay road-only");
        Check(Kind("Batch (asphalt_d74ffe82ee95e2cdef1ca37aa95e5ff6)") == 1, "Shared road identity must be exact");
        Check(Kind("Batch (Asphalt_d74ffe82ee95e2cdef1ca37aa95e5ff6) Copy") == 1, "Shared road identity must be exact");
        Check(Kind("Batch (RoadGrassTemperate_6c3a9df2308103e6293738fc72aba0b8)") == 0, "Network grass must stay out of global surfaces");
        Check(Kind("Batch (RoadParts_fd2f1ba292ce7cb4bad2e70c92f91516)") == 0, "RoadParts must stay unclassified");
        Check(Kind("Batch (SidewalkBike350cm_6f7475dbde852d5c66c12eb4c15f5cc0)") == 2, "Existing sidewalk rule changed");
        Check(Kind("Batch (RailBallast_Tracks_604d1c22d34d43d0897e43d4982361db)") == 0, "Rail must stay excluded");
        Check(Sidewalk("ConcreteSidewalk_BaseColor_a5e22d1883713b982c03383ddb632496_x [Blob_Net.cok@ConcreteSidewalk_BaseColor.Texture]"), "Native 1.7 sidewalk texture must qualify");
        Check(!Sidewalk("ConcreteSidewalk_BaseColor_ffffffffffffffffffffffffffffffff"), "Other sidewalk textures must not qualify");
        Check(!Sidewalk("MGR::CurbsideSidewalk-v2-2k_BaseColor") && !Sidewalk(null) && !Sidewalk(""), "Replaced or missing texture must not qualify");
        Check(GrassName("Batch (RoadGrass_50332d58933f19f4484c33141c83d019)"), "1.6 grass identity lost");
        Check(GrassName("Batch (RoadGrassTemperate_6c3a9df2308103e6293738fc72aba0b8)"), "1.7 grass identity missing");
        Check(!GrassName("Batch (RoadGrassTemperate_00000000000000000000000000000000)") && !GrassName("Batch (SidewalkGrass5_e10823b778d5d1eb5dc2942fa1af0698)") && !GrassName(null), "Grass identity must be exact");
        Console.WriteLine("PASS SurfaceIdentity17: " + count + " checks (exact 1.7 shared road and grass identities; other materials unchanged).");
    }
}
