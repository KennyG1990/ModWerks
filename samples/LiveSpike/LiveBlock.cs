using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace LiveSpike
{
    // The block's right-click behaviour. Edit Greeting() while the game runs. Each block counts its presses in its
    // block entity, which keeps the count in the world's save.
    public class LiveBlock : Block
    {
        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
        {
            if (world.Side == EnumAppSide.Server && byPlayer is IServerPlayer player)
            {
                var be = world.BlockAccessor.GetBlockEntity(blockSel.Position) as LiveBlockEntity;
                if (be != null) { be.Presses++; be.MarkDirty(); }
                player.SendMessage(GlobalConstants.GeneralChatGroup, $"{Greeting()} (pressed {be?.Presses ?? 0} times)", EnumChatType.Notification);
            }
            return true;
        }

        string Greeting() => "[live block] Version 10: edited and saved while LiveSpike is open.";
    }

    // Client-side particle fountain above the block. Edit Look() while the game runs.
    public class LiveBlockEntity : BlockEntity
    {
        public int Presses;

        public override void ToTreeAttributes(ITreeAttribute tree)
        {
            base.ToTreeAttributes(tree);
            tree.SetInt("presses", Presses);
        }

        public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor world)
        {
            base.FromTreeAttributes(tree, world);
            Presses = tree.GetInt("presses");
        }

        public override void Initialize(ICoreAPI api)
        {
            base.Initialize(api);
            if (api.Side == EnumAppSide.Client) RegisterGameTickListener(Fountain, 50);
        }

        void Fountain(float dt)
        {
            var particles = new SimpleParticleProperties(
                2, 4, Look(),
                new Vec3d(Pos.X + 0.3, Pos.Y + 1.0, Pos.Z + 0.3),
                new Vec3d(Pos.X + 0.7, Pos.Y + 1.1, Pos.Z + 0.7),
                new Vec3f(-3f, 7f, -3f),
                new Vec3f(3f, 10f, 3f),
                1.5f, 1f, 0.3f, 0.6f, EnumParticleModel.Cube);
            Api.World.SpawnParticles(particles);
        }

        // Particle colour (alpha, red, green, blue).
        int Look() => ColorUtil.ToRgba(255, 255, 40, 200);
    }
}
