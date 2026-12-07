using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using ValheimCreative.Configuration;

namespace ValheimCreative.Features.Creative
{
    [HarmonyPatch(typeof(Chat), nameof(Chat.SendText))]
    internal static class CreativeChatCommands
    {
        private static readonly int SayHash = "Say".GetStableHashCode();
        private const float DefaultCommandDedupeSeconds = 1f;
        private const float SlowCommandDedupeSeconds = 30f;
        private static readonly Dictionary<string, float> RecentCommandExpirations = new();

        private static bool Prefix(Chat __instance, Talker.Type type, string text)
        {
            if (!ModConfig.EnableCreativeCommands.Value || type != Talker.Type.Normal ||
                ZNet.instance == null || !ZNet.IsSinglePlayer || Player.m_localPlayer == null ||
                !TryParseCommand(text, out CreativeCommand command, out string argument))
            {
                return true;
            }

            Player player = Player.m_localPlayer;
            if (player.m_nview == null || !player.m_nview.IsValid())
            {
                ReplyLocal(__instance, "Your character is still loading.");
                return false;
            }

            if ((command == CreativeCommand.Enter || command == CreativeCommand.Join) &&
                !BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("warpalicious.valheimCreativeClient"))
            {
                ReplyLocal(__instance, "Install the Creative terrain client before entering an off-map zone.");
                return false;
            }

            if ((command == CreativeCommand.Enter || command == CreativeCommand.Return || command == CreativeCommand.Join) &&
                (player.IsTeleporting() || player.m_teleportCooldown < 2f))
            {
                ReplyLocal(__instance, "Wait a moment before teleporting.");
                return false;
            }

            if (CreativeInventoryGate.RequiresEmptyInventory(command) &&
                !CreativeInventoryGate.CheckLocalInventory(player, out string message))
            {
                ReplyLocal(__instance, message);
                return false;
            }

            foreach (string line in ExecuteCommand(ZNet.GetUID(), player.m_nview.GetZDO(), player.GetPlayerName(), command, argument))
            {
                ReplyLocal(__instance, line);
            }
            return false;
        }

        internal static bool TryConsumeRoutedSay(ZRoutedRpc.RoutedRPCData rpcData)
        {
            if (!ModConfig.EnableCreativeCommands.Value || ZNet.instance == null || !ZNet.instance.IsServer())
            {
                return false;
            }

            if (rpcData.m_methodHash != SayHash || rpcData.m_targetZDO.IsNone())
            {
                return false;
            }

            try
            {
                rpcData.m_parameters.SetPos(0);
                rpcData.m_parameters.ReadInt();
                UserInfo userInfo = new();
                userInfo.Deserialize(ref rpcData.m_parameters);
                string text = rpcData.m_parameters.ReadString();

                if (!TryParseCommand(text, out CreativeCommand command, out string commandArgument))
                {
                    return false;
                }

                if (IsDuplicateCommand(rpcData, text, command))
                {
                    return true;
                }

                ZDO? playerZdo = CreativeSessionManager.FindPlayerZdo(rpcData.m_targetZDO);
                if (playerZdo == null)
                {
                    ValheimCreativePlugin.ModLogger.LogWarning(
                        $"Creative command {command} from peer {rpcData.m_senderPeerID} user {userInfo.Name} failed: player was not found. " +
                        CreativeSessionManager.DescribePlayerLookup(rpcData.m_targetZDO));
                    SendPrivateLine(rpcData.m_senderPeerID, Vector3.zero, userInfo, "Creative command failed: player was not found.");
                    return true;
                }

                if (!IsSenderCharacter(rpcData, playerZdo))
                {
                    ValheimCreativePlugin.ModLogger.LogWarning(
                        $"Creative command {command} from peer {rpcData.m_senderPeerID} user {userInfo.Name} failed: target ZDO is not owned by sender. " +
                        CreativeSessionManager.DescribePlayerLookup(rpcData.m_targetZDO));
                    SendPrivateLine(rpcData.m_senderPeerID, Vector3.zero, userInfo, "Creative command failed: player ownership mismatch.");
                    return true;
                }

                Vector3 position = playerZdo.GetPosition() + Vector3.up * 1.8f;
                if (RequiresAdmin(command) && !IsSenderAdmin(rpcData.m_senderPeerID))
                {
                    ValheimCreativePlugin.ModLogger.LogWarning(
                        $"Creative command {command} from peer {rpcData.m_senderPeerID} user {userInfo.Name} failed: sender is not admin.");
                    SendPrivateLine(rpcData.m_senderPeerID, position, userInfo, "Only server admins can use this creative command.");
                    return true;
                }

                IEnumerable<string> response;
                if (CreativeInventoryGate.RequiresEmptyInventory(command))
                {
                    response = new[]
                    {
                        CreativeInventoryGate.Begin(
                            command,
                            rpcData.m_senderPeerID,
                            playerZdo,
                            userInfo.Name,
                            commandArgument,
                            userInfo,
                            position)
                    };
                }
                else
                {
                    response = ExecuteCommand(rpcData.m_senderPeerID, playerZdo, userInfo.Name, command, commandArgument);
                }

                foreach (string line in response)
                {
                    SendPrivateLine(rpcData.m_senderPeerID, position, userInfo, line);
                }

                return true;
            }
            catch (Exception ex)
            {
                ValheimCreativePlugin.ModLogger.LogWarning($"Failed to handle creative chat command: {ex}");
                return false;
            }
            finally
            {
                rpcData.m_parameters.SetPos(0);
            }
        }

