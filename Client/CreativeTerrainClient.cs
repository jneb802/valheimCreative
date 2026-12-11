using System.Reflection;
using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace ValheimCreative.Client
{
    [BepInPlugin("warpalicious.valheimCreativeClient", "Valheim Creative Client", "0.2.34")]
    public sealed class CreativeTerrainClient : BaseUnityPlugin
    {
        private readonly Harmony _harmony = new("warpalicious.valheimCreativeClient");
        internal static ManualLogSource Log { get; private set; } = null!;

        private void Awake()
        {
            Log = Logger;
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            CreativeExplosion.Register();
        }

        // Every plugin has loaded by the first Start, so cameraTools can be found then.
        private void Start() => CreativeExplosion.RegisterReplayBuilder();

        private void OnDestroy()
        {
            _harmony.UnpatchSelf();
            CreativeBiomeOverride.ClearAll();
        }

        [HarmonyPatch(typeof(ZNet), "Awake")]
        private static class NetworkStarted
        {
            private static void Postfix(ZNet __instance)
            {
                if (!__instance.IsServer() || (ZNet.IsSinglePlayer && !__instance.IsDedicated()))
                {
                    ZRoutedRpc.instance.Register<ZPackage>("DiscordTools_CreativeBiomeOverride", CreativeBiomeOverride.OnOverride);
                }
            }
        }

        [HarmonyPatch(typeof(Chat), nameof(Chat.SendText))]
        private static class CreativeCommandChat
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(Talker.Type type, string text)
            {
                if (type != Talker.Type.Normal || Player.m_localPlayer == null ||
                    ZNet.instance == null || ZNet.instance.IsServer())
                {
                    return true;
                }

                string command = text.Trim();
                if (!command.Equals("!creative", StringComparison.OrdinalIgnoreCase) &&
                    !command.StartsWith("!creative ", StringComparison.OrdinalIgnoreCase) &&
                    !command.Equals("!return", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                ZNetPeer server = ZNet.instance.GetServerPeer();
                ZNetView character = Player.m_localPlayer.GetComponent<ZNetView>();
                if (server == null || character == null || !character.IsValid())
                {
                    return true;
                }

                // Normal chat can have only the local player as a recipient when playing alone.
                // Send the player's command to the dedicated server using the same Say handler.
                long localPeer = ZNet.instance.LocalPlayerCharacterID.UserID;
                Chat.CheckPermissionsAndSendChatMessageRPCsAsync((recipient, filterText) =>
                {
                    if (recipient == localPeer || recipient == ZRoutedRpc.Everybody)
                    {
                        Chat.GetChatMessageData(command, filterText, out UserInfo user, out string message);
                        character.InvokeRPC(server.m_uid, "Say", (int)type, user, message);
                    }
                });
                return false;
            }
        }

        [HarmonyPatch(typeof(ZNet), "OnDestroy")]
        private static class NetworkStopped
        {
            private static void Postfix()
            {
                CreativeBiomeOverride.ClearAll();
                Features.Creative.CreativeSourceWorlds.Clear();
            }
        }

        // A creative zone is a build sandbox: a blueprint made where structural support was off
        // must stand as it was made. Support is checked by the piece owner, so the client patches it.
        [HarmonyPatch(typeof(WearNTear), "HaveSupport")]
        private static class CreativeZoneSupport
        {
            private static bool Prefix(WearNTear __instance, ref bool __result)
            {
                if (!CreativeBiomeOverride.ContainsZone(__instance.transform.position))
                {
                    return true;
                }

                __result = true;
                return false;
            }
        }

        [HarmonyPatch(typeof(Player), "EdgeOfWorldKill")]
        private static class CreativeTerrainBoundary
        {
            private static bool Prefix(Player __instance) =>
                !CreativeBiomeOverride.ContainsTerrainOverride(__instance.transform.position);
        }
    }
}
