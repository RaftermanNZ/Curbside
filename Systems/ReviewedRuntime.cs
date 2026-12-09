using System;

namespace MedianGrassReplacement.Systems
{
    // Game releases whose native contracts Curbside has audited. Each row holds
    // the game version and the module version IDs of Game.dll,
    // Unity.Entities.dll and Colossal.Core.dll from the audited install.
    //
    // A store can ship the same game version as its own compilation (the
    // Microsoft Store edition of 1.7.0f1 has other module IDs than Steam's).
    // Editions of one version are functionally the same game, so a reviewed
    // version is accepted with any module IDs, saves included. The features
    // keep their own runtime checks: crosswalk hooks and visibility ownership
    // verify the members and query shape they use, and the save hold verifies
    // at every save that the native serializer still skips Disabled entities.
    // An unreviewed game version (a later patch) keeps the general paths
    // everywhere until it is audited and added here.
    internal static class ReviewedRuntime
    {
        private sealed class Build
        {
            internal readonly string Version;
            internal readonly Guid[] Modules;
            internal Build(string version, string game, string entities, string core)
            { Version = version; Modules = new[] { new Guid(game), new Guid(entities), new Guid(core) }; }
        }

        private static readonly Build[] Builds =
        {
            // 1.6.4f1: reviewed for 0.6.5 through 0.6.7; still accepted.
            new Build("1.6.4f1", "46198354-d4f9-4d23-bf32-7e3c085d8b92", "bfb47e8c-9b6e-4acf-8c6d-c80a7bff1c41", "4e1271d0-ee7e-4fff-afd8-c460d5ad5c2d"),
            // 1.7.0f1: Game.dll diffed against 1.6.4f1 for every referenced type;
            // Unity.Entities is still the Entities 1.3.10 public surface; native
            // serializer, lane-visibility and tool-course contracts unchanged.
            new Build("1.7.0f1", "a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d", "448ca7c5-2c89-4230-9733-5ec411e01f75", "1219256e-74b8-46e2-a180-57dfc62132b3"),
        };

        private static readonly Guid[] LoadedModules =
        {
            typeof(global::Game.Serialization.SerializerSystem).Module.ModuleVersionId,
            typeof(Unity.Entities.EntityQuery).Module.ModuleVersionId,
            typeof(Colossal.Serialization.Entities.IWriter).Module.ModuleVersionId,
        };

        // The game's own version (the "Game version:" line of Player.log), not
        // the store package version.
        private static readonly string RunningVersion = ReadVersion();
        private static string ReadVersion()
        {
            try { return global::Game.Version.current.shortVersion; }
            catch (Exception) { return null; }
        }

        private static readonly bool VersionReviewed = IsReviewedVersion(RunningVersion);
        private static bool IsReviewedVersion(string version)
        {
            if (string.IsNullOrEmpty(version)) return false;
            foreach (var build in Builds) if (build.Version == version) return true;
            return false;
        }

        // A module of the running game, accepted because its version is reviewed.
        private static bool Running(int column, Guid id) => VersionReviewed && id == LoadedModules[column];

        private static bool Listed(int column, Guid id)
        {
            foreach (var build in Builds) if (build.Modules[column] == id) return true;
            return false;
        }

        internal static bool Game(Guid id) => Listed(0, id) || Running(0, id);
        internal static bool Entities(Guid id) => Listed(1, id) || Running(1, id);
        internal static bool Core(Guid id) => Listed(2, id) || Running(2, id);

        // Modules from the same reviewed release, or the running game's modules
        // when its version is reviewed.
        internal static bool GameAndEntities(Guid game, Guid entities)
        {
            foreach (var build in Builds) if (build.Modules[0] == game && build.Modules[1] == entities) return true;
            return Running(0, game) && Running(1, entities);
        }

        internal static bool Release(Guid game, Guid entities, Guid core)
            => Exact(game, entities, core) || (Running(0, game) && Running(1, entities) && Running(2, core));

        private static bool Exact(Guid game, Guid entities, Guid core)
        {
            foreach (var build in Builds)
                if (build.Modules[0] == game && build.Modules[1] == entities && build.Modules[2] == core) return true;
            return false;
        }

        // One startup line, so a player's log says which build they run.
        internal static string Describe()
        {
            Guid game = LoadedModules[0], entities = LoadedModules[1], core = LoadedModules[2];
            bool exact = Exact(game, entities, core);
            string full;
            try { full = global::Game.Version.current.fullVersion; } catch (Exception) { full = RunningVersion ?? "unknown"; }
            return "Game build: " + full + " platform=" + UnityEngine.Application.platform
                + " Game=" + game + " Entities=" + entities + " Core=" + core + " reviewed="
                + (exact ? "exact." : VersionReviewed
                    ? "version (another compilation of a reviewed version): native paths enabled."
                    : "no. Not a game version Curbside has reviewed: lined and invisible crosswalks and native visibility ownership stay off; other tools use their general paths.");
        }
    }
}
