using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace LiveSpike
{
    // The sample mod of ModWerks. It registers a block and a creature, places the block next to the player on the
    // first visit, and writes a line into the server log every two seconds. Change Message() and save to see it change.
    public class LiveSpikeSystem : ModSystem
    {
        ICoreServerAPI sapi;
        int pulses;

        public override void Start(ICoreAPI api)
        {
            api.RegisterBlockClass("livespike.LiveBlock", typeof(LiveBlock));
            api.RegisterBlockEntityClass("livespike.LiveBlockEntity", typeof(LiveBlockEntity));
            api.RegisterEntity("livespike.LiveCritter", typeof(LiveCritter));
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            api.Event.RegisterGameTickListener(OnPulse, 2000);
            api.Event.PlayerNowPlaying += PlaceLiveBlockNear;
            api.Logger.Notification("[LiveSpike] started");
        }

        void OnPulse(float dt)
        {
            pulses++;
            sapi.Logger.Notification($"[LiveSpike] pulse {pulses}: {Message()}");
        }

        string Message() => "version 1";

        // PlayerNowPlaying runs again on every visit. Never place over another mod's block.
        void PlaceLiveBlockNear(IServerPlayer player)
        {
            const string starter = "livespike:starter";
            if (player.GetModData<bool>(starter)) return;
            var block = sapi.World.GetBlock(new AssetLocation("livespike:liveblock"));
            if (block == null) { sapi.Logger.Error("[LiveSpike] livespike:liveblock not found"); return; }

            var view = player.Entity.Pos.GetViewVector();
            var feet = player.Entity.Pos.AsBlockPos;
            var access = sapi.World.BlockAccessor;
            bool Free(BlockPos p) => !p.Equals(feet) && access.GetChunkAtBlockPos(p) != null
                && access.GetBlock(p).Id == 0 && access.GetBlockEntity(p) == null
                && sapi.World.Claims.TestAccess(player, p, EnumBlockAccessFlags.BuildOrBreak) == EnumWorldAccessResponse.Granted;
            // In front of the player, or beside them when something is there already or they look straight up or down.
            BlockPos pos = null;
            foreach (var (x, z) in new[] { ((int)System.Math.Round(view.X * 3), (int)System.Math.Round(view.Z * 3)), (3, 0), (-3, 0), (0, 3), (0, -3) })
                if (Free(feet.AddCopy(x, 0, z))) { pos = feet.AddCopy(x, 0, z); break; }
            if (pos == null)
            {
                sapi.Logger.Notification("[LiveSpike] skipped starter placement. Target is occupied or unavailable.");
                return;
            }
            player.SetModData(starter, true);
            sapi.World.BlockAccessor.SetBlock(block.Id, pos);
            if (sapi.World.BlockAccessor.GetBlockEntity(pos) == null) sapi.World.BlockAccessor.SpawnBlockEntity(block.EntityClass, pos);

            player.InventoryManager.TryGiveItemstack(new ItemStack(block, 4), true);
            player.SendMessage(GlobalConstants.GeneralChatGroup,
                $"[LiveSpike] Live block placed at {pos.X - sapi.World.DefaultSpawnPosition.AsBlockPos.X}, {pos.Y}, {pos.Z - sapi.World.DefaultSpawnPosition.AsBlockPos.Z} (3 blocks from you). Right-click it.",
                EnumChatType.Notification);
            sapi.Logger.Notification($"[LiveSpike] placed live block at {pos}");
        }
    }
}
