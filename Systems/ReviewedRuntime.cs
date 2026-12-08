using System;

namespace MedianGrassReplacement.Systems
{
    // Installed game builds whose native contracts Curbside has audited. Each
    // row holds the module version IDs of Game.dll, Unity.Entities.dll and
    // Colossal.Core.dll from one release. A recompiled module gets a new ID, so
    // an unknown build keeps the slower general paths until it is re-audited.
    internal static class ReviewedRuntime
    {
        private static readonly Guid[][] Builds =
        {
            // 1.6.4f1: reviewed for 0.6.5 through 0.6.7; still accepted.
            new[] { new Guid("46198354-d4f9-4d23-bf32-7e3c085d8b92"), new Guid("bfb47e8c-9b6e-4acf-8c6d-c80a7bff1c41"), new Guid("4e1271d0-ee7e-4fff-afd8-c460d5ad5c2d") },
            // 1.7.0f1: Game.dll diffed against 1.6.4f1 for every referenced type;
            // Unity.Entities is still the Entities 1.3.10 public surface; native
            // serializer, lane-visibility and tool-course contracts unchanged.
            new[] { new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d"), new Guid("448ca7c5-2c89-4230-9733-5ec411e01f75"), new Guid("1219256e-74b8-46e2-a180-57dfc62132b3") },
        };

        private static bool Has(int column, Guid id)
        {
            foreach (var build in Builds) if (build[column] == id) return true;
            return false;
        }

        internal static bool Game(Guid id) => Has(0, id);
        internal static bool Entities(Guid id) => Has(1, id);
        internal static bool Core(Guid id) => Has(2, id);

        // Modules from the same reviewed release.
        internal static bool GameAndEntities(Guid game, Guid entities)
        {
            foreach (var build in Builds) if (build[0] == game && build[1] == entities) return true;
            return false;
        }

        internal static bool Release(Guid game, Guid entities, Guid core)
        {
            foreach (var build in Builds) if (build[0] == game && build[1] == entities && build[2] == core) return true;
            return false;
        }

        // One startup line, so a player's log says which build they run. The
        // same game version can ship as a different build (another store or a
        // hotfix); its module IDs then differ and the gated features stay off.
        internal static string Describe()
        {
            Guid game = typeof(global::Game.Serialization.SerializerSystem).Module.ModuleVersionId;
            Guid entities = typeof(Unity.Entities.EntityQuery).Module.ModuleVersionId;
            Guid core = typeof(Colossal.Serialization.Entities.IWriter).Module.ModuleVersionId;
            bool reviewed = Release(game, entities, core);
            return "Game build: version=" + UnityEngine.Application.version + " platform=" + UnityEngine.Application.platform
                + " Game=" + game + " Entities=" + entities + " Core=" + core + " reviewed=" + reviewed
                + (reviewed ? "." : ". Not a build Curbside has reviewed: lined and invisible crosswalks and native visibility ownership stay off; other tools use their general paths.");
        }
    }
}
