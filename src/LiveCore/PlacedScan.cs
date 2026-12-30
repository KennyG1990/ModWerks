using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace VsLive
{
    /// <summary>
    /// Finds placed copies of some block ids in the loaded world. Reading a chunk's blocks means unpacking it, and a
    /// world holds thousands of chunks: on the game thread that took over 7 s and froze the server. So the snapshot is
    /// taken on the game thread and the reading runs in parallel off it; chunks of only air are skipped.
    /// </summary>
    static class PlacedScan
    {
        public const int Size = GlobalConstants.ChunkSize;

        /// <summary>The server's loaded chunks, taken on the server thread.</summary>
        public static List<(long Key, IWorldChunk Chunk)> Loaded(ICoreServerAPI sapi) =>
            sapi.WorldManager.AllLoadedChunks.Select(kv => (kv.Key, (IWorldChunk)kv.Value)).ToList();

        /// <summary>For each chunk that holds any of <paramref name="ids"/> in its solid layer, the in-chunk indices holding them.</summary>
        public static Dictionary<long, List<int>> Find(List<(long Key, IWorldChunk Chunk)> chunks, HashSet<int> ids, out int read)
        {
            var found = new ConcurrentDictionary<long, List<int>>();
            int count = 0;
            if (ids.Count > 0)
            {
                Parallel.ForEach(chunks, c =>
                {
                    var chunk = c.Chunk;
                    if (chunk == null || chunk.Empty) return;
                    chunk.Unpack_ReadOnly();
                    Interlocked.Increment(ref count);
                    var data = chunk.Data;
                    if (data == null || !ids.Any(data.ContainsBlock)) return;
                    var at = new List<int>();
                    for (int i = 0; i < Size * Size * Size; i++)
                        if (ids.Contains(data.GetBlockId(i, BlockLayersAccess.Solid))) at.Add(i);
                    if (at.Count > 0) found[c.Key] = at;
                });
            }
            read = count;
            return new Dictionary<long, List<int>>(found);
        }

        public static Vintagestory.API.MathTools.BlockPos PosOf(Vintagestory.Common.Database.ChunkPos cp, int i) =>
            new(cp.X * Size + i % Size, cp.Y * Size + i / (Size * Size), cp.Z * Size + i / Size % Size);
    }
}
