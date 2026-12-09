using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MedianGrassReplacement.Systems
{
    // Installed game builds whose native contracts Curbside has audited. Each
    // row holds the module version IDs of Game.dll, Unity.Entities.dll and
    // Colossal.Core.dll from one release. A recompiled module gets a new ID.
    // Another store can ship the same game version as its own compilation
    // (the Microsoft Store edition, for one), so an unlisted module is
    // accepted when every type Curbside references in it has the reviewed
    // build's contract fingerprint (RuntimeContracts.Generated.cs): the same
    // fields, signatures and IL. Otherwise it keeps the general paths.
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

        private static bool Listed(int column, Guid id)
        {
            foreach (var build in Builds) if (build[column] == id) return true;
            return false;
        }

        private static bool Has(int column, Guid id) => Listed(column, id) || Matched(column, id);

        internal static bool Game(Guid id) => Has(0, id);
        internal static bool Entities(Guid id) => Has(1, id);
        internal static bool Core(Guid id) => Has(2, id);

        // Modules from the same reviewed release, or loaded modules whose
        // referenced types all match that release.
        internal static bool GameAndEntities(Guid game, Guid entities)
        {
            foreach (var build in Builds) if (build[0] == game && build[1] == entities) return true;
            return Matched(0, game) && Matched(1, entities);
        }

        internal static bool Release(Guid game, Guid entities, Guid core)
        {
            foreach (var build in Builds) if (build[0] == game && build[1] == entities && build[2] == core) return true;
            return Matched(0, game) && Matched(1, entities) && Matched(2, core);
        }

        private static Assembly[] Loaded => new[]
        {
            typeof(global::Game.Serialization.SerializerSystem).Assembly,
            typeof(Unity.Entities.EntityQuery).Assembly,
            typeof(Colossal.Serialization.Entities.IWriter).Assembly,
        };

        private static readonly string[] Names = { "Game", "Entities", "Core" };

        private sealed class Audit
        {
            internal readonly Guid[] Ids = new Guid[3];
            internal readonly int[] Differences = new int[3];
            internal readonly List<string> Examples = new List<string>();
            internal long Milliseconds;
            internal bool Accepts(int column, Guid id) => Ids[column] == id && Differences[column] == 0;
            internal string Summary(string reason)
            {
                var text = new System.Text.StringBuilder("Runtime contract check (" + reason + ") against " + RuntimeContracts.Build + ":");
                for (int i = 0; i < 3; i++) text.Append(' ').Append(Names[i]).Append(Differences[i] == 0 ? "=match" : "=" + Differences[i] + " differ");
                text.Append(" in ").Append(Milliseconds).Append(" ms.");
                if (Examples.Count != 0) text.Append(" Differing: ").Append(string.Join(", ", Examples)).Append('.');
                return text.ToString();
            }
        }

        private static readonly object AuditLock = new object();
        private static Audit audit;

        // An unlisted module ID: fingerprint the loaded modules once (a few
        // hundred milliseconds), on the first gate that asks.
        private static bool Matched(int column, Guid id)
        {
            var loaded = Loaded;
            Guid game = loaded[0].ManifestModule.ModuleVersionId, entities = loaded[1].ManifestModule.ModuleVersionId,
                core = loaded[2].ManifestModule.ModuleVersionId;
            foreach (var build in Builds)
                if (build[0] == game && build[1] == entities && build[2] == core)
                    return id == loaded[column].ManifestModule.ModuleVersionId; // A listed release: nothing to fingerprint.
            lock (AuditLock)
            {
                if (audit == null)
                {
                    audit = Run();
                    Mod.Log.Info(audit.Summary("unlisted build")
                        + (audit.Differences[0] + audit.Differences[1] + audit.Differences[2] == 0
                            ? " Native crosswalk, visibility and serializer paths enabled."
                            : " Differing modules keep the general paths."));
                }
                return audit.Accepts(column, id);
            }
        }

        private static Audit Run()
        {
            var watch = Stopwatch.StartNew();
            var result = new Audit();
            string[][] tables = { RuntimeContracts.Game, RuntimeContracts.Entities, RuntimeContracts.Core };
            var loaded = Loaded;
            for (int column = 0; column < 3; column++)
            {
                result.Ids[column] = loaded[column].ManifestModule.ModuleVersionId;
                var table = tables[column];
                for (int i = 0; i + 1 < table.Length; i += 2)
                {
                    string actual;
                    try
                    {
                        var type = loaded[column].GetType(table[i], false);
                        actual = type == null ? "missing" : RuntimeContractFingerprint.Hash(type);
                    }
                    catch (Exception error) { actual = error.GetType().Name; }
                    if (actual == table[i + 1]) continue;
                    result.Differences[column]++;
                    if (result.Examples.Count < 12) result.Examples.Add(table[i]);
                }
            }
            result.Milliseconds = watch.ElapsedMilliseconds;
            return result;
        }

        // On a listed release, check in the background that the in-game
        // fingerprint reproduces the recorded one, so the check that unlisted
        // builds rely on is itself confirmed on every reviewed install.
        internal static void StartSelfCheck()
        {
            var loaded = Loaded;
            if (loaded[0].ManifestModule.ModuleVersionId != new Guid(RuntimeContracts.GameModule)
                || loaded[1].ManifestModule.ModuleVersionId != new Guid(RuntimeContracts.EntitiesModule)
                || loaded[2].ManifestModule.ModuleVersionId != new Guid(RuntimeContracts.CoreModule)) return; // Only the recorded build.
            var context = SynchronizationContext.Current;
            if (context == null) return;
            Task.Run(() =>
            {
                string line;
                try { line = Run().Summary("reviewed build self-check"); }
                catch (Exception error) { line = "Runtime contract self-check failed: " + error.GetType().Name; }
                context.Post(_ => Mod.Log.Info(line), null);
            });
        }

        // One startup line, so a player's log says which build they run. The
        // same game version can ship as a different build (another store or a
        // hotfix); its module IDs then differ and the contract check decides.
        internal static string Describe()
        {
            Guid game = typeof(global::Game.Serialization.SerializerSystem).Module.ModuleVersionId;
            Guid entities = typeof(Unity.Entities.EntityQuery).Module.ModuleVersionId;
            Guid core = typeof(Colossal.Serialization.Entities.IWriter).Module.ModuleVersionId;
            bool listed = Listed(0, game) && Listed(1, entities) && Listed(2, core);
            return "Game build: version=" + UnityEngine.Application.version + " platform=" + UnityEngine.Application.platform
                + " Game=" + game + " Entities=" + entities + " Core=" + core + " reviewed=" + listed
                + (listed ? "." : ". Not a listed build: its referenced game types are compared with the reviewed build before native paths are used.");
        }
    }
}
