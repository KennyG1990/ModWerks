using System;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace VsLive
{
    // Unload leaves a native bed in the chunk with its original rider.
    // Initialize finds that bed, but CanMount refuses a second occupant.
    // Unmounting here would wake and teleport the sleeper and reset its timer.
    internal sealed class BedPassenger(EntityAgent prior, IMountableSeat seat, BlockEntity bed, FieldInfo rider)
    {
        readonly long id = prior.EntityId;

        internal static BedPassenger Capture(IWorldAccessor world, Entity entity)
        {
            if (entity is not EntityAgent agent || agent is EntityPlayer ||
                agent.MountedOn is not BlockEntity block) return null;
            var type = block.GetType();
            if (type.FullName != "Vintagestory.GameContent.BlockEntityBed" ||
                type.Assembly.GetName().Name != "VSSurvivalMod") return null;
            var field = EngineAccess.Field(type, "MountedBy");
            if (field?.FieldType != typeof(EntityAgent) || field.IsInitOnly ||
                !ReferenceEquals(world.GetEntityById(agent.EntityId), agent))
                throw new InvalidOperationException("Cannot confirm the native bed rider before rebuild.");
            var saved = new BedPassenger(agent, agent.MountedOn, block, field);
            saved.Check(world, agent);
            return saved;
        }

        void Check(IWorldAccessor world, EntityAgent expected)
        {
            if (expected.EntityId != id || !ReferenceEquals(expected.MountedOn, seat) ||
                !ReferenceEquals(world.BlockAccessor.GetBlockEntity(bed.Pos), bed) ||
                seat.PassengerEntityIdForInit != id || !ReferenceEquals(seat.Passenger, expected) ||
                !ReferenceEquals(rider.GetValue(bed), expected))
                throw new InvalidOperationException($"Native bed passenger changed during rebuild for {id}.");
        }

        internal void Transfer(IWorldAccessor world, Entity fresh)
        {
            if (fresh is not EntityAgent agent || agent is EntityPlayer || agent.EntityId != id ||
                !ReferenceEquals(world.GetEntityById(id), agent) || !ReferenceEquals(agent.MountedOn, seat) ||
                !Equals(agent.Code, prior.Code))
                throw new InvalidOperationException($"Replacement rider does not match native bed for {id}.");
            if (!ReferenceEquals(seat.Passenger, agent))
            {
                Check(world, prior);
                rider.SetValue(bed, agent);
            }
            Check(world, agent);
        }
    }
}
