using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TemporalAspectLoom
{
    public class TemporalAspectLoomModSystem : ModSystem
    {
        public const string ChannelName = "temporalaspectloom";

        public IClientNetworkChannel ClientChannel { get; private set; }
        public IServerNetworkChannel ServerChannel { get; private set; }

        private ICoreClientAPI capi;
        private ICoreServerAPI sapi;

        private BlockPos activeCharSelBoothPos;
        private bool pendingOpenCharSel;
        private long pendingOpenStartMs;
        private bool charSelTriggered;
        private bool sawCharSelDialogOpen;
        private long charSelRequestedMs;
        private long dialogWatchListenerId;

        private readonly Dictionary<string, BlockPos> activeServerSessions = new();

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            api.RegisterBlockClass("BlockAspectLoom", typeof(BlockAspectLoom));
            api.RegisterBlockEntityClass("BEAspectLoom", typeof(BEAspectLoom));
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            ClientChannel = api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<PadEnteredPacket>()
                .RegisterMessageType<OpenCharSelPacket>()
                .RegisterMessageType<CharSelClosedPacket>()
                .RegisterMessageType<SyncXSkillsPacket>()
                .SetMessageHandler<OpenCharSelPacket>(OnClientOpenCharSel)
                .SetMessageHandler<SyncXSkillsPacket>(OnClientSyncXSkills);

            dialogWatchListenerId = api.Event.RegisterGameTickListener(OnClientWatchCharSelDialog, 50);
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            ServerChannel = api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<PadEnteredPacket>()
                .RegisterMessageType<OpenCharSelPacket>()
                .RegisterMessageType<CharSelClosedPacket>()
                .RegisterMessageType<SyncXSkillsPacket>()
                .SetMessageHandler<PadEnteredPacket>(OnServerPadEntered)
                .SetMessageHandler<CharSelClosedPacket>(OnServerCharSelClosed);

            api.Event.PlayerDisconnect += OnServerPlayerDisconnect;
        }

        public override void Dispose()
        {
            if (capi != null && dialogWatchListenerId != 0)
            {
                capi.Event.UnregisterGameTickListener(dialogWatchListenerId);
            }
            if (sapi != null)
            {
                sapi.Event.PlayerDisconnect -= OnServerPlayerDisconnect;
            }
            base.Dispose();
        }

        public void RegisterServerSession(string playerUid, BlockPos pos)
        {
            if (!string.IsNullOrEmpty(playerUid)) activeServerSessions[playerUid] = pos.Copy();
        }

        public void ClearServerSession(string playerUid)
        {
            if (!string.IsNullOrEmpty(playerUid)) activeServerSessions.Remove(playerUid);
        }

        private void OnClientOpenCharSel(OpenCharSelPacket pkt)
        {
            activeCharSelBoothPos = pkt.ToPos();
            pendingOpenCharSel = true;
            pendingOpenStartMs = capi.World.ElapsedMilliseconds;
            charSelTriggered = false;
            sawCharSelDialogOpen = false;
            charSelRequestedMs = 0;
        }

        private void OnClientSyncXSkills(SyncXSkillsPacket pkt)
        {
            XSkillsCompat.ApplyClientSync(capi, pkt);
        }

        private void OnClientWatchCharSelDialog(float dt)
        {
            if (activeCharSelBoothPos == null) return;

            long now = capi.World.ElapsedMilliseconds;

            if (pendingOpenCharSel)
            {
                var player = capi.World?.Player;
                var entity = player?.Entity;
                if (entity == null) return;

                bool hasPerm =
                    entity.WatchedAttributes.GetBool("allowcharselonce", false) ||
                    player.WorldData.CurrentGameMode == EnumGameMode.Creative;

                if (!hasPerm)
                {
                    if (now - pendingOpenStartMs < 800) return;
                    entity.WatchedAttributes.SetBool("allowcharselonce", true);
                }

                pendingOpenCharSel = false;
                charSelTriggered = true;
                charSelRequestedMs = now;
                capi.TriggerChatMessage(".charsel");
                return;
            }

            if (!charSelTriggered) return;

            bool isOpen = IsCharSelDialogOpen();
            if (isOpen)
            {
                sawCharSelDialogOpen = true;
                return;
            }

            long elapsed = now - charSelRequestedMs;
            if (sawCharSelDialogOpen || elapsed > 3000)
            {
                var pos = activeCharSelBoothPos;
                activeCharSelBoothPos = null;
                charSelTriggered = false;
                sawCharSelDialogOpen = false;

                ClientChannel.SendPacket(new CharSelClosedPacket
                {
                    X = pos.X,
                    Y = pos.Y,
                    Z = pos.Z,
                    Dim = pos.dimension
                });
            }
        }

        private bool IsCharSelDialogOpen()
        {
            if (capi?.Gui?.OpenedGuis == null) return false;

            foreach (var dlg in capi.Gui.OpenedGuis)
            {
                if (dlg == null || !dlg.IsOpened()) continue;

                if (dlg is GuiDialogCreateCharacter ||
                    dlg.GetType().Name.Contains("CreateCharacter", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private void OnServerPadEntered(IServerPlayer fromPlayer, PadEnteredPacket pkt)
        {
            var be = sapi.World.BlockAccessor.GetBlockEntity(pkt.ToPos()) as BEAspectLoom;
            be?.HandlePadEnteredServer(fromPlayer);
        }

        private void OnServerCharSelClosed(IServerPlayer fromPlayer, CharSelClosedPacket pkt)
        {
            var be = sapi.World.BlockAccessor.GetBlockEntity(pkt.ToPos()) as BEAspectLoom;
            be?.HandleCharSelClosedServer(fromPlayer);
        }

        private void OnServerPlayerDisconnect(IServerPlayer byPlayer)
        {
            if (activeServerSessions.TryGetValue(byPlayer.PlayerUID, out BlockPos pos))
            {
                var be = sapi.World.BlockAccessor.GetBlockEntity(pos) as BEAspectLoom;
                be?.HandleCharSelClosedServer(byPlayer, applyXpPenalty: false, immediate: true);
                activeServerSessions.Remove(byPlayer.PlayerUID);
            }
        }
    }
}