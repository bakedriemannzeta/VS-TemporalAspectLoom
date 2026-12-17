using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace TemporalAspectLoom
{
    public enum LoomState
    {
        Empty = 0,
        ArmedTemporal = 1,
        InUseRusty = 2
    }

    public class BEAspectLoom : BlockEntity
    {
        private const int PacketPlayEjectAnim = 1001;
        private const bool RequireSamePlayerToStepOn = true;
        private const long ArmGracePeriodMs = 600;
        private const int CloseSettleDelayMs = 350;

        public LoomState State { get; private set; } = LoomState.Empty;
        public string ArmedPlayerUid { get; private set; } = "";

        // Snapshots taken on pad entry to distinguish confirmed .charsel vs Esc cancel
        private string preCharClass = "";
        private string preCustomModel = "";
        private string preSkinHash = "";
        private ItemStack insertedGearStack;

        private BEBehaviorAnimatable animBehavior;
        private bool wasStandingOnPad;
        private long lastPadSendMs;
        private long armedAtMs;
        private bool closeSettlementPending;

        private BlockEntityAnimationUtil AnimUtil => animBehavior?.animUtil;

        public override void Initialize(ICoreAPI api)
        {
            base.Initialize(api);

            animBehavior = GetBehavior<BEBehaviorAnimatable>();

            if (api.Side == EnumAppSide.Client && api is ICoreClientAPI capi)
            {
                InitAnimator(capi);
                SyncAnimationsToState();
                RegisterGameTickListener(OnClientTick, 150);
            }
        }

        public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tessThreadTesselator)
        {
            // Keep static chunk mesh (bronze tower, quartz glass tube, brass rings, top bronze ring,
            // and lit step pad) ALWAYS visible while BEBehaviorAnimatable draws animated controls.
            base.OnTesselation(mesher, tessThreadTesselator);
            return false;
        }

        private void InitAnimator(ICoreClientAPI capi)
        {
            if (AnimUtil == null || Block is not BlockAspectLoom loomBlock) return;

            var shapeLoc = new AssetLocation("temporalaspectloom:shapes/block/aspectloom-anim.json");
            Shape animShape = capi.Assets.TryGet(shapeLoc)?.ToObject<Shape>();
            if (animShape == null)
            {
                capi.Logger.Warning($"[TemporalAspectLoom] Could not load animation shape: {shapeLoc}");
                return;
            }

            var rotDeg = new Vec3f(0, loomBlock.RotateYDeg, 0);
            AnimUtil.InitializeAnimator(
                $"aspectloom-anim-{loomBlock.Variant["side"]}",
                animShape,
                capi.Tesselator.GetTextureSource(Block),
                rotDeg
            );
        }

        private void SyncAnimationsToState()
        {
            if (AnimUtil == null) return;

            switch (State)
            {
                case LoomState.Empty:
                    AnimUtil.StopAnimation("dialspin");
                    AnimUtil.StopAnimation("hold_temporal");
                    AnimUtil.StopAnimation("hold_rusty");
                    StartAnimIfNotActive("idle", 1.0f);
                    break;

                case LoomState.ArmedTemporal:
                    AnimUtil.StopAnimation("idle");
                    AnimUtil.StopAnimation("hold_rusty");
                    StartAnimIfNotActive("dialspin", 1.0f);
                    StartAnimIfNotActive("hold_temporal", 0.5f);
                    break;

                case LoomState.InUseRusty:
                    AnimUtil.StopAnimation("idle");
                    AnimUtil.StopAnimation("hold_temporal");
                    StartAnimIfNotActive("dialspin", 1.8f);
                    StartAnimIfNotActive("hold_rusty", 1.0f);
                    break;
            }
        }

        private void StartAnimIfNotActive(string code, float speed)
        {
            if (AnimUtil.activeAnimationsByAnimCode.ContainsKey(code)) return;
            AnimUtil.StartAnimation(new AnimationMetaData
            {
                Animation = code,
                Code = code,
                AnimationSpeed = speed,
                EaseInSpeed = 12f,
                EaseOutSpeed = 12f
            });
        }

        public bool OnTowerInteract(IPlayer byPlayer, int selectionBoxIndex)
        {
            if (selectionBoxIndex == BlockAspectLoom.SelBoxEjectButton)
            {
                if (Api.Side == EnumAppSide.Server && byPlayer is IServerPlayer sp)
                {
                    HandleEjectButtonServer(sp);
                }
                return true;
            }

            ItemSlot activeSlot = byPlayer.InventoryManager.ActiveHotbarSlot;
            bool holdingTemporalGear = activeSlot?.Itemstack?.Collectible?.Code?.Equals(
                new AssetLocation("game:gear-temporal")) == true;

            if (Api.Side == EnumAppSide.Server && byPlayer is IServerPlayer serverPlayer)
            {
                if (State == LoomState.InUseRusty)
                {
                    SendPlayerNote(serverPlayer, "temporalaspectloom:msg-in-use");
                    return true;
                }

                if (State == LoomState.ArmedTemporal)
                {
                    SendPlayerNote(serverPlayer, "temporalaspectloom:msg-already-armed");
                    return true;
                }

                if (!holdingTemporalGear)
                {
                    SendPlayerNote(serverPlayer, "temporalaspectloom:msg-need-temporal-gear");
                    return true;
                }

                insertedGearStack = activeSlot.Itemstack.Clone();
                insertedGearStack.StackSize = 1;

                if (serverPlayer.WorldData.CurrentGameMode != EnumGameMode.Creative)
                {
                    activeSlot.TakeOut(1);
                    activeSlot.MarkDirty();
                }

                State = LoomState.ArmedTemporal;
                ArmedPlayerUid = serverPlayer.PlayerUID;
                armedAtMs = Api.World.ElapsedMilliseconds;
                closeSettlementPending = false;

                SwapBlockLitState(armed: true);
                MarkDirty(true);

                Api.Logger.Notification($"[TemporalAspectLoom] Booth at {Pos} armed by {serverPlayer.PlayerName} with {insertedGearStack.Collectible.Code}.");

                Api.World.PlaySoundAt(
                    new AssetLocation("game:sounds/effect/translocate-active"),
                    Pos.X + 0.5, Pos.Y + 1.2, Pos.Z + 0.5, null, randomizePitch: false, range: 16f, volume: 0.7f
                );
                SendPlayerNote(serverPlayer, "temporalaspectloom:msg-armed");
            }

            return true;
        }

        private void HandleEjectButtonServer(IServerPlayer sp)
        {
            ((ICoreServerAPI)Api).Network.BroadcastBlockEntityPacket(Pos, PacketPlayEjectAnim);
            Api.World.PlaySoundAt(
                new AssetLocation("game:sounds/effect/latch"),
                Pos.X + 0.5, Pos.Y + 1.1, Pos.Z + 0.5, null
            );

            if (State != LoomState.ArmedTemporal) return;

            if (RequireSamePlayerToStepOn && !string.IsNullOrEmpty(ArmedPlayerUid) && ArmedPlayerUid != sp.PlayerUID)
            {
                SendPlayerNote(sp, "temporalaspectloom:msg-not-owner");
                return;
            }

            sp.Entity.WatchedAttributes.RemoveAttribute("allowcharselonce");
            sp.Entity.WatchedAttributes.MarkPathDirty("allowcharselonce");

            // Always drop the Temporal Gear (never a Rusty Gear) on Stop/Eject
            DropTemporalGearInFront();
            Api.Logger.Notification($"[TemporalAspectLoom] Booth at {Pos} ejected by {sp.PlayerName} -> dropped Temporal Gear.");

            ResetToEmpty();
            SendPlayerNote(sp, "temporalaspectloom:msg-ejected");
        }

        private void OnClientTick(float dt)
        {
            if (Api is not ICoreClientAPI capi) return;
            if (State != LoomState.ArmedTemporal)
            {
                wasStandingOnPad = false;
                return;
            }

            var player = capi.World?.Player;
            var entity = player?.Entity;
            if (entity == null || Block is not BlockAspectLoom loomBlock) return;

            Vec3i padOffset = loomBlock.GetStandingPadOffset();
            double padX = Pos.X + padOffset.X;
            double padY = Pos.Y + padOffset.Y;
            double padZ = Pos.Z + padOffset.Z;

            var ePos = entity.Pos;
            bool isStandingOnPad =
                ePos.X >= padX + 0.22 && ePos.X <= padX + 0.78 &&
                ePos.Z >= padZ + 0.22 && ePos.Z <= padZ + 0.78 &&
                ePos.Y >= padY        && ePos.Y <= padY + 0.5;

            if (isStandingOnPad && !wasStandingOnPad)
            {
                long now = capi.World.ElapsedMilliseconds;
                if (now - lastPadSendMs >= 2000)
                {
                    lastPadSendMs = now;
                    var modSys = capi.ModLoader.GetModSystem<TemporalAspectLoomModSystem>();
                    modSys?.ClientChannel?.SendPacket(new PadEnteredPacket
                    {
                        X = Pos.X,
                        Y = Pos.Y,
                        Z = Pos.Z,
                        Dim = Pos.dimension
                    });
                }
            }

            wasStandingOnPad = isStandingOnPad;
        }

        public void HandlePadEnteredServer(IServerPlayer sp)
        {
            if (Api is not ICoreServerAPI sapi) return;
            if (State != LoomState.ArmedTemporal) return;

            // Brief grace window after arming so standing near the pad edge cannot trip InUseRusty
            if (Api.World.ElapsedMilliseconds - armedAtMs < ArmGracePeriodMs) return;

            if (RequireSamePlayerToStepOn && !string.IsNullOrEmpty(ArmedPlayerUid) && ArmedPlayerUid != sp.PlayerUID)
            {
                SendPlayerNote(sp, "temporalaspectloom:msg-not-owner");
                return;
            }

            if (Block is not BlockAspectLoom loomBlock) return;
            Vec3i padOffset = loomBlock.GetStandingPadOffset();
            double distSq = sp.Entity.Pos.SquareDistanceTo(
                Pos.X + padOffset.X + 0.5,
                Pos.Y + padOffset.Y + 0.2,
                Pos.Z + padOffset.Z + 0.5
            );
            if (distSq > 4.0) return;

            // Snapshot character state before opening .charsel so we can detect Confirm vs. Cancel
            preCharClass   = sp.Entity.WatchedAttributes.GetString("characterClass", "") ?? "";
            preCustomModel = sp.Entity.WatchedAttributes.GetString("customModel", "") ?? "";
            preSkinHash    = GetSkinSignature(sp);
            closeSettlementPending = false;

            State = LoomState.InUseRusty;
            ArmedPlayerUid = sp.PlayerUID;

            sp.Entity.WatchedAttributes.SetBool("allowcharselonce", true);
            sp.Entity.WatchedAttributes.MarkPathDirty("allowcharselonce");

            var modSys = sapi.ModLoader.GetModSystem<TemporalAspectLoomModSystem>();
            modSys?.RegisterServerSession(sp.PlayerUID, Pos);

            MarkDirty(true);

            Api.Logger.Notification($"[TemporalAspectLoom] {sp.PlayerName} stepped onto pad at {Pos} (preClass='{preCharClass}'). Opening .charsel.");

            Api.World.PlaySoundAt(
                new AssetLocation("game:sounds/effect/translocate-breakdimension"),
                Pos.X + padOffset.X + 0.5, Pos.Y + 1.0, Pos.Z + padOffset.Z + 0.5, null, false, 20f, 0.7f
            );

            modSys?.ServerChannel?.SendPacket(new OpenCharSelPacket
            {
                X = Pos.X,
                Y = Pos.Y,
                Z = Pos.Z,
                Dim = Pos.dimension
            }, sp);
        }

        public void HandleCharSelClosedServer(IServerPlayer sp, bool applyXpPenalty = true, bool immediate = false)
        {
            if (Api is not ICoreServerAPI sapi) return;
            if (State != LoomState.InUseRusty) return;
            if (!string.IsNullOrEmpty(ArmedPlayerUid) && ArmedPlayerUid != sp.PlayerUID) return;

            if (immediate)
            {
                FinalizeCharSelClosedServer(sapi, sp, applyXpPenalty);
                return;
            }

            if (closeSettlementPending) return;
            closeSettlementPending = true;

            // Wait 350ms so vanilla's CharacterSelection confirm packet finishes before checking allowcharselonce
            sapi.Event.RegisterCallback(_ =>
            {
                FinalizeCharSelClosedServer(sapi, sp, applyXpPenalty);
            }, CloseSettleDelayMs);
        }

        private void FinalizeCharSelClosedServer(ICoreServerAPI sapi, IServerPlayer sp, bool applyXpPenalty)
        {
            closeSettlementPending = false;
            if (State != LoomState.InUseRusty) return;
            if (!string.IsNullOrEmpty(ArmedPlayerUid) && ArmedPlayerUid != sp.PlayerUID) return;

            var modSys = sapi.ModLoader.GetModSystem<TemporalAspectLoomModSystem>();
            modSys?.ClearServerSession(sp.PlayerUID);

            bool stillAllowed = sp.Entity?.WatchedAttributes?.GetBool("allowcharselonce", false) ?? true;
            string nowClass   = sp.Entity?.WatchedAttributes?.GetString("characterClass", "") ?? "";
            string nowModel   = sp.Entity?.WatchedAttributes?.GetString("customModel", "") ?? "";
            string nowSkin    = GetSkinSignature(sp);

            // Vanilla sets allowcharselonce = false when the player clicks Confirm in .charsel.
            // On Cancel/Esc, allowcharselonce stays true and character state is unchanged.
            bool didConfirm = !stillAllowed
                || !string.Equals(nowClass, preCharClass, StringComparison.Ordinal)
                || !string.Equals(nowModel, preCustomModel, StringComparison.Ordinal)
                || !string.Equals(nowSkin, preSkinHash, StringComparison.Ordinal);

            if (stillAllowed && sp.Entity?.WatchedAttributes != null)
            {
                sp.Entity.WatchedAttributes.RemoveAttribute("allowcharselonce");
                sp.Entity.WatchedAttributes.MarkPathDirty("allowcharselonce");
            }

            if (didConfirm && applyXpPenalty)
            {
                Api.Logger.Notification($"[TemporalAspectLoom] {sp.PlayerName} CONFIRMED .charsel at {Pos} (class '{preCharClass}' -> '{nowClass}').");

                if (XSkillsCompat.ReduceAllSkillsExp(sapi, sp, 0.10f))
                {
                    SendPlayerNote(sp, "temporalaspectloom:msg-xskills-penalty");
                }

                DropGearInFront("game:gear-rusty");
            }
            else
            {
                Api.Logger.Notification($"[TemporalAspectLoom] {sp.PlayerName} CANCELED .charsel at {Pos} (no XP penalty, returning Temporal Gear).");
                DropTemporalGearInFront();
                if (applyXpPenalty)
                {
                    SendPlayerNote(sp, "temporalaspectloom:msg-canceled");
                }
            }

            Api.World.PlaySoundAt(
                new AssetLocation("game:sounds/effect/latch"),
                Pos.X + 0.5, Pos.Y + 1.1, Pos.Z + 0.5, null
            );

            ResetToEmpty();
        }

        private void ResetToEmpty()
        {
            State = LoomState.Empty;
            ArmedPlayerUid = "";
            preCharClass = "";
            preCustomModel = "";
            preSkinHash = "";
            insertedGearStack = null;
            SwapBlockLitState(armed: false);
            MarkDirty(true);
        }

        private static string GetSkinSignature(IServerPlayer sp)
        {
            try
            {
                ITreeAttribute skinTree = sp?.Entity?.WatchedAttributes?.GetTreeAttribute("skinConfig");
                return skinTree?.ToJsonToken() ?? "";
            }
            catch
            {
                return "";
            }
        }

        public void DropContainedGearOnBreak()
        {
            if (State == LoomState.ArmedTemporal) DropTemporalGearInFront();
            else if (State == LoomState.InUseRusty) DropGearInFront("game:gear-rusty");
            State = LoomState.Empty;
            insertedGearStack = null;
        }

        private void DropTemporalGearInFront()
        {
            if (insertedGearStack != null && insertedGearStack.Collectible != null)
            {
                ItemStack toDrop = insertedGearStack.Clone();
                toDrop.StackSize = 1;
                DropStackInFront(toDrop);
                return;
            }
            DropGearInFront("game:gear-temporal");
        }

        private void DropGearInFront(string itemCode)
        {
            Item item = Api.World.GetItem(new AssetLocation(itemCode));
            if (item == null) return;
            DropStackInFront(new ItemStack(item));
        }

        private void DropStackInFront(ItemStack stack)
        {
            if (stack == null || Block is not BlockAspectLoom loomBlock) return;

            Vec3d front = loomBlock.GetFrontNormal();
            Vec3d spawnPos = new Vec3d(
                Pos.X + 0.5 + front.X * 0.65,
                Pos.Y + 1.25,
                Pos.Z + 0.5 + front.Z * 0.65
            );
            Vec3d velocity = new Vec3d(front.X * 0.06, 0.05, front.Z * 0.06);

            Api.World.SpawnItemEntity(stack, spawnPos, velocity);
        }

        private void SwapBlockLitState(bool armed)
        {
            if (Block is not BlockAspectLoom loomBlock) return;

            string side = loomBlock.Variant["side"] ?? "north";
            string targetState = armed ? "armed" : "idle";
            var targetLoc = new AssetLocation($"temporalaspectloom:aspectloom-{targetState}-{side}");
            Block targetBlock = Api.World.GetBlock(targetLoc);

            if (targetBlock != null && targetBlock.Id != Block.Id)
            {
                Api.World.BlockAccessor.ExchangeBlock(targetBlock.Id, Pos);
            }
        }

        private static void SendPlayerNote(IServerPlayer sp, string langKey)
        {
            sp.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get(langKey), EnumChatType.Notification);
        }

        public override void OnReceivedServerPacket(int packetid, byte[] data)
        {
            base.OnReceivedServerPacket(packetid, data);
            if (packetid == PacketPlayEjectAnim && AnimUtil != null)
            {
                AnimUtil.StopAnimation("press_eject");
                AnimUtil.StartAnimation(new AnimationMetaData
                {
                    Animation = "press_eject",
                    Code = "press_eject",
                    AnimationSpeed = 1.0f
                });
            }
        }

        public override void ToTreeAttributes(ITreeAttribute tree)
        {
            base.ToTreeAttributes(tree);
            tree.SetInt("loomState", (int)State);
            tree.SetString("armedPlayerUid", ArmedPlayerUid ?? "");
            if (insertedGearStack != null)
            {
                tree.SetItemstack("insertedGear", insertedGearStack);
            }
            else
            {
                tree.RemoveAttribute("insertedGear");
            }
        }

        public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldAccessForResolve)
        {
            base.FromTreeAttributes(tree, worldAccessForResolve);
            State = (LoomState)tree.GetInt("loomState", 0);
            ArmedPlayerUid = tree.GetString("armedPlayerUid", "");
            insertedGearStack = tree.GetItemstack("insertedGear");
            insertedGearStack?.ResolveBlockOrItem(worldAccessForResolve);

            if (Api?.Side == EnumAppSide.Client)
            {
                SyncAnimationsToState();
            }
        }
    }
}