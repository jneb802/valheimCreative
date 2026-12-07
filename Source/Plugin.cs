using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using ValheimCreative.Configuration;
using ValheimCreative.Features.Creative;

namespace ValheimCreative
{
    [BepInPlugin(ModGuid, ModName, ModVersion)]
    public class ValheimCreativePlugin : BaseUnityPlugin
    {
        internal const string ModGuid = "warpalicious.valheimCreative";
        internal const string ModName = "valheimCreative";
        internal const string ModVersion = "0.2.34";

        private readonly Harmony _harmony = new(ModGuid);

        internal static readonly ManualLogSource ModLogger = BepInEx.Logging.Logger.CreateLogSource(ModName);

        public void Awake()
        {
            ModConfig.Bind(Config);
            CreativeEnvironmentPolicy.Initialize();
            CreativeCommandZoneGuard.Initialize();
            CreativeInventoryGate.RegisterRoutedRpcHandler();
            CreativeSiegePortalRpc.RegisterRoutedRpcHandler();
            CreativeBuildAnimationRpc.RegisterRoutedRpcHandler();
            CreativeConsoleCommands.Register();

            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            ModLogger.LogInfo($"{ModName} {ModVersion} loaded.");
        }

        private void Update()
        {
            CreativeInventoryGate.Update();
            CreativeSiegePortalRpc.RegisterRoutedRpcHandler();
            CreativeBuildAnimationRpc.RegisterRoutedRpcHandler();
            if (ModConfig.EnableCreativeEnvironmentHotReload.Value &&
                CreativeEnvironmentPolicy.Update())
            {
                CreativeSessionManager.RefreshCreativeEnvironmentPolicy();
            }

            CreativeSessionManager.Update();
            CreativeBuildAnimator.Update();
            CreativeCommandZoneGuard.Update();
        }

        private void OnDestroy()
        {
            _harmony.UnpatchSelf();
            Config.Save();
        }

        [HarmonyPatch(typeof(ZNet), "Awake")]
        private static class WorldStarted
        {
            private static void Postfix(ZNet __instance)
            {
                if (!__instance.IsServer() || __instance.GetWorld() == null) return;
                CreativeSessionManager.Load();
                CreativeSiegeService.Load();
            }
        }

        [HarmonyPatch(typeof(ZNet), "OnDestroy")]
        private static class WorldStopped
        {
            private static void Prefix(ZNet __instance)
            {
                if (!__instance.IsServer() || __instance.GetWorld() == null) return;
                CreativeSessionManager.Save();
                CreativeSiegeService.Save();
                CreativeSessionManager.ClearWorld();
            }
        }
    }
}
