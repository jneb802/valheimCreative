using HarmonyLib;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    internal static class CreativeBiomeSectorPatches
    {
        private static void Map(ref float x, ref float z)
        {
#if CREATIVE_CLIENT
            if (!Client.CreativeBiomeOverride.TryMapSector(x, z, out Vector2 source)) return;
#else
            if (!ZNet.IsSinglePlayer || !CreativeVegetationService.TryMapToTerrainSource(x, z, out Vector2 source)) return;
#endif
            x = source.x;
            z = source.y;
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeSector), typeof(Vector3), typeof(bool))]
        private static class WorldPoint
        {
            private static void Prefix(ref Vector3 __0) => Map(ref __0.x, ref __0.z);
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeSector), typeof(float), typeof(float), typeof(bool))]
        private static class WorldCoordinates
        {
            private static void Prefix(ref float __0, ref float __1) => Map(ref __0, ref __1);
        }
    }
}
