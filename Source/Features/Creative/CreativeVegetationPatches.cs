using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    internal static class CreativeVegetationPatches
    {
        [HarmonyPatch]
        private static class ZoneSystemPlaceVegetationPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(ZoneSystem), "PlaceVegetation");
            }

            private static void Prefix(
                ZoneSystem __instance,
                Vector3 zoneCenterPos,
                ref PlacementPatchState? __state)
            {
                __state = null;
                if (!CreativeVegetationService.TryCreatePlacementContext(zoneCenterPos, out CreativeVegetationPlacementContext? context) ||
                    context == null)
                {
                    return;
                }

                __state = new PlacementPatchState(__instance.m_vegetation, context);
                __instance.m_vegetation = context.Preset != null
                    ? new List<ZoneSystem.ZoneVegetation>(context.Preset.CreatePlacementEntries())
                    : new List<ZoneSystem.ZoneVegetation>();
            }

            private static void Postfix(ZoneSystem __instance, PlacementPatchState? __state)
            {
                if (__state == null)
                {
                    return;
                }

                __instance.m_vegetation = __state.OriginalVegetation;
                CreativeVegetationService.FinishPlacement(__state.Context);
            }
        }

        private sealed class PlacementPatchState
        {
            internal PlacementPatchState(
                List<ZoneSystem.ZoneVegetation> originalVegetation,
                CreativeVegetationPlacementContext context)
            {
                OriginalVegetation = originalVegetation;
                Context = context;
            }

            internal List<ZoneSystem.ZoneVegetation> OriginalVegetation { get; }
            internal CreativeVegetationPlacementContext Context { get; }
        }

    }
}
