using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    internal sealed class CreativeTerrainSource
    {
        internal CreativeTerrainSource(
            Vector3 center,
            Heightmap.Biome biome,
            int worldSeed,
            string worldSeedName,
            int worldGenVersion = 0)
        {
            Center = center;
            Biome = biome;
            WorldSeed = worldSeed;
            WorldSeedName = worldSeedName;
            WorldGenVersion = worldGenVersion;
        }

        internal Vector3 Center { get; }
        internal Heightmap.Biome Biome { get; }
        internal int WorldSeed { get; }
        internal string WorldSeedName { get; }

        // World generator version of the source world. Used only when WorldSeed is another world's seed.
        internal int WorldGenVersion { get; }

        internal WorldGenerator? Generator => CreativeSourceWorlds.TryGet(WorldSeed, WorldGenVersion);
    }
}
