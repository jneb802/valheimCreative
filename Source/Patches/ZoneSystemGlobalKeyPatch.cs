using HarmonyLib;
using ValheimCreative.Configuration;
using ValheimCreative.Features.Creative;

namespace ValheimCreative.Patches
{
    [HarmonyPatch(typeof(ZoneSystem), nameof(ZoneSystem.GetGlobalKey), typeof(GlobalKeys))]
    internal static class LocalCreativeKeyPatch
    {
        private static void Postfix(GlobalKeys key, ref bool __result)
        {
            if (__result || !ZNet.IsSinglePlayer || Player.m_localPlayer == null) return;
            if (key != GlobalKeys.NoBuildCost &&
                !(key == GlobalKeys.NoWorkbench && ModConfig.IncludeNoWorkbench.Value) &&
                !(key == GlobalKeys.NoCraftCost && ModConfig.IncludeNoCraftCost.Value)) return;
            __result = CreativeSessionManager.GetSession(Player.m_localPlayer.GetPlayerID())?.GrantCreativeKeys == true;
        }
    }

    [HarmonyPatch(typeof(ZoneSystem), "RPC_SetGlobalKey")]
    internal static class ZoneSystemSetGlobalKeyPatch
    {
        private static void Postfix()
        {
            CreativeSessionManager.ResendCreativeKeysToActivePeers();
        }
    }

    [HarmonyPatch(typeof(ZoneSystem), "RPC_RemoveGlobalKey")]
    internal static class ZoneSystemRemoveGlobalKeyPatch
    {
        private static void Postfix()
        {
            CreativeSessionManager.ResendCreativeKeysToActivePeers();
        }
    }

    [HarmonyPatch(typeof(ZoneSystem), "SetStartingGlobalKeys")]
    internal static class ZoneSystemSetStartingGlobalKeysPatch
    {
        private static void Postfix()
        {
            CreativeSessionManager.ResendCreativeKeysToActivePeers();
        }
    }
}

