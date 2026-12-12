using HarmonyLib;
using UnityEngine;

namespace ValheimCreative.Client
{
    // Sea water for an earlier season's area (valheimCreative#45). Creative zones are past the world edge
    // (10,500 m) and inside the Ashlands ring, so vanilla gives their sea the wrong state:
    // - the water is 100 m lower (WaterVolume.GetWaterSurface, and _WaterEdge in the water shader);
    // - the water is Ashlands water: red in the shader and hot (GetAshlandsOceanGradient).
    // In the terrain patch of a season area the sea gets the state of the source world position instead.
    internal static class CreativeSeasonWater
    {
        private const float VanillaWaterEdge = 10500f;
        private const float EdgeDrop = 100f;
        private const float Far = 1000000f;
        private static readonly int WaterEdgeId = Shader.PropertyToID("_WaterEdge");

        // The water shader has the Ashlands ring as fixed numbers and blends each colour to its Ashlands colour there.
        // Giving the Ashlands colours the normal values turns the red off. Pairs: normal colour, Ashlands colour.
        private static readonly (int Normal, int Ashlands)[] ColourPairs =
        {
            (Shader.PropertyToID("_ColorTop"), Shader.PropertyToID("_AshlandsColorTop")),
            (Shader.PropertyToID("_ColorBottom"), Shader.PropertyToID("_AshlandsColorBottom")),
            (Shader.PropertyToID("_ColorBottomShallow"), Shader.PropertyToID("_AshlandsColorBottomShallow")),
            (Shader.PropertyToID("_SurfaceColor"), Shader.PropertyToID("_AshlandsSurfaceColor")),
            (Shader.PropertyToID("_FoamColor"), Shader.PropertyToID("_AshlandsFoamColor"))
        };
        private static readonly MaterialPropertyBlock Block = new();

        internal static void RefreshAll()
        {
            foreach (WaterVolume volume in WaterVolume.Instances)
            {
                Apply(volume);
            }
        }

        private static void Apply(WaterVolume volume)
        {
            MeshRenderer surface = volume.m_waterSurface;
            if (surface == null || volume.m_forceDepth >= 0f)
            {
                return;
            }

            Vector3 position = volume.transform.position;
            bool season = CreativeBiomeOverride.TryMapSeasonWater(position.x, position.z, out Vector2 source);
            surface.GetPropertyBlock(Block);
            if (!season && !Block.HasFloat(WaterEdgeId))
            {
                return;
            }

            Material material = surface.sharedMaterial;
            Block.SetFloat(WaterEdgeId, season ? Far : material.GetFloat(WaterEdgeId));

            // Each zone's sea is all Ashlands water or none, as the source world has it at the zone centre.
            bool ashlands = !season || WorldGenerator.GetAshlandsOceanGradient(source.x, source.y) > 0f;
            foreach ((int normal, int ashlandsColour) in ColourPairs)
            {
                Block.SetColor(ashlandsColour, material.GetColor(ashlands ? ashlandsColour : normal));
            }

            surface.SetPropertyBlock(Block);
        }

        [HarmonyPatch(typeof(WaterVolume), "Start")]
        private static class WaterVolumeStartPatch
        {
            private static void Postfix(WaterVolume __instance) => Apply(__instance);
        }

        [HarmonyPatch(typeof(WaterVolume), nameof(WaterVolume.GetWaterSurface))]
        private static class WaterVolumeGetWaterSurfacePatch
        {
            private static void Postfix(WaterVolume __instance, Vector3 point, ref float __result)
            {
                if (__instance.m_forceDepth < 0f &&
                    Utils.LengthXZ(point) > VanillaWaterEdge &&
                    CreativeBiomeOverride.ContainsSeasonWater(point))
                {
                    __result += EdgeDrop;
                }
            }
        }

        // Heat damage to swimmers and ships. The Vector2 and Vector3 overloads are patched too, because the JIT
        // can inline their call to the float overload.
        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetAshlandsOceanGradient), typeof(float), typeof(float))]
        private static class AshlandsOceanGradientPatch
        {
            private static bool Prefix(float x, float y, ref float __result) => MapAshlandsGradient(x, y, ref __result);
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetAshlandsOceanGradient), typeof(Vector2))]
        private static class AshlandsOceanGradientVector2Patch
        {
            private static bool Prefix(Vector2 pos, ref float __result) => MapAshlandsGradient(pos.x, pos.y, ref __result);
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetAshlandsOceanGradient), typeof(Vector3))]
        private static class AshlandsOceanGradientVector3Patch
        {
            private static bool Prefix(Vector3 pos, ref float __result) => MapAshlandsGradient(pos.x, pos.z, ref __result);
        }

        private static bool MapAshlandsGradient(float x, float z, ref float result)
        {
            if (!CreativeBiomeOverride.TryMapSeasonWater(x, z, out Vector2 source))
            {
                return true;
            }

            result = WorldGenerator.GetAshlandsOceanGradient(source.x, source.y);
            return false;
        }

        // Waves fade out in the Deep North. A season area gets the waves of its source position.
        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.DeepNorthWaveFade))]
        private static class DeepNorthWaveFadePatch
        {
            private static bool Prefix(float wx, float wy, ref double __result)
            {
                if (!CreativeBiomeOverride.TryMapSeasonWater(wx, wy, out Vector2 source))
                {
                    return true;
                }

                __result = WorldGenerator.DeepNorthWaveFade(source.x, source.y);
                return false;
            }
        }

        // Past the world edge vanilla turns the wind to full strength away from the world centre, which makes the
        // highest waves. In a season area the wind follows the weather, as in the source world.
        [HarmonyPatch(typeof(EnvMan), "UpdateWind")]
        private static class EnvManUpdateWindPatch
        {
            private static void Prefix(EnvMan __instance, out float __state)
            {
                __state = __instance.m_edgeOfWorldWidth;
                if (Player.m_localPlayer != null &&
                    CreativeBiomeOverride.ContainsSeasonWater(Player.m_localPlayer.transform.position))
                {
                    __instance.m_edgeOfWorldWidth = -Far;
                }
            }

            private static void Postfix(EnvMan __instance, float __state) => __instance.m_edgeOfWorldWidth = __state;
        }

        // Past the world edge vanilla pushes a ship away from the world centre.
        [HarmonyPatch(typeof(Ship), "ApplyEdgeForce")]
        private static class ShipApplyEdgeForcePatch
        {
            private static bool Prefix(Ship __instance) =>
                !CreativeBiomeOverride.ContainsSeasonWater(__instance.transform.position);
        }
    }
}
