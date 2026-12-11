using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    // World generators for terrain sources from another world seed (an earlier season's world).
    // The generator constructor uses UnityEngine.Random, so Ensure runs on the main thread.
    // Heightmap builder threads only read through TryGet.
    internal static class CreativeSourceWorlds
    {
        private static readonly ConstructorInfo? Constructor = typeof(WorldGenerator).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            new[] { typeof(World) },
            null);

        private static readonly object Lock = new();
        private static readonly Dictionary<long, WorldGenerator> Generators = new();

        internal static bool IsForeign(int seed)
        {
            return seed != 0 && WorldGenerator.instance != null && seed != WorldGenerator.instance.GetSeed();
        }

        internal static WorldGenerator? Ensure(int seed, string seedName, int worldGenVersion)
        {
            if (!IsForeign(seed))
            {
                return WorldGenerator.instance;
            }

            long key = Key(seed, worldGenVersion);
            lock (Lock)
            {
                if (Generators.TryGetValue(key, out WorldGenerator existing))
                {
                    return existing;
                }
            }

            if (Constructor == null)
            {
                throw new MissingMethodException("WorldGenerator(World) constructor not found.");
            }

            World world = new($"valheimCreative source {seedName}", seedName)
            {
                m_seed = seed,
                m_worldGenVersion = worldGenVersion,
                m_menu = false
            };
            float started = Time.realtimeSinceStartup;
            WorldGenerator generator = (WorldGenerator)Constructor.Invoke(new object[] { world });
            lock (Lock)
            {
                Generators[key] = generator;
            }

            Debug.Log($"[valheimCreative] Created source world generator for seed {seedName} ({seed}), version {worldGenVersion}, in {(Time.realtimeSinceStartup - started) * 1000f:0} ms.");
            return generator;
        }

        internal static WorldGenerator? TryGet(int seed, int worldGenVersion)
        {
            if (!IsForeign(seed))
            {
                return WorldGenerator.instance;
            }

            lock (Lock)
            {
                return Generators.TryGetValue(Key(seed, worldGenVersion), out WorldGenerator generator) ? generator : null;
            }
        }

        internal static void Clear()
        {
            lock (Lock)
            {
                Generators.Clear();
            }
        }

        private static long Key(int seed, int worldGenVersion)
        {
            return ((long)seed << 8) ^ worldGenVersion;
        }
    }
}
