using System;
using System.Reflection;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    internal static class MarkingSerializationQuery
    {
        private static readonly FieldInfo QueryField = typeof(Game.Serialization.SerializerSystem)
            .GetField("m_Query", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static bool ExcludesDisabled(EntityQueryDesc[] descriptions)
            => Excludes(descriptions, EntityQueryOptions.IncludeDisabledEntities, ComponentType.ReadOnly<Disabled>().TypeIndex);

        // Held powerline pole definitions carry the Prefab tag.
        internal static bool ExcludesPrefabs(EntityQueryDesc[] descriptions)
            => Excludes(descriptions, EntityQueryOptions.IncludePrefab, ComponentType.ReadOnly<Prefab>().TypeIndex);

        private static bool Excludes(EntityQueryDesc[] descriptions, EntityQueryOptions include, TypeIndex tag)
        {
            if (descriptions == null || descriptions.Length == 0) return false;
            foreach (var query in descriptions)
            {
                if (query == null || (query.Options & include) != 0) return false;
                // Explicit inclusion can cause Unity to infer the include option.
                if (Names(query.All, tag) || Names(query.Any, tag) || Names(query.Present, tag)
                    || Names(query.Disabled, tag)) return false;
            }
            return true;
        }

        private static bool Names(ComponentType[] values, TypeIndex tag)
        {
            if (values != null)
                foreach (var value in values)
                    if (value.TypeIndex == tag) return true;
            return false;
        }

        // Held private parking definitions are Disabled while the prefab index
        // and references are built (ParkingSaveHold).
        private static readonly (Type Type, string Field)[] PrefabQueries =
        {
            (typeof(Game.Serialization.BeginPrefabSerializationSystem), "m_EnabledPrefabsQuery"),
            (typeof(Game.Serialization.BeginPrefabSerializationSystem), "m_LoadedPrefabsQuery"),
            (typeof(Game.Serialization.EndPrefabSerializationSystem), "m_LoadedPrefabsQuery"),
            (typeof(Game.Serialization.EndPrefabSerializationSystem), "m_ContentPrefabQuery"),
            (typeof(Game.Serialization.PrimaryPrefabReferencesSystem), "m_PrefabRefQuery"),
        };

        // Powerline hold: the serializer must skip Prefab-tagged pole definitions.
        internal static bool SupportsPrefabTags(World world)
        {
            try
            {
                var serializer = world?.GetExistingSystemManaged<Game.Serialization.SerializerSystem>();
                return serializer != null && QueryField != null && QueryField.FieldType == typeof(EntityQuery)
                    && ExcludesPrefabs(((EntityQuery)QueryField.GetValue(serializer)).GetEntityQueryDescs());
            }
            catch (Exception) { return false; }
        }

        // Parking hold: the prefab index and reference passes must skip Disabled definitions.
        internal static bool SupportsHeldDefinitions(World world)
        {
            try { return world != null && PrefabQueriesExclude(world); }
            catch (Exception) { return false; }
        }

        private static bool PrefabQueriesExclude(World world)
        {
            foreach (var entry in PrefabQueries)
            {
                var field = entry.Type.GetField(entry.Field, BindingFlags.Instance | BindingFlags.NonPublic);
                var system = world.GetExistingSystemManaged(entry.Type);
                if (field == null || field.FieldType != typeof(EntityQuery) || system == null) return false;
                var descriptions = ((EntityQuery)field.GetValue(system)).GetEntityQueryDescs();
                if (!ExcludesDisabled(descriptions)) return false;
            }
            return true;
        }

        // The hold leaves native markings that Curbside hides tagged Hidden
        // while the file is written. Only components marked serializable are
        // saved (ComponentSerializerLibrary), and Hidden is not.
        internal static bool HiddenNotSaved()
            => !typeof(Colossal.Serialization.Entities.ISerializable).IsAssignableFrom(typeof(Game.Tools.Hidden))
            && !typeof(Colossal.Serialization.Entities.IEmptySerializable).IsAssignableFrom(typeof(Game.Tools.Hidden));

        // Save-start event only, before any exclusion or native GPU-frame wait.
        internal static bool Supports(World world)
        {
            try
            {
                var serializer = world?.GetExistingSystemManaged<Game.Serialization.SerializerSystem>();
                return serializer != null && serializer.Enabled && QueryField != null && QueryField.FieldType == typeof(EntityQuery)
                    && ExcludesDisabled(((EntityQuery)QueryField.GetValue(serializer)).GetEntityQueryDescs())
                    && HiddenNotSaved();
            }
            catch (Exception) { return false; }
        }
    }
}