        private static bool IsDuplicateCommand(ZRoutedRpc.RoutedRPCData rpcData, string text, CreativeCommand command)
        {
            float now = Time.realtimeSinceStartup;
            List<string> expired = new();
            foreach (KeyValuePair<string, float> recent in RecentCommandExpirations)
            {
                if (now > recent.Value)
                {
                    expired.Add(recent.Key);
                }
            }

            foreach (string keyToRemove in expired)
            {
                RecentCommandExpirations.Remove(keyToRemove);
            }

            string key = $"{rpcData.m_senderPeerID}:{rpcData.m_targetZDO.UserID}:{rpcData.m_targetZDO.ID}:{text.Trim().ToLowerInvariant()}";
            if (RecentCommandExpirations.TryGetValue(key, out float expiresAt) && now <= expiresAt)
            {
                return true;
            }

            RecentCommandExpirations[key] = now + GetDedupeSeconds(command);
            return false;
        }

        private static float GetDedupeSeconds(CreativeCommand command)
        {
            return command == CreativeCommand.Reset ||
                   command == CreativeCommand.Load ||
                   command == CreativeCommand.Build ||
                   command == CreativeCommand.Save ||
                   command == CreativeCommand.Poi
                ? SlowCommandDedupeSeconds
                : DefaultCommandDedupeSeconds;
        }

        private static bool RequiresAdmin(CreativeCommand command)
        {
            return command == CreativeCommand.Size ||
                   command == CreativeCommand.Offset ||
                   command == CreativeCommand.Poi;
        }

        private static bool IsSenderAdmin(long peerId)
        {
            if (ZNet.instance == null)
            {
                return false;
            }

            ZNetPeer peer = ZNet.instance.GetPeer(peerId);
            if (peer == null)
            {
                return false;
            }

            string hostName = peer.m_socket?.GetHostName() ?? string.Empty;
            return ZNet.instance.IsAdmin(hostName);
        }

        internal static IEnumerable<string> ExecuteCommand(
            long peerId,
            ZDO playerZdo,
            string fallbackName,
            CreativeCommand command,
            string commandArgument)
        {
            return command switch
            {
                CreativeCommand.Enter => CreativeSessionManager.EnterCreative(peerId, playerZdo, fallbackName),
                CreativeCommand.Return => CreativeSessionManager.ReturnFromCreative(peerId, playerZdo),
                CreativeCommand.Status => CreativeSessionManager.GetStatus(playerZdo),
                CreativeCommand.Invite => CreativeSessionManager.GetInvite(playerZdo),
                CreativeCommand.Join => CreativeSessionManager.JoinCreative(peerId, playerZdo, commandArgument, fallbackName),
                CreativeCommand.Tools => CreativeSessionManager.SpawnTools(playerZdo),
                CreativeCommand.Reset => CreativeSessionManager.ResetCreativeZone(playerZdo),
                CreativeCommand.Biome => CreativeSessionManager.SetCreativeBiome(playerZdo, commandArgument),
                CreativeCommand.Terrain => CreativeSessionManager.SetCreativeTerrain(playerZdo, commandArgument),
                CreativeCommand.Poi => CreativeSessionManager.SetCreativePoi(playerZdo, commandArgument),
                CreativeCommand.Size => CreativeSessionManager.GetOrSetCurrentCreativeZoneRadius(playerZdo, commandArgument),
                CreativeCommand.Offset => CreativeSessionManager.GetOrSetBlueprintLoadOffset(playerZdo, commandArgument),
                CreativeCommand.Load => CreativeSessionManager.LoadBlueprint(playerZdo, commandArgument),
                CreativeCommand.Build => CreativeSessionManager.BuildBlueprint(playerZdo, commandArgument),
                CreativeCommand.Cost => CreativeBlueprintCost.Report(commandArgument),
                CreativeCommand.Save => CreativeSessionManager.SaveBlueprint(playerZdo, commandArgument),
                _ => Array.Empty<string>()
            };
        }

