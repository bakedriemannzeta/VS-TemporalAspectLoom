using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace TemporalAspectLoom
{
    public class BlockAspectLoom : Block, IMultiBlockColSelBoxes, IMultiBlockInteract
    {
        public const int SelBoxHousing = 0;
        public const int SelBoxDial = 1;
        public const int SelBoxGearSlot = 2;
        public const int SelBoxEjectButton = 3;

        private static readonly Cuboidf[] ControlBaseBoxes =
        {
            new Cuboidf(0.0625f, 0f, 0.125f, 0.9375f, 1f, 0.875f)
        };

        private static readonly Cuboidf[] ControlTopCollision =
        {
            new Cuboidf(0.09375f, 0f, 0.1875f, 0.90625f, 1f, 0.84375f)
        };

        // Upper control cell selection boxes aligned tightly with Dial, Gear Slot, and Red Button
        private static readonly Cuboidf[] ControlTopSelection =
        {
            new Cuboidf(0.09375f, 0f,       0.1875f, 0.90625f, 1f,       0.84375f), // 0: Housing
            new Cuboidf(0.1625f,  0.2125f,  0.08f,   0.50f,    0.55f,    0.1875f),  // 1: Rotating Dial
            new Cuboidf(0.55f,    0.10f,    0.11f,   0.8625f,  0.4125f,  0.1875f),  // 2: Recessed Gear Slot
            new Cuboidf(0.16875f, 0.0125f,  0.06f,   0.49375f, 0.20625f, 0.1875f)   // 3: Red Stop/Eject Button
        };

        // Open-front (-Z) quartz glass chamber + 2-voxel bronze standing pad
        private static readonly Cuboidf[] PadBottomBoxes =
        {
            new Cuboidf(0f,    0f,     0.0625f, 0.9375f, 0.125f, 0.9375f),
            new Cuboidf(0f,    0.125f, 0.86f,   0.9375f, 1f,     0.98f),
            new Cuboidf(0f,    0.125f, 0.14f,   0.09f,   1f,     0.86f),
            new Cuboidf(0.83f, 0.125f, 0.14f,   0.9375f, 1f,     0.86f)
        };

        // Open overhead & open front (-Z) for Seraph headroom (top bronze ring has NO collision)
        private static readonly Cuboidf[] PadTopBoxes =
        {
            new Cuboidf(0f,    0f, 0.86f, 0.9375f, 0.97f, 0.98f),
            new Cuboidf(0f,    0f, 0.14f, 0.09f,   0.97f, 0.86f),
            new Cuboidf(0.83f, 0f, 0.14f, 0.9375f, 0.97f, 0.86f)
        };

        // Matches shapeByType so the booth front always faces the placing player
        public int RotateYDeg => Variant["side"] switch
        {
            "north" => 180,
            "west"  => 270,
            "south" => 0,
            "east"  => 90,
            _       => 180
        };

        public Vec3i GetStandingPadOffset() => Variant["side"] switch
        {
            "north" => new Vec3i(-1, 0, 0),
            "west"  => new Vec3i(0, 0, 1),
            "south" => new Vec3i(1, 0, 0),
            "east"  => new Vec3i(0, 0, -1),
            _       => new Vec3i(-1, 0, 0)
        };

        public Vec3d GetFrontNormal() => Variant["side"] switch
        {
            "north" => new Vec3d(0, 0, 1),
            "west"  => new Vec3d(1, 0, 0),
            "south" => new Vec3d(0, 0, -1),
            "east"  => new Vec3d(-1, 0, 0),
            _       => new Vec3d(0, 0, 1)
        };

        private Cuboidf[] RotateBoxes(Cuboidf[] boxes)
        {
            int deg = RotateYDeg;
            if (deg == 0) return boxes;

            var rotated = new Cuboidf[boxes.Length];
            for (int i = 0; i < boxes.Length; i++)
            {
                rotated[i] = boxes[i].RotatedCopy(0, deg, 0, new Vec3d(0.5, 0.5, 0.5));
            }
            return rotated;
        }

        public override Cuboidf[] GetCollisionBoxes(IBlockAccessor blockAccessor, BlockPos pos)
            => RotateBoxes(ControlBaseBoxes);

        public override Cuboidf[] GetSelectionBoxes(IBlockAccessor blockAccessor, BlockPos pos)
            => RotateBoxes(ControlBaseBoxes);

        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
        {
            var be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as BEAspectLoom;
            return be != null && be.OnTowerInteract(byPlayer, SelBoxHousing);
        }

        public override void OnBlockRemoved(IWorldAccessor world, BlockPos pos)
        {
            if (world.Side == EnumAppSide.Server)
            {
                var be = world.BlockAccessor.GetBlockEntity(pos) as BEAspectLoom;
                be?.DropContainedGearOnBreak();
            }
            base.OnBlockRemoved(world, pos);
        }

        public Cuboidf[] MBGetCollisionBoxes(IBlockAccessor blockAccessor, BlockPos pos, Vec3i offset)
        {
            bool isControlColumn = offset.X == 0 && offset.Z == 0;
            bool isUpperRow = offset.Y != 0;

            if (isControlColumn && isUpperRow) return RotateBoxes(ControlTopCollision);
            if (!isControlColumn && !isUpperRow) return RotateBoxes(PadBottomBoxes);
            if (!isControlColumn && isUpperRow) return RotateBoxes(PadTopBoxes);
            return RotateBoxes(ControlBaseBoxes);
        }

        public Cuboidf[] MBGetSelectionBoxes(IBlockAccessor blockAccessor, BlockPos pos, Vec3i offset)
        {
            bool isControlColumn = offset.X == 0 && offset.Z == 0;
            bool isUpperRow = offset.Y != 0;

            if (isControlColumn && isUpperRow) return RotateBoxes(ControlTopSelection);
            if (!isControlColumn && !isUpperRow) return RotateBoxes(PadBottomBoxes);
            if (!isControlColumn && isUpperRow) return RotateBoxes(PadTopBoxes);
            return RotateBoxes(ControlBaseBoxes);
        }

        public bool MBDoPartialSelection(IWorldAccessor world, BlockPos pos, Vec3i offset)
            => offset.X == 0 && offset.Z == 0 && offset.Y != 0;

        public bool MBOnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset)
        {
            bool isUpperControlCell = offset.X == 0 && offset.Z == 0 && offset.Y != 0;
            if (!isUpperControlCell) return false;

            BlockPos controllerPos = blockSel.Position.AddCopy(offset.X, offset.Y, offset.Z);
            var be = world.BlockAccessor.GetBlockEntity(controllerPos) as BEAspectLoom
                  ?? world.BlockAccessor.GetBlockEntity(blockSel.Position.SubCopy(offset.X, offset.Y, offset.Z)) as BEAspectLoom;

            return be != null && be.OnTowerInteract(byPlayer, blockSel.SelectionBoxIndex);
        }

        public bool MBOnBlockInteractStep(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset) => false;
        public void MBOnBlockInteractStop(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, Vec3i offset) { }
        public bool MBOnBlockInteractCancel(float secondsUsed, IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, EnumItemUseCancelReason cancelReason, Vec3i offset) => true;

        public WorldInteraction[] MBGetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer, Vec3i offset)
        {
            if (offset.X != 0 || offset.Z != 0 || offset.Y == 0) return Array.Empty<WorldInteraction>();

            var temporalGear = world.GetItem(new AssetLocation("game:gear-temporal"));
            var help = new List<WorldInteraction>();

            if (selection.SelectionBoxIndex == SelBoxEjectButton)
            {
                help.Add(new WorldInteraction
                {
                    ActionLangCode = "temporalaspectloom:interact-eject-button",
                    MouseButton = EnumMouseButton.Right
                });
            }
            else if (temporalGear != null)
            {
                help.Add(new WorldInteraction
                {
                    ActionLangCode = "temporalaspectloom:interact-insert-gear",
                    MouseButton = EnumMouseButton.Right,
                    Itemstacks = new[] { new ItemStack(temporalGear) }
                });
            }

            return help.ToArray();
        }

        public BlockSounds MBGetSounds(IBlockAccessor blockAccessor, BlockSelection blockSel, ItemStack stack, Vec3i offset)
            => GetSounds(blockAccessor, blockSel, stack);

        public ItemStack MBOnPickBlock(IWorldAccessor world, BlockPos pos, Vec3i offset)
            => new ItemStack(world.GetBlock(new AssetLocation("temporalaspectloom:aspectloom-idle-north")) ?? this);
    }
}