using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace VsLive
{
    /// <summary>
    /// Moves a block or a creature that stands in the world, with everything in it, and puts back what it moved.
    /// All of it happens on the server's thread, so that every player sees it.
    /// </summary>
    static class PlacedMoves
    {
        const int Kept = 100;

        /// <summary>What was done, for whoever asked, and where the block stands now.</summary>
        internal readonly record struct Done(object Told, BlockPos At);

        /// <summary>What was moved in one world, and whether a move is being tried right now.</summary>
        sealed class Moves
        {
            public readonly LinkedList<System.Func<Action, Task<Done>>> Back = new();
            public bool Busy;
        }

        // A world that was left takes its moves with it.
        static readonly ConditionalWeakTable<IServerWorldAccessor, Moves> moved = new();

        /// <summary>All there is in one cell.</summary>
        sealed record Cell(BlockPos At, Block Solid, Block Water, TreeAttribute Inside, KeyValuePair<int, Block>[] Decors);

        internal static Task<object> Block(ICoreServerAPI api, BlockPos from, BlockPos to) => Move<object>(api, from, to, (block, covered) =>
        {
            var code = block.Code.ToString();
            Remember(api, over =>
            {
                // By its kind, as a fence changes its code with its neighbours.
                if (api.World.BlockAccessor.GetBlock(to) is var there && (there.GetType() != block.GetType() || there.FirstCodePart() != block.FirstCodePart()))
                {
                    over();
                    throw new ApiError(409, $"{code} no longer stands at {Say(to)}, so it cannot go back.");
                }
                return Move(api, to, from, (_, _) =>
                {
                    over();
                    PutBack(api, covered);
                    return new Done(new { moved = "block", code, from = At(to), to = At(from), undone = true }, from);
                });
            });
            return new { moved = "block", code, from = At(from), to = At(to) };
        });

        /// <summary>
        /// Moves the block and says how it went when the server has done what follows from it: sand is only let fall by the
        /// next piece of work. Then gets the block as it stands afterwards (a fence joins its new neighbours), and what its
        /// new cell held before. When anything would break, fall or come off, everything is as it was.
        /// </summary>
        static Task<T> Move<T>(ICoreServerAPI api, BlockPos from, BlockPos to, System.Func<Block, Cell, T> then)
        {
            var moves = moved.GetOrCreateValue(api.World);
            if (moves.Busy) throw new ApiError(409, "Another move is just being made. Try again.");
            var blocks = api.World.BlockAccessor;
            var block = blocks.GetBlock(from);
            if (block.Id == 0) throw new ApiError(404, $"There is no block at {Say(from)}.");
            if (block.ForFluidsLayer) throw new ApiError(409, $"{block.Code} at {Say(from)} is a liquid or ice, and those cannot be moved.");
            if (from.Equals(to)) throw new ApiError(400, $"{block.Code} stands at {Say(to)} already.");
            if (!blocks.IsValidPos(to) || blocks.GetChunkAtBlockPos(to) == null) throw new ApiError(409, $"{Say(to)} is outside the part of the world that is loaded.");
            if (IsPart(block)) throw new ApiError(409, $"{block.Code} is part of something larger or of a machine, and such a block cannot be moved yet. Break it and place it again.");
            if (blocks.GetBlock(to) is var there && !IsFree(there)) throw new ApiError(409, $"{there.Code} is in the way at {Say(to)}. Move or remove it first.");

            var (old, covered) = (Look(blocks, from), Look(blocks, to));
            var around = BlockFacing.ALLFACES.SelectMany(f => new[] { from.AddCopy(f), to.AddCopy(f) }).Where(p => !p.Equals(from) && !p.Equals(to)).Distinct().Select(p => Look(blocks, p)).ToList();
            var spawned = new List<Entity>();
            // Only what comes up right there. Others may be at work in the world meanwhile.
            void Spawned(Entity e)
            {
                if (new[] { from, to }.Any(p => Math.Abs(e.Pos.X - p.X - 0.5) < 2.5 && Math.Abs(e.Pos.InternalY - p.InternalY - 0.5) < 2.5 && Math.Abs(e.Pos.Z - p.Z - 0.5) < 2.5)) spawned.Add(e);
            }
            void Remove(IEnumerable<Entity> which)
            {
                foreach (var e in which.ToList()) api.World.DespawnEntity(e, new EntityDespawnData { Reason = EnumDespawnReason.Removed });
            }
            void Over()
            {
                api.Event.OnEntitySpawn -= Spawned;
                moves.Busy = false;
            }
            void AsItWas()
            {
                var cells = around.Prepend(covered).Prepend(old).ToList();
                var fell = spawned.Any(e => e is not EntityItem) ? cells.Where(c => blocks.GetBlock(c.At, BlockLayersAccess.SolidBlocks).Id != c.Solid.Id).Select(c => c.At).ToList() : new();
                // One cell that fails must not keep the others from coming back.
                foreach (var cell in cells)
                    try { PutBack(api, cell); }
                    catch (Exception e) { Failures.Add($"putting back {cell.Solid.Code} at {Say(cell.At)}", e); }
                try { Remove(spawned); }
                finally { Over(); }
                TellAgain(api, fell);
            }

            int own = 0;
            moves.Busy = true;
            api.Event.OnEntitySpawn += Spawned;
            try
            {
                Put(api, old, to);   // complete before the old one goes, so a mod's fault on the way costs nothing
                blocks.SetBlock(0, from);
                own = spawned.Count;
                // Told at once and not in the next tick, to see now whether anything falls.
                var server = (ServerMain)api.World;
                foreach (var face in BlockFacing.ALLFACES)
                    if (blocks.GetBlock(to, BlockLayersAccess.SolidBlocks) is { Id: not 0 } standing) standing.OnNeighbourBlockChange(server, to, to.AddCopy(face));
                server.TriggerNeighbourBlocksUpdate(to);
                server.TriggerNeighbourBlocksUpdate(from);
            }
            catch (Exception)
            {
                AsItWas();
                throw;
            }

            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Event.EnqueueMainThreadTask(() =>
            {
                try
                {
                    var stands = Held();
                    Remove(spawned.Take(own).OfType<EntityItem>());   // what the old one dropped when it went is in the new one
                    Over();
                    done.SetResult(then(stands, covered));
                }
                catch (Exception e)
                {
                    if (moves.Busy) AsItWas();
                    done.SetException(e);
                }
            }, "vslive-move");
            return done.Task;

            Block Held()
            {
                var stands = blocks.GetBlock(to, BlockLayersAccess.SolidBlocks);
                if (stands.Id == 0) throw new ApiError(409, $"{block.Code} would not hold at {Say(to)}: it needs something to stand on or hang from.");
                if (around.FirstOrDefault(c => c.Solid.Id != 0 && blocks.GetBlock(c.At, BlockLayersAccess.SolidBlocks).Id == 0) is { } fallen)
                    throw new ApiError(409, $"{fallen.Solid.Code} at {Say(fallen.At)} would {(spawned.Any(e => e is not EntityItem) ? "fall down" : "break")} if {block.Code} moved. Move or remove that first.");
                if (spawned.Skip(own).FirstOrDefault() is { } loose)
                    throw new ApiError(409, $"{(loose as EntityItem)?.Itemstack?.Collectible?.Code.ToString() ?? "Something"} would {(loose is EntityItem ? "come off" : "fall down")} at {Say(loose.Pos.AsBlockPos)} if {block.Code} moved to {Say(to)}.");
                return stands;
            }
        }

        /// <summary>
        /// A client takes a block away when it hears that it falls, and it hears that after the block was put back. So it is
        /// told what stands there once more, and in more than one tick, because the falling one is sent on its own time.
        /// </summary>
        static void TellAgain(ICoreServerAPI api, List<BlockPos> places)
        {
            if (places.Count == 0) return;
            int left = 5;
            long listener = 0;
            listener = api.Event.RegisterGameTickListener(_ =>
            {
                foreach (var at in places)
                {
                    api.World.BlockAccessor.MarkBlockDirty(at);
                    if (api.World.BlockAccessor.GetBlockEntity(at) != null) api.World.BlockAccessor.MarkBlockEntityDirty(at);
                }
                if (--left == 0) api.Event.UnregisterGameTickListener(listener);
            }, 50);
        }

        static Cell Look(IBlockAccessor blocks, BlockPos at)
        {
            TreeAttribute inside = null;
            blocks.GetBlockEntity(at)?.ToTreeAttributes(inside = new TreeAttribute());
            return new(at.Copy(), blocks.GetBlock(at, BlockLayersAccess.SolidBlocks), blocks.GetBlock(at, BlockLayersAccess.Fluid), inside,
                blocks.GetSubDecors(at)?.Where(d => d.Value != null).ToArray() ?? Array.Empty<KeyValuePair<int, Block>>());
        }

        /// <summary>Everything but the water of that cell, in this one.</summary>
        static void Put(ICoreServerAPI api, Cell cell, BlockPos at)
        {
            var blocks = api.World.BlockAccessor;
            blocks.SetBlock(cell.Solid.Id, at, BlockLayersAccess.SolidBlocks);
            if (cell.Inside != null)
            {
                if (blocks.GetBlockEntity(at) == null) blocks.SpawnBlockEntity(cell.Solid.EntityClass, at);
                var inside = cell.Inside.Clone();
                inside.SetInt("posx", at.X);
                inside.SetInt("posy", at.InternalY);
                inside.SetInt("posz", at.Z);
                var entity = blocks.GetBlockEntity(at);
                entity.FromTreeAttributes(inside, api.World);
                entity.MarkDirty(true);
            }
            foreach (var decor in cell.Decors) blocks.SetDecor(decor.Value, at, decor.Key);
        }

        static void PutBack(ICoreServerAPI api, Cell cell)
        {
            var blocks = api.World.BlockAccessor;
            if (blocks.GetBlock(cell.At, BlockLayersAccess.SolidBlocks).Id != cell.Solid.Id || cell.Inside != null && !(Look(blocks, cell.At).Inside is { } now && cell.Inside.Equals(api.World, now)))
                Put(api, cell, cell.At);
            if (blocks.GetBlock(cell.At, BlockLayersAccess.Fluid).Id != cell.Water.Id) blocks.SetBlock(cell.Water.Id, cell.At, BlockLayersAccess.Fluid);
        }

        internal static object Creature(ICoreServerAPI api, long id, Vec3d to, float? yaw)
        {
            var entity = api.World.GetEntityById(id) ?? throw new ApiError(404, $"Nothing with the id {id} is in the loaded world any more.");
            if (entity is EntityPlayer) throw new ApiError(400, "A player is moved with vs_teleport.");
            var was = entity.Pos.XYZ;
            float faced = entity.Pos.Yaw, faces = yaw ?? faced;
            to ??= was;
            if (api.World.BlockAccessor.GetChunkAtBlockPos(to.AsBlockPos) == null) throw new ApiError(409, $"{Say(to.AsBlockPos)} is outside the part of the world that is loaded.");
            var code = entity.Code.ToString();
            Go(entity, to, faces);
            Remember(api, over =>
            {
                over();
                if (api.World.GetEntityById(id) != entity) throw new ApiError(404, $"{code} is not in the loaded world any more, so it cannot go back.");
                float turned = entity.Pos.Yaw;
                Go(entity, was, faced);
                return Task.FromResult(new Done(new { moved = "entity", code, id, to = At(was), yaw = Degrees(faced), yawBefore = Degrees(turned), undone = true }, null));
            });
            return new { moved = "entity", code, id, from = At(was), to = At(to), yaw = Degrees(faces), yawBefore = Degrees(faced) };
        }

        static void Go(Entity entity, Vec3d place, float turn)
        {
            entity.Pos.Yaw = turn;
            if (entity is EntityAgent agent) agent.BodyYaw = turn;
            entity.TeleportToDouble(place.X, place.Y, place.Z);
        }

        /// <summary>Puts back the last move that is not undone yet. One that is gone is dropped, and one that has no room or no hold there now waits until it has. The answer says why.</summary>
        internal static Task<Done> Undo(ICoreServerAPI api)
        {
            var moves = moved.GetOrCreateValue(api.World);
            if (moves.Busy) throw new ApiError(409, "Another move is just being made. Try again.");
            if (moves.Back.Last is not { } last) throw new ApiError(409, "Nothing was moved in this world that could be put back.");
            return last.Value(() => { if (last.List != null) moves.Back.Remove(last); });
        }

        static void Remember(ICoreServerAPI api, System.Func<Action, Task<Done>> back)
        {
            var done = moved.GetOrCreateValue(api.World).Back;
            done.AddLast(back);
            if (done.Count > Kept) done.RemoveFirst();
        }

        /// <summary>Grass, water and snow give way, as they do when a player places a block.</summary>
        internal static bool IsFree(Block there) => there.Id == 0 || there.Replaceable >= 6000;

        // The game's survival mod has these. It is loaded after us, so they are known by name. A part of a machine joins the
        // others only when a player places it, and a fruit tree remembers where its root is from here.
        static readonly string[] parts =
        {
            "BlockBed", "BlockDoor", "BlockTroughDoubleBlock", "BlockFruitPress", "BlockFruitPressTop", "BlockLargeGear3m", "BlockMPMultiblockGear", "BlockPulverizer",
            "BlockMPMultiblockPulverizer", "BlockBehaviorMultiblock", "BlockBehaviorDoor", "BlockFruitTreePart", "BlockFruitTreeBranch", "BlockStoneCoffinSection", "IMechanicalPowerBlock",
        };

        static bool IsPart(Block block) => block is IMultiblockOffset || Named(block) || block.BlockBehaviors.Any(Named);

        static bool Named(object part)
        {
            for (var type = part.GetType(); type != null; type = type.BaseType)
                if (parts.Contains(type.Name)) return true;
            return part.GetType().GetInterfaces().Any(i => parts.Contains(i.Name));
        }

        static double Degrees(float turn) => Math.Round(GameMath.Mod(turn * GameMath.RAD2DEG, 360f), 1);
        static string Say(BlockPos at) => $"{at.X}, {at.Y}, {at.Z}";
        static object At(BlockPos at) => new { x = at.X, y = at.Y, z = at.Z };
        static object At(Vec3d at) => new { x = Math.Round(at.X, 3), y = Math.Round(at.Y, 3), z = Math.Round(at.Z, 3) };
    }
}