        private static bool TryParseCommand(string text, out CreativeCommand command, out string commandArgument)
        {
            command = CreativeCommand.None;
            commandArgument = string.Empty;
            string trimmed = text.Trim();
            string creative = ModConfig.CreativeCommand.Value.Trim();
            string ret = ModConfig.ReturnCommand.Value.Trim();

            if (trimmed.Equals(creative, StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Enter;
                return true;
            }

            if (trimmed.Equals(ret, StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Return;
                return true;
            }

            if (trimmed.Equals(creative + " status", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Status;
                return true;
            }

            if (trimmed.Equals(creative + " invite", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Invite;
                return true;
            }

            if (trimmed.Equals(creative + " tools", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Tools;
                return true;
            }

            if (trimmed.Equals(creative + " reset", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Reset;
                return true;
            }

            if (trimmed.Equals(creative + " biome", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Biome;
                return true;
            }

            if (trimmed.Equals(creative + " terrain", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Terrain;
                return true;
            }

            if (trimmed.Equals(creative + " poi", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Poi;
                return true;
            }

            if (trimmed.Equals(creative + " size", StringComparison.OrdinalIgnoreCase))
            {
                command = CreativeCommand.Size;
                return true;
            }

            string biomePrefix = creative + " biome ";
            if (trimmed.StartsWith(biomePrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(biomePrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Biome;
                return true;
            }

            string terrainPrefix = creative + " terrain ";
            if (trimmed.StartsWith(terrainPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(terrainPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Terrain;
                return true;
            }

            string poiPrefix = creative + " poi ";
            if (trimmed.StartsWith(poiPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(poiPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Poi;
                return true;
            }

            string sizePrefix = creative + " size ";
            if (trimmed.StartsWith(sizePrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(sizePrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Size;
                return true;
            }

            string offsetPrefix = creative + " offset ";
            if (trimmed.StartsWith(offsetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(offsetPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Offset;
                return true;
            }

            string loadPrefix = creative + " load ";
            if (trimmed.StartsWith(loadPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(loadPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Load;
                return true;
            }

            string buildPrefix = creative + " build ";
            if (trimmed.StartsWith(buildPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(buildPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Build;
                return true;
            }

            string costPrefix = creative + " cost ";
            if (trimmed.StartsWith(costPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(costPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Cost;
                return true;
            }

            string savePrefix = creative + " save ";
            if (trimmed.StartsWith(savePrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(savePrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Save;
                return true;
            }

            string joinPrefix = creative + " join ";
            if (trimmed.StartsWith(joinPrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandArgument = trimmed.Substring(joinPrefix.Length).Trim();
                if (commandArgument.Length == 0)
                {
                    command = CreativeCommand.None;
                    return false;
                }

                command = CreativeCommand.Join;
                return true;
            }

            return false;
        }

        private static bool IsSenderCharacter(ZRoutedRpc.RoutedRPCData rpcData, ZDO playerZdo)
        {
            long owner = playerZdo.GetOwner();
            return owner == rpcData.m_senderPeerID;
        }

        private static void ReplyLocal(Chat chat, string line)
        {
            LogReply(ZNet.GetUID(), line);
            chat.AddString("[Creative] " + line);
        }

        // Agents drive the game through the console and cannot read chat, so each reply also goes to the log.
        private static void LogReply(long peerId, string line)
        {
            ValheimCreativePlugin.ModLogger.LogInfo($"[creative reply] peer={peerId} {line}");
        }

        internal static void SendPrivateLine(long targetPeerId, Vector3 position, UserInfo requester, string line)
        {
            LogReply(targetPeerId, line);
            ZRoutedRpc.instance?.InvokeRoutedRPC(
                targetPeerId,
                "ChatMessage",
                position,
                (int)Talker.Type.Normal,
                requester,
                "[Creative] " + line);
        }

    }
}
