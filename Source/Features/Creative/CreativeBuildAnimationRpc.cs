using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    /// <summary>
    /// Lets a build animation (<c>!creative build ... builder=me</c>) show the player building: at each step the server
    /// sends the step centre to the player's peer, and that client plays the same animation as placing a piece with
    /// the hammer (Player.PlacePiece: FaceLookDirection, then the right-hand item's attack animation trigger).
    /// </summary>
    internal static class CreativeBuildAnimationRpc
    {
        private const string RpcName = "ValheimCreative_BuildAnimation";
        private static ZRoutedRpc? _registeredRpc;

        internal static void RegisterRoutedRpcHandler()
        {
            if (ZRoutedRpc.instance == null || ReferenceEquals(_registeredRpc, ZRoutedRpc.instance))
            {
                return;
            }

            _registeredRpc = ZRoutedRpc.instance;
            ZRoutedRpc.instance.Register<Vector3>(RpcName, OnBuildStep);
        }

        internal static void Send(long peerId, Vector3 target)
        {
            ZRoutedRpc.instance?.InvokeRoutedRPC(peerId, RpcName, target);
        }

        private static void OnBuildStep(long senderPeerId, Vector3 target)
        {
            Player? player = Player.m_localPlayer;
            ItemDrop.ItemData? tool = player != null ? player.GetRightItem() : null;
            if (player == null || tool == null || tool.m_shared.m_buildPieces == null || player.IsDead())
            {
                return;
            }

            Vector3 direction = target - player.transform.position;
            direction.y = 0f;
            if (direction.sqrMagnitude > 0.01f)
            {
                player.SetLookDir(direction.normalized);
            }

            player.FaceLookDirection();
            player.m_zanim.SetTrigger(tool.m_shared.m_attack.m_attackAnimation);
        }
    }
}
