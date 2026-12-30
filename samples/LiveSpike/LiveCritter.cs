using System;
using Vintagestory.API.Common;

namespace LiveSpike
{
    // A small creature of the mod's own class. When it first spawns it takes a tag, kept in the world's save with
    // the rest of its attributes, so a test can tell it is the same creature after its code moves to a new build.
    public class LiveCritter : EntityAgent
    {
        public override void OnEntitySpawn()
        {
            base.OnEntitySpawn();
            if (Api.Side == EnumAppSide.Server && !WatchedAttributes.HasAttribute("livespike:tag"))
            {
                WatchedAttributes.SetInt("livespike:tag", new Random().Next(100000, 999999));
            }
        }
    }
}
