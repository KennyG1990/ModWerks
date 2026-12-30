using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace VsLive
{
    /// <summary>
    /// Applies the mod's added, changed and deleted content files to the running engine while the player is in the
    /// world: blocks, items, grid recipes, textures, shapes and names. Each piece
    /// follows the engine's own path: its JSON loader and registry, the type packets the client reads at join, the
    /// client's atlas, meshes and creative tabs. A changed type goes on the same id, and everything that held the old
    /// one is pointed at the new one.
    /// The client half is in LiveContentClient.cs.
    /// </summary>
    public static partial class LiveContent
    {
        /// <summary>What the server pass did, for the client pass to mirror.</summary>
        sealed class Sent
        {
            public readonly List<Packet_ItemType> Items = new();
            public readonly List<Packet_BlockType> Blocks = new();
            public readonly List<EntityProperties> Creatures = new();
            public readonly HashSet<AssetLocation> UpdatedCreatureCodes = new();
            public readonly HashSet<AssetLocation> RemovedCreatureCodes = new();
            /// <summary>Old names, each with the one that took its place (RENAME-1).</summary>
            public readonly Dictionary<AssetLocation, AssetLocation> RenamedItems = new(), RenamedBlocks = new(), RenamedCreatures = new();
            internal Passage CreaturePassage;
            public readonly List<Packet_EntityType> CreaturePackets = new();
            public readonly List<EntityProperties> ClientCreatures = new();
            public readonly HashSet<int> ReplacedBlockIds = new(), ReplacedItemIds = new();   // ids that held a type before
            public readonly List<(BlockPos Pos, string Op, string Class)> BlockEntityOps = new();
            public readonly HashSet<AssetLocation> RecipeFilesOut = new();
            public byte[] RecipeData;
            public int RecipeCount;
            public readonly List<SpecialistFamilyPacket> SpecialistPackets = new();
            public Action SpecialistRollback;
            public Action CharacterRollback;
            public Action ClientCharacterRollback;
            public bool WorldConfigChanged;
            public ModWorldConfiguration NewWorldConfig;
            public string WorldConfigModId;
            public Action ServerWorldConfigRollback;
            public Action ClientWorldConfigRollback;
            public Action WorldgenRollback;
            /// <summary>What the client pass changed beside the files, in order, for a failure that comes after it.</summary>
            public List<Action> ClientUndo;
            public bool CreaturesHalfDone;
            public readonly List<(BlockPos Pos, int RecipeId)> ClayFormUpdates = new();
            public readonly List<(BlockPos Pos, bool Sealed, string Code)> BarrelUpdates = new();
            public bool LangChanged;
            /// <summary>
            /// Whose names a changed lang file can change: the domains of the files, or every domain (null) when a file
            /// names keys of another domain ("game:item-..."). Only those stacks get new search text.
            /// </summary>
            public HashSet<string> LangDomains = new();
            public readonly HashSet<long> ChunksWithCopies = new();
            /// <summary>Placed copies whose light changed, with the light they gave before.</summary>
            public readonly List<(BlockPos Pos, int Id, byte[] OldHsv)> LightChanges = new();
            public readonly List<string> Lines = new();
        }

        /// <summary>The server's work in progress between its two halves, which the chunk scan runs between.</summary>
        sealed class Pass
        {
            public readonly Sent Sent = new();
            public readonly List<Item> Items = new();
            public readonly List<Block> Blocks = new();
            public readonly Dictionary<int, Item> OldItems = new();
            public readonly Dictionary<int, Block> OldBlocks = new();
            public List<CollectibleObject> Touched = new();
            public List<(long Key, IWorldChunk Chunk)> Chunks;
            public List<AssetChange> EffectiveChanges;
            public PatchPlan ServerPatchPlan;
            public bool ServerPatchCommitted;
        }

        /// <summary>A content pass may take a while on a big world; the client half must still run after the server's.</summary>
        const int PassWaitMs = 120_000;

        /// <summary>One pass at a time: two passes on the same types would each swap them under the other.</summary>
        static readonly SemaphoreSlim oneAtATime = new(1, 1);

        /// <summary>
        /// The origin each asset manager gives the files of a mod that joined the world, by domain. A file whose domain
        /// has no asset yet takes it, so the engine can find the file again by its origin.
        /// </summary>
        internal static readonly ConditionalWeakTable<AssetManager, Dictionary<string, IAssetOrigin>> ModOrigins = new();

        internal sealed class ApplyState
        {
            /// <summary>Part of a mod joining. If it fails, the whole world goes back, so nothing is undone here (JoinRecovery).</summary>
            internal bool Joining;
            public string Owner;
            public bool ModSetChanged;
            public string Server = "not run", Client = "not run";
            public bool Partial => Server is "partial" or "applied" || Client == "partial";
            public bool WorldConfigChanged;
            public byte[] WorldConfigBytes;
            public readonly Dictionary<AssetLocation, HashSet<AssetLocation>> TypeCodes = new();
            public readonly HashSet<AssetLocation> PartialTargets = new();
        }

        public static Task<List<string>> Apply(List<AssetChange> changes, bool logFailure = true) =>
            Apply(changes, logFailure, new ApplyState());

        internal const string NotUsed = "the game does not use";

        /// <summary>
        /// The files each side takes in, and a line about those that nobody does. The game leaves the files of a mod with code
        /// out on the side that the mod is not for, and has no such mod in that side's list then. A mod without code is in both,
        /// whatever its side says.
        /// </summary>
        static (List<AssetChange> Server, List<AssetChange> Client, string Idle) BySide(List<AssetChange> changes, string owner)
        {
            bool Has(ICoreAPI api) => (api?.ModLoader as ModLoader)?.Mods.Any(m => string.Equals(m.Info?.ModID, owner, StringComparison.OrdinalIgnoreCase)) == true;
            bool server = Has(GameAccess.Server), client = Has(GameAccess.Client);
            if (string.IsNullOrEmpty(owner) || server == client) return (changes, changes, null);
            var used = server ? (ICoreAPI)GameAccess.Server : GameAccess.Client;
            // A server reads pictures and sounds as well, and shows and plays none.
            var idle = changes.Where(c => !CategoryBelongsToSide(used, c.Loc) || server && c.Loc.FirstPathPart() is ("textures" or "sounds"))
                .Select(c => c.Loc.Path).ToList();
            return (server ? changes : new(), client ? changes : new(), idle.Count == 0 ? null
                : $"{NotUsed} {string.Join(", ", idle.Take(5))}{(idle.Count > 5 ? $" and {idle.Count - 5} more" : "")}: {owner} is a mod for the {(server ? "server" : "client")} only");
        }

        internal static async Task<List<string>> Apply(List<AssetChange> changes, bool logFailure, ApplyState state)
        {
            await oneAtATime.WaitAsync();
            var serverWorld = GameAccess.ServerWorld;
            var clientWorld = GameAccess.ClientWorld;
            Pass pass = null;
            Sent sent = null;
            PatchPlan clientPatchPlan = null;
            List<AssetChange> forServer = changes, forClient = changes;
            var priorServerAssets = new Dictionary<AssetLocation, IAsset>();
            var priorClientAssets = new Dictionary<AssetLocation, IAsset>();
            try
            {
                if (GameAccess.Server == null || !GameAccess.InWorld) throw new ApiError(409, "no world is open");
                EngineAccess.Require("Live content");
                if (changes.Any(c => IsPatchFile(c.Loc))) EngineAccess.Require("Live patches");
                if (changes.Any(c => IsWorldgenAsset(c.Loc))) EngineAccess.Require("Live world generation");
                if (changes.Any(c => IsSpecialistRecipe(c.Loc))) EngineAccess.Require("Live recipes");
                await WaitForHandbookReady(changes, serverWorld, clientWorld, forceWait: state.ModSetChanged);
                (forServer, forClient, var idle) = BySide(changes, state.Owner);
                if (GameAccess.ClientWorld != null)
                {
                    try { clientPatchPlan = await GameAccess.OnClient(capi => PlanPatches(capi, forClient, state), PassWaitMs); }
                    catch { state.Client = "failed"; throw; }
                }
                // Each phase is timed, work and the wait for its thread together, so a slow change says where it went.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var times = new List<string>();
                void Lap(string phase) { times.Add($"{phase} {watch.ElapsedMilliseconds}"); watch.Restart(); }
                state.Server = "failed";
                pass = await GameAccess.OnServer(sapi => ServerTypes(sapi, forServer, state, priorServerAssets), PassWaitMs);
                if (idle != null) pass.Sent.Lines.Add(idle);
                var serverChanges = pass.EffectiveChanges ?? forServer;
                Lap("types");
                Dictionary<long, List<int>> found = null;
                int read = 0;
                if (pass.OldBlocks.Count > 0) { found = await Task.Run(() => PlacedScan.Find(pass.Chunks, pass.OldBlocks.Keys.ToHashSet(), out read)); Lap($"scan of {read} chunks"); }
                sent = await GameAccess.OnServer(sapi => ServerWorld(sapi, serverChanges, pass, found, state), PassWaitMs);
                state.Server = "applied";
                Lap("server world");
                state.Client = "failed";
                var clientChanges = clientPatchPlan?.EffectiveChanges ?? forClient;
                var lines = await GameAccess.OnClient(capi =>
                {
                    state.Client = "partial";
                    return ClientPass(capi, clientChanges, sent, state.Joining, priorClientAssets, clientPatchPlan);
                }, PassWaitMs);
                state.Client = "applied";
                if (sent.Creatures.Count > 0 || sent.RemovedCreatureCodes.Count > 0)
                    await PublishCreatures(sent, serverWorld, clientWorld);
                else
                    await BringBack(sent, serverWorld, clientWorld);
                Lap("client");
                lines.Add("ms: " + string.Join(", ", times));
                var all = sent.Lines.Concat(lines).ToList();
                if (all.Count > 0) LiveCore.Log("content live: " + string.Join("; ", all));
                return all;
            }
            catch (Exception e)
            {
                // A failed batch leaves the old bytes available to the next attempt, on disk and in both managers.
                if (!logFailure && state.Server != "not run" && !state.Joining && GameAccess.InWorld && GameAccess.ServerWorld == serverWorld && GameAccess.ClientWorld == clientWorld)
                {
                    var serverUsed = pass?.EffectiveChanges ?? forServer;
                    var clientUsed = clientPatchPlan?.EffectiveChanges;
                    bool pureSpecialist = sent?.SpecialistRollback != null &&
                        serverUsed.All(c => IsPatchFile(c.Loc) || IsSpecialistRecipe(c.Loc)) &&
                        (clientUsed == null || clientUsed.All(c => IsPatchFile(c.Loc) || IsSpecialistRecipe(c.Loc))) &&
                        sent.Items.Count == 0 && sent.Blocks.Count == 0 && sent.Creatures.Count == 0 && sent.RemovedCreatureCodes.Count == 0 &&
                        sent.BlockEntityOps.Count == 0 && sent.LightChanges.Count == 0 &&
                        sent.RecipeData == null && sent.RecipeFilesOut.Count == 0 && !sent.LangChanged;
                    bool pureAssetOnly = sent != null &&
                        serverUsed.All(c => IsPureRollbackAsset(c) || IsJson(c.Loc, "entities/")) &&
                        (clientUsed == null || clientUsed.All(c => IsPureRollbackAsset(c) || IsJson(c.Loc, "entities/"))) &&
                        sent.Items.Count == 0 && sent.Blocks.Count == 0 &&
                        sent.BlockEntityOps.Count == 0 && sent.LightChanges.Count == 0 &&
                        sent.RecipeData == null && sent.RecipeFilesOut.Count == 0 && sent.SpecialistPackets.Count == 0;
                    void RecordPartialTargets()
                    {
                        foreach (var c in serverUsed) if (!IsPatchFile(c.Loc)) state.PartialTargets.Add(c.Loc);
                        if (clientUsed != null)
                            foreach (var c in clientUsed) if (!IsPatchFile(c.Loc)) state.PartialTargets.Add(c.Loc);
                    }
                    try
                    {
                        await Task.WhenAll(
                            GameAccess.OnServer(api =>
                            {
                                if (pureSpecialist) sent.SpecialistRollback();
                                (sent ?? pass?.Sent)?.CharacterRollback?.Invoke();
                                (sent ?? pass?.Sent)?.ServerWorldConfigRollback?.Invoke();
                                (sent ?? pass?.Sent)?.WorldgenRollback?.Invoke();
                                if (pass?.ServerPatchCommitted == true) pass.ServerPatchPlan.Rollback();
                                return RestorePriorAssets((AssetManager)api.Assets, priorServerAssets);
                            }),
                            GameAccess.OnClient(api =>
                            {
                                if (pureAssetOnly && sent.ClientUndo is { } clientUndo)
                                {
                                    sent.ClientUndo = null;
                                    for (int i = clientUndo.Count - 1; i >= 0; i--) Quietly(clientUndo[i]);
                                }
                                if (sent?.ClientCharacterRollback is { } clientCharRb)
                                {
                                    sent.ClientCharacterRollback = null;
                                    clientCharRb();
                                }
                                if (sent?.ClientWorldConfigRollback is { } clientWcRb)
                                {
                                    sent.ClientWorldConfigRollback = null;
                                    clientWcRb();
                                }
                                clientPatchPlan?.Rollback();
                                bool ok = RestorePriorAssets((AssetManager)api.Assets, priorClientAssets);
                                if (priorClientAssets.Keys.Any(k => IsJson(k, "lang/")))
                                    RestoreClientTranslationsCore(api as ICoreClientAPI,
                                        (clientUsed ?? forClient).Where(c => IsJson(c.Loc, "lang/")).ToList(),
                                        sent?.LangDomains,
                                        forceAllDomains: sent != null && sent.LangChanged && sent.LangDomains == null);
                                return ok;
                            }));
                        if ((pureSpecialist || pureAssetOnly) && sent.CreaturesHalfDone != true)
                        {
                            state.Server = "rolled back";
                            state.Client = "failed";
                        }
                        else if (state.Partial)
                        {
                            RecordPartialTargets();
                        }
                    }
                    catch (Exception restore)
                    {
                        RecordPartialTargets();
                        state.Server = state.Client = "partial";
                        LiveCore.Log("could not restore live asset bytes: " + restore.Message);
                    }
                }
                if (logFailure) Failures.Add("content not applied", e);
                throw;
            }
            finally { oneAtATime.Release(); }
        }

        static bool RestorePriorAssets(AssetManager manager, Dictionary<AssetLocation, IAsset> prior)
        {
            foreach (var (loc, oldAsset) in prior)
            {
                if (oldAsset == null) RemoveAsset(manager, loc);
                else RestoreExactAsset(manager, oldAsset);
            }
            return true;
        }

        static void RestoreExactAsset(AssetManager am, IAsset asset)
        {
            am.Assets[asset.Location] = asset;
            var inCategory = Category(am, asset.Location, create: true);
            inCategory?.RemoveAll(a => a.Location.Equals(asset.Location));
            inCategory?.Add(asset);
        }

        /// <summary>Puts a file into an asset manager; true when the manager did not have it before.</summary>
        static void PutAsset(AssetManager am, AssetLocation loc, byte[] bytes, bool patched = false)
        {
            am.Assets.TryGetValue(loc, out var old);
            bool dataChanged = old == null || old.Data == null || !old.Data.AsSpan().SequenceEqual(bytes);
            bool flagChanged = old != null && old.IsPatched != patched;
            if (!dataChanged && !flagChanged) return;
            var origin = (old as Asset)?.Origin
                         ?? (ModOrigins.TryGetValue(am, out var joined) ? joined.GetValueOrDefault(loc.Domain) : null)
                         ?? am.Assets.Values.OfType<Asset>().FirstOrDefault(a => a.Location.Domain == loc.Domain)?.Origin;
            var asset = new Asset(bytes, loc, origin) { IsPatched = patched };
            am.Assets[loc] = asset;
            var inCategory = Category(am, loc, create: true);
            inCategory?.RemoveAll(a => a.Location.Equals(loc));
            inCategory?.Add(asset);
        }

        internal static void RemoveAsset(AssetManager am, AssetLocation loc)
        {
            am.Assets.Remove(loc);
            Category(am, loc, create: false)?.RemoveAll(a => a.Location.Equals(loc));
        }

        static List<IAsset> Category(AssetManager am, AssetLocation loc, bool create)
        {
            var byCategory = (IDictionary<string, List<IAsset>>)EngineAccess.Field(typeof(AssetManager), "assetsByCategory").GetValue(am);
            var code = loc.Category?.Code;
            if (code == null) return null;
            if (!byCategory.TryGetValue(code, out var list) && create) byCategory[code] = list = new List<IAsset>();
            return list;
        }

        static readonly string[] NonCollectibleLangPrefixes =
        {
            "worldconfig-", "worldattribute-",
            "characterclass-", "characterdesc-", "trait-", "charattribute-",
            "tabname-",
            "meal-"
        };

        /// <summary>Records collectible-bearing domains affected by a lang file without mistaking worldconfig/character/tab keys for game items.</summary>
        static void CollectLangSearchImpact(string fileDomain, byte[] json, HashSet<string> affectedDomains, ref bool allDomains)
        {
            if (json == null || allDomains) return;
            try
            {
                foreach (var prop in JObject.Parse(Encoding.UTF8.GetString(json).TrimStart('\uFEFF')).Properties())
                {
                    string key = prop.Name;
                    int colon = key.IndexOf(':');
                    string domain = (colon > 0 ? key[..colon] : fileDomain).ToLowerInvariant();
                    string rest = colon >= 0 ? key[(colon + 1)..] : key;
                    if (NonCollectibleLangPrefixes.Any(p => rest.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                    affectedDomains.Add(domain);
                }
            }
            catch (Exception) { allDomains = true; }   // unreadable: assume the worst, every name is redone
        }

        internal static bool IsJson(AssetLocation loc, string folder) => loc.Path.StartsWith(folder) && loc.Path.EndsWith(".json");

        static bool UsesShape(EntityProperties type, HashSet<AssetLocation> shapeKeys)
        {
            var s = type?.Client?.Shape;
            if (s == null) return false;
            if (s.Base != null && shapeKeys.Contains(s.Base)) return true;
            if (s.Alternates != null && s.Alternates.Any(a => a?.Base != null && shapeKeys.Contains(a.Base))) return true;
            if (s.Overlays != null && s.Overlays.Any(o => o?.Base != null && shapeKeys.Contains(o.Base))) return true;
            return false;
        }

        static void ClearAnimationCache(ICoreAPI api, IEnumerable<EntityProperties> types)
        {
            if (!api.ObjectCache.TryGetValue("animCache", out var obj) || obj is not IDictionary cache) return;
            var prefixes = types.Where(t => t?.Code != null).Select(t => t.Code.ToString() + "-").Distinct(StringComparer.Ordinal).ToList();
            if (prefixes.Count == 0) return;
            var remove = new List<string>();
            foreach (var key in cache.Keys.OfType<string>())
                if (prefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal))) remove.Add(key);
            foreach (var key in remove) cache.Remove(key);
        }

        internal static bool IsShaderAsset(AssetLocation loc) =>
            (loc.Path.StartsWith("shaders/", StringComparison.Ordinal) ||
             loc.Path.StartsWith("shaderincludes/", StringComparison.Ordinal)) &&
            (loc.Path.EndsWith(".vsh", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.EndsWith(".fsh", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.EndsWith(".gsh", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.EndsWith(".ash", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase));

        internal static bool IsSoundAsset(AssetLocation loc) =>
            loc.Path.StartsWith("sounds/", StringComparison.Ordinal) &&
            loc.Path.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase);

        static readonly uint[] OggCrcTable = BuildOggCrcTable();

        static uint[] BuildOggCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint r = i << 24;
                for (int bit = 0; bit < 8; bit++)
                    r = (r & 0x8000_0000u) != 0 ? (r << 1) ^ 0x04C1_1DB7u : r << 1;
                table[i] = r;
            }
            return table;
        }

        static uint ComputeOggPageCrc(ReadOnlySpan<byte> page)
        {
            uint crc = 0;
            for (int i = 0; i < page.Length; i++)
            {
                byte b = (i >= 22 && i <= 25) ? (byte)0 : page[i];
                crc = (crc << 8) ^ OggCrcTable[((crc >> 24) & 0xFF) ^ b];
            }
            return crc;
        }

        static bool HasVorbisMagic(byte[] packet, byte type, int minLen) =>
            packet != null && packet.Length >= minLen && packet[0] == type &&
            packet[1] == (byte)'v' && packet[2] == (byte)'o' && packet[3] == (byte)'r' &&
            packet[4] == (byte)'b' && packet[5] == (byte)'i' && packet[6] == (byte)'s';

        /// <summary>
        /// Verifies RFC 3533 Ogg page framing, CRC-32, and all 3 Vorbis header packets strictly before invoking
        /// <see cref="Vintagestory.Client.NoObf.OggDecoder.OggToWav"/>, which loops infinitely on EOF inside its
        /// header loop or non-Vorbis page-0 inputs.
        /// </summary>
        internal static void ValidateOggVorbisHeaders(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 58)
                throw new InvalidDataException("Not an Ogg Vorbis bitstream (file too short).");

            var packets = new List<byte[]>(3);
            var curPacket = new List<byte>(256);
            int pos = 0, serial = 0, pageIndex = 0;

            while (packets.Count < 3)
            {
                if (pos + 27 > bytes.Length)
                    throw new InvalidDataException("Truncated Ogg stream before all Vorbis headers completed.");
                if (bytes[pos] != (byte)'O' || bytes[pos + 1] != (byte)'g' ||
                    bytes[pos + 2] != (byte)'g' || bytes[pos + 3] != (byte)'S' || bytes[pos + 4] != 0)
                    throw new InvalidDataException("Invalid Ogg page signature or stream version.");

                byte headerType = bytes[pos + 5];
                int pageSerial = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 14, 4));
                if (pageIndex == 0)
                {
                    if ((headerType & 0x02) == 0 || (headerType & 0x01) != 0)
                        throw new InvalidDataException("Invalid first Ogg page flags.");
                    serial = pageSerial;
                }
                else
                {
                    if (pageSerial != serial)
                        throw new InvalidDataException("Unexpected Ogg serial number in Vorbis header.");
                    if (((headerType & 0x01) != 0) != (curPacket.Count > 0))
                        throw new InvalidDataException("Inconsistent Ogg packet continuation flag in Vorbis header.");
                }

                int segCount = bytes[pos + 26];
                if (pos + 27 + segCount > bytes.Length)
                    throw new InvalidDataException("Truncated Ogg segment table.");
                int bodyLen = 0;
                for (int s = 0; s < segCount; s++) bodyLen += bytes[pos + 27 + s];
                int pageEnd = pos + 27 + segCount + bodyLen;
                if (pageEnd > bytes.Length)
                    throw new InvalidDataException("Truncated Ogg page payload.");
                if (pageIndex == 0 && pageEnd > 4096)
                    throw new InvalidDataException("Initial Ogg header page exceeds decoder buffer size.");

                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 22, 4));
                uint actualCrc = ComputeOggPageCrc(bytes.AsSpan(pos, pageEnd - pos));
                if (actualCrc != expectedCrc)
                    throw new InvalidDataException("Corrupt Ogg header page checksum.");

                int dataOffset = pos + 27 + segCount;
                for (int s = 0; s < segCount && packets.Count < 3; s++)
                {
                    int segLen = bytes[pos + 27 + s];
                    if (segLen > 0)
                    {
                        curPacket.AddRange(new ArraySegment<byte>(bytes, dataOffset, segLen));
                        dataOffset += segLen;
                    }
                    if (segLen < 255)
                    {
                        packets.Add(curPacket.ToArray());
                        curPacket.Clear();
                    }
                }

                pos = pageEnd;
                pageIndex++;
            }

            var id = packets[0];
            if (!HasVorbisMagic(id, 1, 30) || id.Length != 30)
                throw new InvalidDataException("Missing or malformed Vorbis identification header.");
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(id.AsSpan(7, 4));
            int channels = id[11];
            int rate = BinaryPrimitives.ReadInt32LittleEndian(id.AsSpan(12, 4));
            if (version != 0 || channels is < 1 or > 2 || rate <= 0 || (id[29] & 1) == 0)
                throw new InvalidDataException("Unsupported Vorbis stream parameters.");
            if (!HasVorbisMagic(packets[1], 3, 7))
                throw new InvalidDataException("Missing Vorbis comment header.");
            if (!HasVorbisMagic(packets[2], 5, 8))
                throw new InvalidDataException("Missing Vorbis setup header.");
        }

        static void ValidateSoundBytes(AssetLocation loc, byte[] bytes)
        {
            ValidateOggVorbisHeaders(bytes);
            using var ms = new MemoryStream(bytes, writable: false);
            var decoded = new Vintagestory.Client.NoObf.OggDecoder().OggToWav(ms, new Asset(bytes, loc, null));
            if (decoded?.Pcm == null || decoded.Pcm.Length == 0 || decoded.Channels is < 1 or > 2 || decoded.Rate <= 0)
                throw new InvalidDataException("Invalid or empty Ogg Vorbis audio data.");
        }

        static bool IsPureRollbackAsset(AssetChange c) =>
            IsPatchFile(c.Loc) || IsJson(c.Loc, "config/") || IsShaderAsset(c.Loc) || IsSoundAsset(c.Loc) || IsJson(c.Loc, "lang/") || IsWorldgenAsset(c.Loc);

        internal static bool IsCharacterConfig(AssetLocation loc) =>
            loc != null && loc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            (loc.Path.Equals("config/traits.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.StartsWith("config/traits/", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.Equals("config/characterclasses.json", StringComparison.OrdinalIgnoreCase) ||
             loc.Path.StartsWith("config/characterclasses/", StringComparison.OrdinalIgnoreCase));

        static JToken FieldIgnoreCase(JObject jo, string name) =>
            jo?.GetValue(name, StringComparison.OrdinalIgnoreCase);

        static void ValidateCharacterConfigJson(AssetLocation loc, byte[] bytes)
        {
            var token = JsonUtil.ToObject<JToken>(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), loc.Domain);
            var objects = token is JArray arr ? arr.Cast<JObject>().ToArray()
                : token is JObject single ? new[] { single }
                : throw new FormatException("Character config must be a JSON object or non-empty array.");
            if (objects.Length == 0)
                throw new FormatException("Character config array cannot be empty.");

            bool isTrait = loc.Path.Equals("config/traits.json", StringComparison.OrdinalIgnoreCase) ||
                           loc.Path.StartsWith("config/traits/", StringComparison.OrdinalIgnoreCase);
            foreach (var jo in objects)
            {
                if (jo == null) throw new FormatException("Null entry in character config.");
                if (FieldIgnoreCase(jo, "code") is not JValue { Type: JTokenType.String } codeVal || string.IsNullOrWhiteSpace(codeVal.Value<string>()))
                    throw new FormatException("Character config entry is missing a non-empty 'code'.");

                if (isTrait)
                {
                    if (FieldIgnoreCase(jo, "type") is { } typeTok)
                    {
                        string t = typeTok.ToString();
                        if (!string.Equals(t, "positive", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(t, "negative", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(t, "mixed", StringComparison.OrdinalIgnoreCase))
                            throw new FormatException($"Unknown trait type '{t}'.");
                    }
                    if (FieldIgnoreCase(jo, "attributes") is not JObject attrs)
                        throw new FormatException("Trait is missing an 'attributes' object.");
                    foreach (var prop in attrs.Properties())
                        if (prop.Value is not JValue { Type: JTokenType.Integer or JTokenType.Float })
                            throw new FormatException($"Trait attribute '{prop.Name}' must be numeric.");
                }
                else
                {
                    var enabledTok = FieldIgnoreCase(jo, "enabled");
                    if (enabledTok != null && enabledTok is not JValue { Type: JTokenType.Boolean })
                        throw new FormatException("Character class 'enabled' must be a boolean.");
                    if (enabledTok != null && !enabledTok.Value<bool>()) continue;

                    if (FieldIgnoreCase(jo, "traits") is not JArray traitArr)
                        throw new FormatException("Character class is missing a 'traits' array.");
                    foreach (var t in traitArr)
                        if (t is not JValue { Type: JTokenType.String } tv || string.IsNullOrWhiteSpace(tv.Value<string>()))
                            throw new FormatException("Character class 'traits' entries must be non-empty strings.");

                    if (FieldIgnoreCase(jo, "gear") is not JArray gearArr)
                        throw new FormatException("Character class is missing a 'gear' array.");
                    foreach (var g in gearArr)
                        if (g is not JObject go || FieldIgnoreCase(go, "code") is not JValue { Type: JTokenType.String } gc || string.IsNullOrWhiteSpace(gc.Value<string>()))
                            throw new FormatException("Character class 'gear' entries must be objects with a non-empty 'code'.");
                }
            }
        }

        internal static void RefreshCharacterDialogs(ICoreAPI api, IList activeClasses = null)
        {
            if (api is not ICoreClientAPI) return;
            var cs = api.ModLoader.GetModSystem("Vintagestory.GameContent.CharacterSystem");
            if (cs == null) return;
            var t = cs.GetType();
            activeClasses ??= EngineAccess.Field(t, "characterClasses")?.GetValue(cs) as IList;
            if (EngineAccess.Field(t, "createCharDlg")?.GetValue(cs) is GuiDialog createDlg && createDlg.IsOpened())
            {
                var idxField = EngineAccess.Field(createDlg.GetType(), "currentClassIndex");
                if (idxField != null && activeClasses is { Count: > 0 })
                {
                    int cur = (int)idxField.GetValue(createDlg);
                    if (cur < 0 || cur >= activeClasses.Count) idxField.SetValue(createDlg, 0);
                }
                EngineAccess.Method(createDlg.GetType(), "ComposeGuis")?.Invoke(createDlg, null);
            }
            if (EngineAccess.Field(t, "charDlg")?.GetValue(cs) is GuiDialog charDlg && charDlg.IsOpened())
                EngineAccess.Method(charDlg.GetType(), "ComposeGuis")?.Invoke(charDlg, null);
        }

        internal static bool ReloadCharacterSystem(ICoreAPI api, bool isServer, AssetLocation errorLoc, out Action rollback)
        {
            rollback = null;
            var cs = api.ModLoader.GetModSystem("Vintagestory.GameContent.CharacterSystem");
            if (cs == null) return false;

            var t = cs.GetType();
            var traitsField = EngineAccess.Field(t, "traits");
            var classesField = EngineAccess.Field(t, "characterClasses");
            var traitsDictField = EngineAccess.Field(t, "TraitsByCode");
            var classesDictField = EngineAccess.Field(t, "characterClassesByCode");
            var loadMethod = EngineAccess.Method(t, "loadCharacterClasses");
            var applyMethod = EngineAccess.Method(t, "applyTraitAttributes");
            if (traitsField == null || classesField == null || traitsDictField == null || classesDictField == null || loadMethod == null || applyMethod == null)
                return false;

            var oldTraits = traitsField.GetValue(cs);
            var oldClasses = classesField.GetValue(cs);
            var traitsDict = (IDictionary)traitsDictField.GetValue(cs);
            var classesDict = (IDictionary)classesDictField.GetValue(cs);
            var savedTraitsMap = traitsDict.Keys.Cast<object>().ToDictionary(k => k, k => traitsDict[k]);
            var savedClassesMap = classesDict.Keys.Cast<object>().ToDictionary(k => k, k => classesDict[k]);

            void ReapplyOnlinePlayers(IDictionary activeClassesByCode)
            {
                IEnumerable<EntityPlayer> players = isServer
                    ? api.World.AllOnlinePlayers.Select(p => p?.Entity).Where(e => e != null)
                    : ((api as ICoreClientAPI)?.World?.Player?.Entity is { } ce ? new[] { ce } : Array.Empty<EntityPlayer>());
                foreach (var eplayer in players)
                {
                    string cc = eplayer.WatchedAttributes?.GetString("characterClass", null);
                    if (string.IsNullOrEmpty(cc)) continue;
                    if (!activeClassesByCode.Contains(cc))
                        throw new FormatException($"Active player character class '{cc}' is missing or disabled.");
                    applyMethod.Invoke(cs, new object[] { eplayer });
                }
            }

            void RefreshClientDialogs(IList activeClasses) => RefreshCharacterDialogs(api, activeClasses);

            void Restore()
            {
                traitsField.SetValue(cs, oldTraits);
                classesField.SetValue(cs, oldClasses);
                traitsDict.Clear();
                foreach (var (k, v) in savedTraitsMap) traitsDict[k] = v;
                classesDict.Clear();
                foreach (var (k, v) in savedClassesMap) classesDict[k] = v;
                Quietly(() => ReapplyOnlinePlayers(classesDict));
                Quietly(() => RefreshClientDialogs((IList)oldClasses));
            }

            try
            {
                traitsDict.Clear();
                classesDict.Clear();
                loadMethod.Invoke(cs, null);

                FieldInfo traitAttrsField = null;
                foreach (DictionaryEntry entry in traitsDict)
                {
                    if (entry.Value == null) continue;
                    traitAttrsField ??= EngineAccess.Field(entry.Value.GetType(), "Attributes");
                    if (traitAttrsField?.GetValue(entry.Value) == null)
                        throw new FormatException($"Trait '{entry.Key}' is missing 'attributes'.");
                }

                var currentClasses = (IList)classesField.GetValue(cs);
                if (currentClasses.Count == 0)
                    throw new FormatException("No enabled character classes remain.");

                FieldInfo clsCodeField = null, clsTraitsField = null, clsGearField = null;
                foreach (var cls in currentClasses)
                {
                    if (cls == null) continue;
                    clsCodeField ??= EngineAccess.Field(cls.GetType(), "Code");
                    clsTraitsField ??= EngineAccess.Field(cls.GetType(), "Traits");
                    clsGearField ??= EngineAccess.Field(cls.GetType(), "Gear");
                    string clsCode = clsCodeField?.GetValue(cls) as string;
                    if (string.IsNullOrWhiteSpace(clsCode))
                        throw new FormatException("Character class has empty code.");
                    if (clsTraitsField?.GetValue(cls) is not string[] clsTraits)
                        throw new FormatException($"Character class '{clsCode}' is missing a 'traits' array.");
                    if (clsGearField?.GetValue(cls) == null)
                        throw new FormatException($"Character class '{clsCode}' is missing a 'gear' array.");
                    foreach (var tc in clsTraits)
                        if (string.IsNullOrWhiteSpace(tc) || !traitsDict.Contains(tc))
                            throw new FormatException($"Character class '{clsCode}' references unknown trait '{tc}'.");
                }

                ReapplyOnlinePlayers(classesDict);
                RefreshClientDialogs(currentClasses);
            }
            catch (Exception e)
            {
                Restore();
                throw new Failures.FileError(errorLoc?.ToString() ?? "config/characterclasses.json", e.InnerException ?? e);
            }

            rollback = Restore;
            return true;
        }

        internal static ModWorldConfiguration ParseWorldConfig(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                throw new FormatException("worldconfig.json is empty.");
            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            var wc = Newtonsoft.Json.JsonConvert.DeserializeObject<ModWorldConfiguration>(text);
            if (wc?.WorldConfigAttributes == null)
                throw new FormatException("worldconfig.json must declare a 'worldConfigAttributes' array.");
            wc.PlayStyles ??= Array.Empty<PlayStyle>();
            return wc;
        }

        internal static List<string> SeedMissingWorldConfigDefaults(ITreeAttribute config, ModWorldConfiguration wc)
        {
            var added = new List<string>();
            if (config == null || wc?.WorldConfigAttributes == null) return added;
            foreach (var attr in wc.WorldConfigAttributes)
            {
                if (attr == null || string.IsNullOrWhiteSpace(attr.Code) || config.HasAttribute(attr.Code)) continue;
                var val = attr.TypedDefault;
                switch (attr.DataType)
                {
                    case EnumDataType.Bool:
                        config.SetBool(attr.Code, val is bool b && b);
                        break;
                    case EnumDataType.DoubleInput:
                    case EnumDataType.DoubleRange:
                        config.SetDouble(attr.Code, val is double d ? d : 0d);
                        break;
                    case EnumDataType.IntInput:
                    case EnumDataType.IntRange:
                        config.SetInt(attr.Code, val is int n ? n : 0);
                        break;
                    case EnumDataType.String:
                    case EnumDataType.DropDown:
                    case EnumDataType.StringRange:
                        config.SetString(attr.Code, val?.ToString() ?? attr.Default ?? "");
                        break;
                }
                added.Add(attr.Code);
            }
            return added;
        }

        static bool OnlyForClient(string modId) => (GameAccess.Client?.ModLoader as ModLoader)?.Mods
            .Any(m => m.Info?.Side == EnumAppSide.Client && string.Equals(m.Info.ModID, modId, StringComparison.OrdinalIgnoreCase)) == true;

        internal static Action ApplyModWorldConfig(ICoreAPI api, string modId, ModWorldConfiguration next, bool updateScreenManager)
        {
            if (api == null || string.IsNullOrWhiteSpace(modId))
                throw new InvalidOperationException("Cannot update world configuration without a mod ID.");
            var loader = (ModLoader)api.ModLoader;
            var mc = loader.Mods.OfType<ModContainer>().FirstOrDefault(m => string.Equals(m.Info?.ModID, modId, StringComparison.OrdinalIgnoreCase));
            // A mod for the client only is not on the server's list, and its options still belong to the world.
            if (mc == null && !updateScreenManager && !OnlyForClient(modId))
                throw new InvalidOperationException($"Mod '{modId}' is not loaded on the {api.Side}.");
            var setter = EngineAccess.PropertySetter(typeof(Mod), nameof(Mod.WorldConfig))
                ?? throw new MissingMethodException("Mod.WorldConfig setter unavailable.");

            var oldCfg = mc?.WorldConfig;
            if (mc != null) setter.Invoke(mc, new object[] { next });

            ModContainer verifiedMc = null;
            ModWorldConfiguration oldVerifiedCfg = null;
            if (updateScreenManager)
            {
                var cpType = EngineAccess.TypeByName("Vintagestory.Client.ClientProgram");
                var sm = cpType == null ? null : EngineAccess.Field(cpType, "screenManager")?.GetValue(null);
                var verified = sm == null ? null : EngineAccess.Field(sm.GetType(), "verifiedMods")?.GetValue(sm) as IEnumerable<ModContainer>;
                verifiedMc = verified?.FirstOrDefault(m => string.Equals(m.Info?.ModID, modId, StringComparison.OrdinalIgnoreCase));
                if (verifiedMc != null && !ReferenceEquals(verifiedMc, mc))
                {
                    oldVerifiedCfg = verifiedMc.WorldConfig;
                    setter.Invoke(verifiedMc, new object[] { next });
                }
            }

            var worldConfig = api.World?.Config;
            var addedKeys = SeedMissingWorldConfigDefaults(worldConfig, next);
            return () =>
            {
                if (mc != null) setter.Invoke(mc, new object[] { oldCfg });
                if (verifiedMc != null && !ReferenceEquals(verifiedMc, mc))
                    setter.Invoke(verifiedMc, new object[] { oldVerifiedCfg });
                if (worldConfig != null)
                    foreach (var key in addedKeys) worldConfig.RemoveAttribute(key);
            };
        }

        // ------------------------------------------------------------------ server

        /// <summary>First half on the server thread: assets, and each type file to the types on their ids.</summary>
        static Pass ServerTypes(ICoreServerAPI sapi, List<AssetChange> changes, ApplyState state, Dictionary<AssetLocation, IAsset> priorServerAssets)
        {
            var server = (ServerMain)GameAccess.ServerWorld;
            var am = (AssetManager)sapi.Assets;
            var pass = new Pass();
            var sent = pass.Sent;
            var serverPlan = PlanPatches(sapi, changes, state);
            var savedFiles = changes.Where(c => !c.Deleted).Select(c => c.Loc).ToHashSet();
            changes = serverPlan.EffectiveChanges;
            pass.EffectiveChanges = changes;
            pass.ServerPatchPlan = serverPlan;
            int patchedCount = changes.Count(c => c.IsPatchedTarget || (c.Patched && !IsPatchFile(c.Loc)));
            if (patchedCount > 0) sent.Lines.Add($"patches updated {patchedCount} target{(patchedCount == 1 ? "" : "s")}");
            CheckSpecialistOwnership(sapi, server, changes, state);
            foreach (var c in changes)
            {
                var cat = AssetCategory.FromCode(c.Loc.FirstPathPart());
                if (cat != null && (cat.SideType & EnumAppSide.Server) == 0) continue;
                priorServerAssets.TryAdd(c.Loc, am.Assets.GetValueOrDefault(c.Loc));
                if (!c.Deleted && (IsJson(c.Loc, "lang/") || IsJson(c.Loc, "shapes/")))
                    try
                    {
                        var text = Encoding.UTF8.GetString(c.New).TrimStart('\uFEFF');
                        JObject.Parse(text);
                        if (IsJson(c.Loc, "shapes/") && JsonUtil.ToObject<Shape>(text, c.Loc.Domain) == null)
                            throw new FormatException("Shape file did not deserialize.");
                    }
                    catch (Exception e) { throw new Failures.FileError(c.Loc.ToString(), e); }
                if (!c.Deleted && IsSoundAsset(c.Loc))
                    try { ValidateSoundBytes(c.Loc, c.New); }
                    catch (Exception e) { throw new Failures.FileError(c.Loc.ToString(), e); }
                if (!c.Deleted && IsCharacterConfig(c.Loc))
                    try { ValidateCharacterConfigJson(c.Loc, c.New); }
                    catch (Exception e) { throw new Failures.FileError(c.Loc.ToString(), e); }
                if (c.Deleted) RemoveAsset(am, c.Loc);
                else PutAsset(am, c.Loc, c.New, c.Patched);
                if (!IsJson(c.Loc, "lang/")) continue;
                sent.LangChanged = true;
                bool all = sent.LangDomains == null;
                if (!all)
                {
                    CollectLangSearchImpact(c.Loc.Domain, c.Old, sent.LangDomains, ref all);
                    CollectLangSearchImpact(c.Loc.Domain, c.New, sent.LangDomains, ref all);
                    if (all) sent.LangDomains = null;
                }
            }
            if (sent.LangChanged) sent.Lines.Add("names updated");
            var configChanges = changes.Where(c => IsJson(c.Loc, "config/")).ToList();
            if (configChanges.Count > 0)
                sent.Lines.Add(configChanges.All(c => c.Deleted)
                    ? "config assets removed for new reads; cached settings are owned by the mod"
                    : "config assets updated for new reads; cached settings are owned by the mod");

            var loader = sapi.ModLoader.GetModSystem("Vintagestory.ServerMods.NoObf.ModRegistryObjectTypeLoader");
            ReadCreatures(sapi, changes, loader, sent, state, savedFiles);
            var items = pass.Items;
            var blocks = pass.Blocks;
            var oldItems = pass.OldItems;
            var oldBlocks = pass.OldBlocks;
            var newBlocks = new List<Block>();
            var newItems = new List<Item>();

            // Every type file is read before anything changes, so a broken file stops the change with the game
            // as it was. Items first: blocks may drop them.
            var itemFiles = changes.Where(c => IsJson(c.Loc, "itemtypes/")).Select(c => (
                c.Loc,
                Now: c.Deleted ? new List<Item>() : Expand(sapi, loader, "Vintagestory.ServerMods.NoObf.ItemType", c.Loc, c.New)
                    .Select(t => (Item)EngineAccess.Method(t.GetType(), "CreateItem").Invoke(t, new object[] { sapi })).ToList(),
                Gone: OldCodes(sapi, loader, "Vintagestory.ServerMods.NoObf.ItemType", c).ToList())).ToList();
            var blockFiles = changes.Where(c => IsJson(c.Loc, "blocktypes/")).Select(c => (
                c.Loc,
                Now: c.Deleted ? new List<Block>() : Expand(sapi, loader, "Vintagestory.ServerMods.NoObf.BlockType", c.Loc, c.New)
                    .Select(t => (Block)EngineAccess.Method(t.GetType(), "CreateBlock").Invoke(t, new object[] { sapi })).ToList(),
                Gone: OldCodes(sapi, loader, "Vintagestory.ServerMods.NoObf.BlockType", c).ToList())).ToList();

            // A retry may rename or delete a type that only made it onto one side.
            void Remember(AssetLocation file, IEnumerable<AssetLocation> codes, List<AssetLocation> gone)
            {
                if (!state.TypeCodes.TryGetValue(file, out var previous)) state.TypeCodes[file] = previous = new();
                gone.AddRange(previous);
                previous.UnionWith(codes);
                state.Server = "partial";
            }
            foreach (var file in itemFiles) Remember(file.Loc, file.Now.Select(i => i.Code), file.Gone);
            foreach (var file in blockFiles) Remember(file.Loc, file.Now.Select(b => b.Code), file.Gone);
            List<CollectibleObject> touched;
            static HashSet<AssetLocation> Gone(IEnumerable<(List<AssetLocation> Gone, IEnumerable<AssetLocation> Now)> files) =>
                files.SelectMany(f => f.Gone).Except(files.SelectMany(f => f.Now)).ToHashSet();
            bool HasItem(AssetLocation c) => server.ItemsByCode.TryGetValue(c, out var i) && !i.IsMissing;
            bool HasBlock(AssetLocation c) => server.BlocksByCode.TryGetValue(c, out var b) && !b.IsMissing;
            var itemPassage = Renames(sapi, ItemNames, itemFiles.SelectMany(f => f.Now).Select(i => i.Code), server.ItemsByCode.Keys, HasItem,
                Gone(itemFiles.Select(f => (f.Gone, f.Now.Select(i => i.Code))).ToList()), c => server.ItemsByCode.GetValueOrDefault(c)?.IsMissing == true);
            var blockPassage = Renames(sapi, BlockNames, blockFiles.SelectMany(f => f.Now).Select(b => b.Code), server.BlocksByCode.Keys, HasBlock,
                Gone(blockFiles.Select(f => (f.Gone, f.Now.Select(b => b.Code))).ToList()), c => server.BlocksByCode.GetValueOrDefault(c)?.IsMissing == true);
            var (movedItems, movedBlocks) = (itemPassage.From, blockPassage.From);
            // As the engine does at startup for a code the save has and the assets do not: the id keeps a
            // placeholder, so stacks and copies of it survive and come back when the file does.
            static Item MissingItem(AssetLocation code, int id) => new()
            {
                Textures = new Dictionary<string, CompositeTexture> { ["all"] = new CompositeTexture(new AssetLocation("unknown")) },
                IsMissing = true, Code = code, ItemId = id,
            };
            static Block MissingBlock(AssetLocation code, int id) => new()
            {
                Textures = new FastSmallDictionary<string, CompositeTexture>("all", new CompositeTexture(new AssetLocation("unknown"))),
                Code = code, BlockId = id, DrawType = EnumDrawType.Cube, MatterState = EnumMatterState.Solid,
                IsMissing = true, Replaceable = 1, Sounds = new BlockSounds(),
            };
            try
            {
                foreach (var (_, now, gone) in itemFiles)
                {
                    foreach (var item in now)
                    {
                        if (movedItems.TryGetValue(item.Code, out var old) && server.ItemsByCode.TryGetValue(old, out var was))
                        {
                            var once = server.ItemsByCode.GetValueOrDefault(item.Code);   // the world had one of the new name before
                            item.ItemId = was.ItemId;
                            Replace(server.Items, server.ItemsByCode, was, item, oldItems);
                            server.ItemsByCode.Remove(old);
                            newItems.Add(item);
                            if (once != null)
                            {
                                // Two numbers cannot have one name. That deleted one is told apart by the name that is free now.
                                var other = MissingItem(old, once.ItemId);
                                Replace(server.Items, server.ItemsByCode, once, other, oldItems);
                                items.Add(other);
                                newItems.Add(other);
                            }
                            sent.RenamedItems[old] = item.Code;
                            sent.Lines.Add($"item {old} is now {item.Code} (id {item.ItemId}; every stack of it goes on)");
                        }
                        else if (server.ItemsByCode.TryGetValue(item.Code, out var had))
                        {
                            item.ItemId = had.ItemId;
                            Replace(server.Items, server.ItemsByCode, had, item, oldItems);
                            sent.Lines.Add(had.IsMissing ? $"item {item.Code} back on its old id {item.ItemId}" : $"changed item {item.Code} (id {item.ItemId})");
                        }
                        else
                        {
                            sapi.RegisterItem(item);
                            newItems.Add(item);
                            sent.Lines.Add($"added item {item.Code} (id {item.ItemId})");
                        }
                        items.Add(item);
                    }
                    foreach (var code in gone.Except(now.Select(i => i.Code)).Where(c => !movedItems.ContainsValue(c)))
                    {
                        if (!server.ItemsByCode.TryGetValue(code, out var had) || had.IsMissing) continue;
                        var placeholder = MissingItem(had.Code, had.ItemId);
                        Replace(server.Items, server.ItemsByCode, had, placeholder, oldItems);
                        items.Add(placeholder);
                        sent.Lines.Add($"removed item {code} (id {had.ItemId} keeps a placeholder)");
                    }
                }
                foreach (var (_, now, gone) in blockFiles)
                {
                    foreach (var block in now)
                    {
                        if (movedBlocks.TryGetValue(block.Code, out var old) && server.BlocksByCode.TryGetValue(old, out var was))
                        {
                            var once = server.BlocksByCode.GetValueOrDefault(block.Code);
                            block.BlockId = was.BlockId;
                            block.Sounds ??= new BlockSounds();
                            Replace(server.Blocks, server.BlocksByCode, was, block, oldBlocks);
                            server.BlocksByCode.Remove(old);
                            newBlocks.Add(block);
                            if (once != null)
                            {
                                var other = MissingBlock(old, once.BlockId);
                                Replace(server.Blocks, server.BlocksByCode, once, other, oldBlocks);
                                blocks.Add(other);
                                newBlocks.Add(other);
                            }
                            sent.RenamedBlocks[old] = block.Code;
                            sent.Lines.Add($"block {old} is now {block.Code} (id {block.BlockId}; every placed copy and stack goes on)");
                        }
                        else if (server.BlocksByCode.TryGetValue(block.Code, out var had))
                        {
                            block.BlockId = had.BlockId;
                            block.Sounds ??= new BlockSounds();   // RegisterBlock does this for new blocks
                            Replace(server.Blocks, server.BlocksByCode, had, block, oldBlocks);
                            sent.Lines.Add(had.IsMissing ? $"block {block.Code} back on its old id {block.BlockId}" : $"changed block {block.Code} (id {block.BlockId})");
                        }
                        else
                        {
                            sapi.RegisterBlock(block);
                            newBlocks.Add(block);
                            sent.Lines.Add($"added block {block.Code} (id {block.BlockId})");
                        }
                        blocks.Add(block);
                    }
                    foreach (var code in gone.Except(now.Select(b => b.Code)).Where(c => !movedBlocks.ContainsValue(c)))
                    {
                        if (!server.BlocksByCode.TryGetValue(code, out var had) || had.IsMissing) continue;
                        var placeholder = MissingBlock(had.Code, had.BlockId);
                        Replace(server.Blocks, server.BlocksByCode, had, placeholder, oldBlocks);
                        blocks.Add(placeholder);
                        sent.Lines.Add($"removed block {code} (id {had.BlockId} keeps a placeholder; placed copies stay)");
                    }
                }

                touched = items.Cast<CollectibleObject>().Concat(blocks).ToList();
                if (touched.Count > 0)
                {
                    // As ServerSystemBlockSimulation.OnLoadAssets, then OnBeginModsAndConfigReady, does at startup.
                    server.LoadCollectibles(server.Items, server.Blocks);
                    foreach (var c in touched) ResolveOnServer(server, c);
                    AttachSurvivalBlockBehaviors(sapi, blocks);
                    foreach (var c in touched) c.OnLoadedNative(sapi);
                }
                if (changes.FirstOrDefault(c => IsCharacterConfig(c.Loc)) is { } charCfg &&
                    ReloadCharacterSystem(sapi, isServer: true, charCfg.Loc, out var charRollback))
                {
                    sent.CharacterRollback = charRollback;
                    sent.Lines.Add("character classes/traits reloaded");
                }
                if (state.WorldConfigChanged)
                {
                    var parsedWc = state.WorldConfigBytes != null ? ParseWorldConfig(state.WorldConfigBytes) : null;
                    sent.ServerWorldConfigRollback = ApplyModWorldConfig(sapi, state.Owner, parsedWc, updateScreenManager: false);
                    sent.WorldConfigChanged = true;
                    sent.NewWorldConfig = parsedWc;
                    sent.WorldConfigModId = state.Owner;
                    sent.Lines.Add(parsedWc != null ? "server world config updated" : "server world config removed");
                }
                var wgChanges = changes.Where(c => IsWorldgenAsset(c.Loc)).ToList();
                if (wgChanges.Count > 0 && ReloadWorldgen(sapi, server, wgChanges, changes, out var wgRollback, out var wgSummary))
                {
                    sent.WorldgenRollback = wgRollback;
                    sent.Lines.Add(wgSummary);
                }
                if (touched.Count > 0)
                {
                    StoreIds(server, newBlocks, newItems);
                    Went(server, itemPassage, HasItem);
                    Went(server, blockPassage, HasBlock);
                    foreach (var (old, now) in HadNames(sapi, ItemNames, items.Where(i => !i.IsMissing).Select(i => i.Code).ToList()).Where(n => !server.ItemsByCode.ContainsKey(n.Old))) sent.RenamedItems.TryAdd(old, now);
                    foreach (var (old, now) in HadNames(sapi, BlockNames, blocks.Where(b => !b.IsMissing).Select(b => b.Code).ToList()).Where(n => !server.BlocksByCode.ContainsKey(n.Old))) sent.RenamedBlocks.TryAdd(old, now);
                    // The old types go only once the new ones work.
                    foreach (var old in oldItems.Values.Cast<CollectibleObject>().Concat(oldBlocks.Values)) Quietly(() => old.OnUnloaded(sapi));
                }
            }
            catch
            {
                Quietly(() => sent.WorldgenRollback?.Invoke());
                Quietly(() => sent.ServerWorldConfigRollback?.Invoke());
                Quietly(() => sent.CharacterRollback?.Invoke());
                // A type that failed to load puts every replaced type back; a type added on a new id stays unused.
                foreach (var code in sent.RenamedItems.Values) server.ItemsByCode.Remove(code);
                foreach (var code in sent.RenamedBlocks.Values) server.BlocksByCode.Remove(code);
                foreach (var (id, had) in oldItems) { server.Items[id] = had; server.ItemsByCode[had.Code] = had; }
                foreach (var (id, had) in oldBlocks) { server.Blocks[id] = had; server.BlocksByCode[had.Code] = had; }
                throw;
            }
            sent.ReplacedBlockIds.UnionWith(oldBlocks.Keys);
            sent.ReplacedItemIds.UnionWith(oldItems.Keys);
            pass.Touched = touched;
            if (oldBlocks.Count > 0) pass.Chunks = PlacedScan.Loaded(sapi);
            serverPlan.Commit();
            pass.ServerPatchCommitted = true;
            return pass;
        }

        /// <summary>Second half on the server thread, after the chunk scan: what the world already holds, recipes, packets.</summary>
        static Sent ServerWorld(ICoreServerAPI sapi, List<AssetChange> changes, Pass pass, Dictionary<long, List<int>> found, ApplyState state)
        {
            var server = (ServerMain)GameAccess.ServerWorld;
            var sent = pass.Sent;
            var (items, blocks, oldItems, oldBlocks, touched) = (pass.Items, pass.Blocks, pass.OldItems, pass.OldBlocks, pass.Touched);

            // What was already in the world: placed copies, then every stack.
            if (oldBlocks.Count > 0) ApplyToPlaced(sapi, server, pass, found ?? new());
            if (oldBlocks.Count + oldItems.Count > 0)
            {
                Repoint(server, sapi.World.AllOnlinePlayers, sapi.World.LoadedEntities.Values,
                        (pass.Chunks ?? PlacedScan.Loaded(sapi)).Select(c => c.Chunk), sent.ReplacedBlockIds, sent.ReplacedItemIds);
            }

            // Grid recipes: a changed or deleted file's recipes go, its new ones come.
            var gridFiles = changes.Where(c => IsJson(c.Loc, "recipes/grid/")).ToList();
            // Validate the entire replacement set before touching the registry. A previous attempt
            // may have registered even an added file on the server before the client failed.
            var fresh = LoadGridRecipes(sapi, gridFiles.Where(c => !c.Deleted).Select(c => (c.Loc, c.New)).ToList());
            sent.RecipeFilesOut.UnionWith(gridFiles.Select(c => c.Loc));
            if (gridFiles.Count > 0) state.Server = "partial";
            int gone = RemoveRecipes(server, sent.RecipeFilesOut);
            foreach (var recipe in fresh) sapi.RegisterCraftingRecipe(recipe);
            if (fresh.Count > 0)
            {
                new RecipeRegistryGeneric<GridRecipe>(fresh).ToBytes(server, out sent.RecipeData, out sent.RecipeCount);
                sent.Lines.Add($"{fresh.Count} grid recipe{(fresh.Count == 1 ? "" : "s")} in ({string.Join(", ", fresh.Select(r => r.Name).Distinct())})");
            }
            if (gone > 0) sent.Lines.Add($"{gone} old grid recipe{(gone == 1 ? "" : "s")} out");
            ApplySpecialistRecipesServer(sapi, server, changes, sent, state);
            if (oldBlocks.Count + oldItems.Count > 0) RepointRecipes(server, sent.ReplacedBlockIds, sent.ReplacedItemIds);

            foreach (var i in items) sent.Items.Add(ItemTypeNet.GetItemTypePacket(i, sapi.ClassRegistry));
            foreach (var b in blocks) sent.Blocks.Add(BlockTypeNet.GetBlockTypePacket(b, sapi.ClassRegistry));
            if (sent.Creatures.Count > 0)
            {
                new Vintagestory.Client.NoObf.ShapeTesselatorManager(server).LoadEntityShapes(sent.Creatures, sapi);
                if (sent.UpdatedCreatureCodes.Count > 0) ClearAnimationCache(sapi, sent.Creatures);
                foreach (var creature in sent.Creatures)
                {
                    if (creature.Drops != null && creature.Drops.Any(d => !d.Resolve(server, "Entity ", creature.Code)))
                        throw new InvalidOperationException($"Unresolved drop for {creature.Code}.");
                    sent.CreaturePackets.Add(EntityTypeNet.EntityPropertiesToPacket(creature));
                }
            }
            var updatedEntityShapes = changes
                .Where(c => !c.Added && !c.Deleted && IsJson(c.Loc, "shapes/"))
                .Select(c => new AssetLocation(c.Loc.Domain, c.Loc.Path["shapes/".Length..^".json".Length]))
                .ToHashSet();
            if (updatedEntityShapes.Count > 0)
            {
                var refreshEntities = server.EntityTypes
                    .Where(t => !sent.Creatures.Contains(t) && UsesShape(t, updatedEntityShapes))
                    .ToList();
                if (refreshEntities.Count > 0)
                {
                    new Vintagestory.Client.NoObf.ShapeTesselatorManager(server).LoadEntityShapes(refreshEntities, sapi);
                    ClearAnimationCache(sapi, refreshEntities);
                    var byCode = refreshEntities.ToDictionary(t => t.Code);
                    foreach (var e in sapi.World.LoadedEntities.Values)
                    {
                        if (e?.Code == null || !byCode.TryGetValue(e.Code, out var updated) || e.Properties?.Client == null) continue;
                        e.Properties.Client.LoadedShape = updated.Client.LoadedShape;
                        e.Properties.Client.LoadedAlternateShapes = updated.Client.LoadedAlternateShapes;
                        e.Properties.Client.DetermineLoadedShape(e.EntityId);
                        if (e.Properties.Client.LoadedShapeForEntity != null && e.AnimManager != null)
                        {
                            e.AnimManager.LoadAnimator(sapi, e, e.Properties.Client.LoadedShapeForEntity,
                                e.AnimManager.Animator?.Animations, e.requirePosesOnServer, null, "head");
                            e.AnimManager.OnServerTick(0f);
                        }
                    }
                }
            }
            foreach (IServerPlayer player in sapi.World.AllOnlinePlayers)
            {
                if (touched.Count > 0) RebuildCreative(player.InventoryManager.GetOwnInventory(GlobalConstants.creativeInvClassName), server, client: false);
                if (touched.Count > 0 || gridFiles.Count > 0) Rematch(player);
            }
            return sent;
        }

        /// <summary>Puts <paramref name="now"/> on <paramref name="had"/>'s id, remembering the first type that was there.</summary>
        static void Replace<T>(IList<T> list, IDictionary<AssetLocation, T> byCode, T had, T now, Dictionary<int, T> old) where T : CollectibleObject
        {
            int id = had.Id;
            old.TryAdd(id, had);
            list[id] = now;
            byCode[now.Code] = now;
        }

        /// <summary>One JSON type file to its resolved variants, through the engine's own loader.</summary>
        static List<object> Expand(ICoreServerAPI sapi, object loader, string typeName, AssetLocation loc, byte[] bytes)
        {
            try { return ExpandFile(sapi, loader, typeName, loc, bytes); }
            catch (Exception e) when (e is not Failures.FileError) { throw new Failures.FileError(loc.ToString(), e); }
        }

        static List<object> ExpandFile(ICoreServerAPI sapi, object loader, string typeName, AssetLocation loc, byte[] bytes)
        {
            var json = JsonUtil.ToObject<JObject>(Encoding.UTF8.GetString(bytes), loc.Domain);
            var type = Activator.CreateInstance(EngineAccess.TypeByName(typeName));
            EngineAccess.Method(type.GetType(), "CreateBasetype").Invoke(type, new object[] { sapi, loc.Path, loc.Domain, json });
            if (!(bool)EngineAccess.Field(type.GetType(), "Enabled").GetValue(type)) return new List<object>();
            if (EngineAccess.Field(loader.GetType(), "worldPropertiesVariants").GetValue(loader) == null)
                EngineAccess.Method(loader.GetType(), "LoadWorldProperties").Invoke(loader, null);
            var resolvedListType = typeof(List<>).MakeGenericType(EngineAccess.TypeByName("Vintagestory.ServerMods.NoObf.RegistryObjectType"));
            var resolved = (IList)Activator.CreateInstance(resolvedListType);
            EngineAccess.Method(loader.GetType(), "GatherVariantsAndPopulate").Invoke(loader, new[] { type, resolved });
            return resolved.Cast<object>().ToList();
        }

        /// <summary>The codes the file produced before this change, from its old bytes.</summary>
        static IEnumerable<AssetLocation> OldCodes(ICoreServerAPI sapi, object loader, string typeName, AssetChange c)
        {
            if (c.Added) return Enumerable.Empty<AssetLocation>();
            try
            {
                return Expand(sapi, loader, typeName, c.Loc, c.Old)
                    .Select(t => (AssetLocation)(EngineAccess.Field(t.GetType(), "Code")?.GetValue(t) ?? EngineAccess.Property(t.GetType(), "Code")?.GetValue(t)))
                    .Where(code => code != null).ToList();
            }
            catch (Exception) { return Enumerable.Empty<AssetLocation>(); }   // the old file did not parse either
        }

        // Every stack a block or item names in its file: what it drops, becomes or turns into. What the game cannot find, it
        // writes into the server's log with the words given here.
        static void ResolveOnServer(IWorldAccessor world, CollectibleObject c)
        {
            void Find(JsonItemStack named, string where) => named?.Resolve(world, $"ModWerks: {where} of ", c.Code);
            foreach (var drop in (c as Block)?.Drops ?? Array.Empty<BlockDropItemStack>()) drop.Resolve(world, "ModWerks: a drop of ", c.Code);
            foreach (var shown in c.CreativeInventoryStacks ?? Array.Empty<CreativeTabAndStackList>())
                foreach (var stack in shown.Stacks) Find(stack, "a creative stack");
            Find(c.CombustibleProps?.SmeltedStack, "what heat makes");
            Find(c.NutritionProps?.EatenStack, "what is left after eating");
            Find(c.GrindingProps?.GroundStack, "what grinding makes");
            Find(c.CrushingProps?.CrushedStack, "what crushing makes");
            foreach (var turns in c.TransitionableProps ?? Array.Empty<TransitionableProperties>())
                if (turns.Type != EnumTransitionType.None) Find(turns.TransitionedStack, $"what it becomes ({turns.Type})");
        }

        // VSSurvivalMod injects Reinforcable and Snowballable onto blocks during AssetsFinalize / RunGame;
        // mirror them for live-created and live-patched blocks so behavior lists match cold startup.
        static void AttachSurvivalBlockBehaviors(ICoreServerAPI sapi, List<Block> blocks)
        {
            if (blocks.Count == 0) return;
            var reinforceSys = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemBlockReinforcement");
            var isReinforcable = reinforceSys == null ? null
                : EngineAccess.Method(reinforceSys.GetType(), "IsReinforcable", new[] { typeof(Block) });
            var snowSys = sapi.ModLoader.GetModSystem("Vintagestory.GameContent.ModSystemSnowballs");

            void AddIfMissing(Block block, string behaviorCode, string typeName)
            {
                if (block.BlockBehaviors != null && block.BlockBehaviors.Any(b => b?.GetType().Name == typeName)) return;
                var beh = sapi.ClassRegistry.CreateBlockBehavior(block, behaviorCode);
                if (beh == null) return;
                block.BlockBehaviors = Vintagestory.API.Util.ArrayExtensions.Append(block.BlockBehaviors ?? Array.Empty<BlockBehavior>(), beh);
                block.CollectibleBehaviors = Vintagestory.API.Util.ArrayExtensions.Append<CollectibleBehavior>(block.CollectibleBehaviors ?? Array.Empty<CollectibleBehavior>(), beh);
            }

            foreach (var block in blocks)
            {
                if (block == null || block.IsMissing || block.Code == null || block.Id == 0) continue;
                if (isReinforcable != null && isReinforcable.Invoke(reinforceSys, new object[] { block }) is true)
                    AddIfMissing(block, "Reinforcable", "BlockBehaviorReinforcable");
                if (snowSys != null && ((block.snowLevel == 1f && block.Variant?.ContainsKey("height") == true) ||
                    block.snowLevel > 1f || block.Attributes?.KeyExists("snowballableDecrementedBlockCode") == true))
                    AddIfMissing(block, "Snowballable", "BlockBehaviorSnowballable");
            }
        }

        /// <summary>Records the new ids in the savegame's code maps, so the next start puts each back on its id.</summary>
        static void StoreIds(ServerMain server, List<Block> blocks, List<Item> items)
        {
            if (blocks.Count > 0) StoredIds(server, true, map => { foreach (var b in blocks) map[b.BlockId] = b.Code; return true; });
            if (items.Count > 0) StoredIds(server, false, map => { foreach (var i in items) map[i.ItemId] = i.Code; return true; });
        }

        /// <summary>The numbers of the save with their names. Stored again when the change says that it changed something.</summary>
        static void StoredIds(ServerMain server, bool blocks, System.Func<Dictionary<int, AssetLocation>, bool> change)
        {
            var systems = (IEnumerable)EngineAccess.Field(typeof(ServerMain), "Systems").GetValue(server);
            foreach (var system in systems)
            {
                var name = system.GetType().Name;
                if (blocks && name == "ServerSystemBlockIdRemapper")
                {
                    var map = (Dictionary<int, AssetLocation>)EngineAccess.Method(system.GetType(), "LoadStoredBlockCodesById").Invoke(system, null);
                    if (map != null && change(map)) EngineAccess.Method(system.GetType(), "StoreBlockCodesById").Invoke(system, new object[] { map });
                }
                else if (!blocks && name == "ServerSystemItemIdRemapper")
                {
                    var map = (Dictionary<int, AssetLocation>)EngineAccess.Method(system.GetType(), "LoadStoredItemCodesById").Invoke(system, null);
                    if (map != null && change(map)) EngineAccess.Method(system.GetType(), "StoreItemCodesById").Invoke(system, new object[] { map });
                }
            }
        }

        /// <summary>
        /// Placed copies of the replaced blocks: their block entities follow the new type's entityClass, decor
        /// references move to the new type, and light is recomputed where emission or absorption changed.
        /// </summary>
        static void ApplyToPlaced(ICoreServerAPI sapi, ServerMain server, Pass pass, Dictionary<long, List<int>> found)
        {
            var (oldBlocks, sent) = (pass.OldBlocks, pass.Sent);
            int copies = 0;
            foreach (var (_, chunk) in pass.Chunks) RepointDecors(chunk, server, oldBlocks.ContainsKey);
            var byKey = pass.Chunks.ToDictionary(c => c.Key, c => c.Chunk);
            foreach (var (key, indices) in found)
            {
                var cp = server.WorldMap.ChunkPosFromChunkIndex3D(key);
                if (cp.Dimension != 0 || !byKey.TryGetValue(key, out var chunk)) continue;
                var data = chunk.Data;
                if (data == null) continue;
                sent.ChunksWithCopies.Add(key);
                foreach (int i in indices)
                {
                    int id = data.GetBlockId(i, BlockLayersAccess.Solid);
                    if (!oldBlocks.TryGetValue(id, out var old)) continue;
                    copies++;
                    var now = server.Blocks[id];
                    var pos = PlacedScan.PosOf(cp, i);
                    BlockEntityFor(sapi, chunk, pos, now, sent);
                    if (LightDiffers(old, now))
                    {
                        var oldHsv = new[] { old.LightHsv[0], old.LightHsv[1], old.LightHsv[2] };
                        Relight(server.WorldMap, pos, id, oldHsv);
                        sent.LightChanges.Add((pos, id, oldHsv));
                    }
                }
            }
            if (copies > 0) sent.Lines.Add($"{copies} placed cop{(copies == 1 ? "y" : "ies")} updated" + (sent.LightChanges.Count > 0 ? $", light of {sent.LightChanges.Count} redone" : ""));
        }

        /// <summary>
        /// One placed copy's light, through the per-block queue the engine uses when a block is set: the old light
        /// is taken away, then the block is lit as if placed where air was (new light and absorption). Each side
        /// lights its own world, so the client does the same. Never the engine's FullRelight: in 1.22.7 it adds the
        /// chunk offset twice when it puts block light back, so the light lands outside the world.
        /// </summary>
        internal static void Relight(Vintagestory.Common.WorldMap map, BlockPos pos, int id, byte[] oldHsv)
        {
            if (oldHsv[2] > 0) map.RemoveBlockLight(oldHsv, pos);
            map.UpdateLighting(0, id, pos);
        }

        static bool LightDiffers(Block a, Block b) =>
            a.LightHsv[0] != b.LightHsv[0] || a.LightHsv[1] != b.LightHsv[1] || a.LightHsv[2] != b.LightHsv[2] || a.LightAbsorption != b.LightAbsorption;

        /// <summary>A placed copy's block entity after its type changed; the op is mirrored on the client.</summary>
        static void BlockEntityFor(ICoreServerAPI sapi, IWorldChunk chunk, BlockPos pos, Block now, Sent sent)
        {
            var ba = sapi.World.BlockAccessor;
            var be = ba.GetBlockEntity(pos);
            if (now.IsMissing)
            {
                // A placeholder keeps the block entity's data. Reading it back with the placeholder in place records
                // it as a missing block's data, which is what the save writes (else saving throws).
                if (be == null) return;
                var tree = new TreeAttribute();
                be.ToTreeAttributes(tree);
                be.Block = now;
                be.FromTreeAttributes(tree, sapi.World);
                sent.BlockEntityOps.Add((pos, "block", null));
                return;
            }
            var want = now.EntityClass;
            if (be == null)
            {
                if (want == null) return;
                ba.SpawnBlockEntity(want, pos);
                sent.BlockEntityOps.Add((pos, "spawn", want));
            }
            else if (want == null)
            {
                ba.RemoveBlockEntity(pos);
                sent.BlockEntityOps.Add((pos, "remove", null));
            }
            else if (sapi.ClassRegistry.GetBlockEntity(want) != be.GetType() && sapi.ClassRegistry.GetBlockEntityClass(be.GetType()) != want)
            {
                ba.RemoveBlockEntity(pos);
                ba.SpawnBlockEntity(want, pos);
                sent.BlockEntityOps.Add((pos, "spawn", want));
            }
            else
            {
                // The same class, or the same class name now naming a new build's type: made again with
                // its data kept. Spawning it new lost its data.
                Rebuild(sapi, chunk, be, now, want);
                sent.BlockEntityOps.Add((pos, "rebuild", want));
            }
        }

        /// <summary>
        /// A block entity of the same class, made again for the new type with its data kept: as a chunk load does,
        /// so its block reference and behaviours are the new type's, without placing or breaking side effects.
        /// </summary>
        static void Rebuild(ICoreAPI api, IWorldChunk chunk, BlockEntity be, Block block, string cls)
        {
            var tree = new TreeAttribute();
            be.ToTreeAttributes(tree);
            be.OnBlockUnloaded();
            var fresh = api.ClassRegistry.CreateBlockEntity(cls);
            fresh.Pos = be.Pos.Copy();
            fresh.CreateBehaviors(block, api.World);
            fresh.FromTreeAttributes(tree, api.World);
            chunk.BlockEntities[fresh.Pos] = fresh;
            fresh.Initialize(api);
        }

        /// <param name="replaced">Whether the block of this number was replaced. It may have a new name now.</param>
        static void RepointDecors(IWorldChunk chunk, IWorldAccessor world, System.Func<int, bool> replaced)
        {
            if (chunk is not WorldChunk wc || wc.Decors == null) return;
            foreach (var k in wc.Decors.Keys.ToList())
            {
                var d = wc.Decors[k];
                if (d != null && world.Blocks[d.Id] != d && (world.Blocks[d.Id].Code == d.Code || replaced(d.Id))) wc.Decors[k] = world.Blocks[d.Id];
            }
        }

        /// <summary>
        /// Every stack the world holds caches its type. Stacks of a replaced id are resolved again: player
        /// inventories (hotbar, backpack, mouse, crafting grid), held slots, dropped items, entity and block entity
        /// inventories, and stacks nested inside their attributes (bags).
        /// </summary>
        static void Repoint(IWorldAccessor world, IEnumerable<IPlayer> players, IEnumerable<Entity> entities,
                            IEnumerable<IWorldChunk> chunks, HashSet<int> blockIds, HashSet<int> itemIds)
        {
            VisitStacks(players, entities, chunks, RebindStacks(world, blockIds, itemIds));
        }

        static Action<ItemStack> RebindStacks(IWorldAccessor world, HashSet<int> blockIds, HashSet<int> itemIds) =>
            IncludingContents(stack =>
            {
                var replaced = stack.Class == EnumItemClass.Block ? blockIds : itemIds;
                if (replaced.Contains(stack.Id)) stack.ResolveBlockOrItem(world);
            });

        static void VisitStacks(IEnumerable<IPlayer> players, IEnumerable<Entity> entities,
                                IEnumerable<IWorldChunk> chunks, Action<ItemStack> visit)
        {
            void Fix(ItemStack stack) => visit(stack);
            void FixInv(IInventory inv) { if (inv != null) foreach (var slot in inv) Fix(slot?.Itemstack); }

            foreach (var p in players)
                foreach (var inv in PlayerInventories(p)) FixInv(inv);
            foreach (var e in entities)
            {
                if (e is EntityItem ei) Fix(ei.Itemstack);
                if (e is EntityAgent ea) { Fix(ea.LeftHandItemSlot?.Itemstack); Fix(ea.RightHandItemSlot?.Itemstack); }
                if (e.SidedProperties?.Behaviors != null)
                    foreach (var b in e.SidedProperties.Behaviors)
                        if (EngineAccess.Property(b.GetType(), "Inventory")?.GetValue(b) is IInventory inv) FixInv(inv);
            }
            foreach (var c in chunks)
                if (c?.BlockEntities != null)
                    foreach (var be in c.BlockEntities.Values)
                        if (be is IBlockEntityContainer bc) FixInv(bc.Inventory);
        }

        // Recovery and live replacement must see the same stacks. Walk each
        // object once per pass, including shared subtrees and temporary attributes.
        static Action<ItemStack> IncludingContents(Action<ItemStack> visit)
        {
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<object>();
            return root =>
            {
                if (root == null) return;
                pending.Push(root);
                while (pending.TryPop(out var value))
                {
                    if (value == null || !seen.Add(value)) continue;
                    switch (value)
                    {
                        case ItemStack stack:
                            visit(stack);
                            pending.Push(stack.Attributes);
                            pending.Push(stack.TempAttributes);
                            break;
                        case ItemstackAttribute nested: pending.Push(nested.value); break;
                        case TreeArrayAttribute trees:
                            foreach (var tree in trees.value) pending.Push(tree);
                            break;
                        case ITreeAttribute attributes:
                            foreach (var pair in attributes)
                                if (pair.Value is ITreeAttribute or TreeArrayAttribute or ItemstackAttribute)
                                    pending.Push(pair.Value);
                            break;
                    }
                }
            };
        }

        /// <summary>
        /// A player's inventories that hold stacks of their own. The creative inventory is left out: it lists the
        /// registry (rebuilt separately), and on the server it has no tab, so even counting it throws.
        /// </summary>
        internal static IEnumerable<IInventory> PlayerInventories(IPlayer player) =>
            player?.InventoryManager?.Inventories?.Values.Where(i => i != null && i is not Vintagestory.Common.InventoryPlayerCreative)
            ?? Enumerable.Empty<IInventory>();

        /// <summary>Recipe stacks cache their type too; the crafting grid finds recipes through the ingredient index.</summary>
        static void RepointRecipes(GameMain world, HashSet<int> blockIds, HashSet<int> itemIds)
        {
            var fix = RebindStacks((IWorldAccessor)world, blockIds, itemIds);
            foreach (var r in world.GridRecipes)
            {
                fix(r.Output?.ResolvedItemStack);
                if (r.ResolvedIngredients != null) foreach (var i in r.ResolvedIngredients) fix(i?.ResolvedItemStack);
            }
            foreach (var kv in world.FastSearchRecipesByIngredient) fix(kv.Key.ResolvedItemStack);
            RepointSpecialistRecipes(world, fix);
            RecipeBase.CollectiblePreSearchResultsCache.Clear();
        }

        /// <summary>Takes out the grid recipes loaded from these files. Index keys stay: ingredients point into them.</summary>
        static int RemoveRecipes(GameMain world, HashSet<AssetLocation> files)
        {
            if (files.Count == 0) return 0;
            var gone = world.GridRecipes.Where(r => r.Name != null && files.Contains(r.Name)).ToList();
            foreach (var r in gone) { r.Enabled = false; world.GridRecipes.Remove(r); }
            var set = new HashSet<IRecipeBase>(gone);
            foreach (var kv in world.FastSearchRecipesByIngredient) kv.Value.RemoveAll(set.Contains);
            RecipeBase.CollectiblePreSearchResultsCache.Clear();
            return gone.Count;
        }

        static List<GridRecipe> LoadGridRecipes(ICoreServerAPI sapi, List<(AssetLocation Loc, byte[] Bytes)> files)
        {
            var loaded = new List<GridRecipe>();
            if (files.Count == 0) return loaded;
            var load = EngineAccess.Method(EngineAccess.TypeByName("Vintagestory.ServerMods.RecipeLoader"), "LoadRecipe");
            bool classExclusive = sapi.World.Config.GetBool("classExclusiveRecipes", true);
            Action<IRecipeBase> register = r => loaded.Add((GridRecipe)r);
            foreach (var f in files)
            {
                try
                {
                    var token = JsonUtil.ToObject<JToken>(Encoding.UTF8.GetString(f.Bytes), f.Loc.Domain);
                    var objects = token is JArray arr ? arr.Cast<JObject>().ToArray() : new[] { (JObject)token };
                    if (objects.Length == 0) throw new FormatException("Empty recipe list. Delete the file to remove its recipes.");
                    foreach (var jo in objects)
                    {
                        var recipe = JsonUtil.ToObject<GridRecipe>(jo, f.Loc.Domain);
                        if (recipe == null || (recipe.Name != null && !recipe.Name.Equals(f.Loc)))
                            throw new FormatException("Live recipes must use the file's asset location as their name.");
                        var before = loaded.Count;
                        var args = new object[] { sapi, f.Loc, recipe, classExclusive, register, 0, 0 };
                        load.Invoke(null, args);
                        if (loaded.Count == before || (int)args[6] != 0)
                            throw new FormatException("A grid recipe did not resolve. Check its ingredients and output.");
                    }
                }
                catch (Exception e) { throw new Failures.FileError(f.Loc.ToString(), e); }
            }
            RecipeBase.CollectiblePreSearchResultsCache.Clear();
            return loaded;
        }

        /// <summary>The crafting grid remembers the recipe it matched; it looks again.</summary>
        static void Rematch(IPlayer player)
        {
            if (player?.InventoryManager?.GetOwnInventory(GlobalConstants.craftingInvClassName) is InventoryCraftingGrid grid)
                Quietly(() => EngineAccess.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe").Invoke(grid, null));
        }

        sealed class VanillaSearchState
        {
            public Dictionary<string, (string Name, string Text)> Entries = new(StringComparer.Ordinal);
            public long Generation;
            public long ListenerId;
            public PendingCreativeFill Pending;
        }

        sealed record TabFillWork(
            WeakReference<CreativeTab> Tab,
            string TabCode,
            List<(int Slot, string Key, ItemStack Stack)> Items,
            Dictionary<int, string> BaseNames,
            Dictionary<int, string> BaseTexts);

        sealed class PendingCreativeFill
        {
            public readonly InventoryPlayerCreative Creative;
            public readonly CreativeTabs TargetTabs;
            public readonly IWorldAccessor World;
            public readonly long Generation;
            public readonly List<TabFillWork> Tabs;
            public readonly Dictionary<string, (string Name, string Text)> TargetEntries;
            public int TabIndex;
            public int ItemIndex;

            public PendingCreativeFill(
                InventoryPlayerCreative creative,
                CreativeTabs targetTabs,
                IWorldAccessor world,
                long generation,
                List<TabFillWork> tabs,
                Dictionary<string, (string Name, string Text)> targetEntries)
            {
                Creative = creative;
                TargetTabs = targetTabs;
                World = world;
                Generation = generation;
                Tabs = tabs;
                TargetEntries = targetEntries;
            }
        }

        static readonly ConditionalWeakTable<IWorldAccessor, VanillaSearchState> VanillaSearchCache = new();
        static readonly ConditionalWeakTable<CreativeTab, object> PendingVanillaTabs = new();
        static readonly object PendingVanillaMarker = new();

        static void StopCreativeSearchPump(ICoreClientAPI capi, VanillaSearchState cache)
        {
            cache.Pending = null;
            if (cache.ListenerId != 0)
            {
                long id = cache.ListenerId;
                cache.ListenerId = 0;
                if (capi != null) Quietly(() => capi.Event.UnregisterGameTickListener(id));
            }
        }

        /// <summary>
        /// The creative tabs, made again from the registry. On the client each tab also has search text for every
        /// stack, built from its name and description, which takes seconds for the whole game: the text of a stack
        /// whose type did not change is kept, unless a changed lang file can rename it. Large uncached vanilla
        /// refreshes are pumped in small idle client-tick slices so the game never stalls or races background writes.
        /// </summary>
        internal static void RebuildCreative(IInventory inventory, IWorldAccessor world, bool client, ICollection<AssetLocation> changed = null, HashSet<string> renamedDomains = null, bool everyName = false)
        {
            if (inventory is not InventoryPlayerCreative creative) return;
            var kept = client ? SearchTexts(creative.tabs) : null;
            creative.tabs = new CreativeTabs();
            EngineAccess.Method(typeof(InventoryPlayerCreative), "UpdateFromWorld").Invoke(creative, new object[] { world });
            if (!client) return;

            var capi = world.Api as ICoreClientAPI;
            var cache = VanillaSearchCache.GetOrCreateValue(world);
            bool invalidateGame = everyName || renamedDomains?.Contains("game") == true;
            if (invalidateGame)
            {
                cache.Entries = new Dictionary<string, (string Name, string Text)>(StringComparer.Ordinal);
                StopCreativeSearchPump(capi, cache);
                cache.Generation++;
            }
            else
            {
                foreach (var kv in kept)
                {
                    if (kv.Key.StartsWith("game:", StringComparison.Ordinal))
                        cache.Entries.TryAdd(kv.Key, kv.Value);
                }
            }
            var entries = cache.Entries;

            bool useKept = !everyName && changed != null;
            var bgWork = new List<TabFillWork>();
            int totalBg = 0;

            foreach (var tab in creative.tabs.Tabs)
            {
                var names = new Dictionary<int, string>();
                var texts = new Dictionary<int, string>();
                var syncFresh = new List<(int Slot, string Key, ItemStack Stack)>();
                var bgFresh = new List<(int Slot, string Key, ItemStack Stack)>();
                for (int i = 0; i < tab.Inventory.Count; i++)
                {
                    var stack = tab.Inventory[i]?.Itemstack;
                    if (stack?.Collectible?.Code is not { } code) continue;
                    string key = StackKey(stack);
                    bool isGame = string.Equals(code.Domain, "game", StringComparison.Ordinal);
                    bool canUseKept = useKept && !changed.Contains(code) && renamedDomains?.Contains(code.Domain) != true;
                    if (canUseKept && (kept.TryGetValue(key, out var t) || (isGame && entries.TryGetValue(key, out t))))
                    {
                        (names[i], texts[i]) = t;
                    }
                    else if ((changed != null && changed.Contains(code)) || !isGame)
                    {
                        syncFresh.Add((i, key, stack));
                    }
                    else
                    {
                        bgFresh.Add((i, key, stack));
                        if (kept.TryGetValue(key, out var stale)) (names[i], texts[i]) = stale;
                        else (names[i], texts[i]) = ("", "");
                    }
                }
                if (syncFresh.Count > 0)
                    FillSearchItems(tab.Code, world, syncFresh, names, texts, entries);
                (tab.SearchCacheNames, tab.SearchCache) = (names, texts);
                if (bgFresh.Count > 0)
                {
                    totalBg += bgFresh.Count;
                    bgWork.Add(new TabFillWork(new WeakReference<CreativeTab>(tab), tab.Code, bgFresh,
                        new Dictionary<int, string>(names), new Dictionary<int, string>(texts)));
                }
            }

            if (totalBg == 0)
            {
                StopCreativeSearchPump(capi, cache);
                cache.Generation++;
                return;
            }
            if (totalBg <= 64 || capi == null)
            {
                foreach (var tabWork in bgWork)
                {
                    var miss = new List<(int Slot, string Key, ItemStack Stack)>(tabWork.Items.Count);
                    foreach (var item in tabWork.Items)
                    {
                        if (entries.TryGetValue(item.Key, out var hit))
                            (tabWork.BaseNames[item.Slot], tabWork.BaseTexts[item.Slot]) = hit;
                        else
                            miss.Add(item);
                    }
                    if (miss.Count > 0)
                        FillSearchItems(tabWork.TabCode, world, miss, tabWork.BaseNames, tabWork.BaseTexts, entries);
                    if (tabWork.Tab.TryGetTarget(out var tab))
                        (tab.SearchCacheNames, tab.SearchCache) = (tabWork.BaseNames, tabWork.BaseTexts);
                }
                StopCreativeSearchPump(capi, cache);
                cache.Generation++;
                return;
            }

            foreach (var tabWork in bgWork)
                if (tabWork.Tab.TryGetTarget(out var tab))
                    PendingVanillaTabs.AddOrUpdate(tab, PendingVanillaMarker);

            long gen = ++cache.Generation;
            cache.Pending = new PendingCreativeFill(creative, creative.tabs, world, gen, bgWork, entries);
            if (cache.ListenerId == 0)
                cache.ListenerId = capi.Event.RegisterGameTickListener(_ => PumpCreativeSearchCache(capi, cache), 50);
        }

        static void FillSearchItems(
            string tabCode,
            IWorldAccessor world,
            List<(int Slot, string Key, ItemStack Stack)> items,
            Dictionary<int, string> names,
            Dictionary<int, string> texts,
            Dictionary<string, (string Name, string Text)> cacheEntries)
        {
            // The game writes the texts of the changed ones itself: they stand alone in a small tab for that. It must be
            // a creative one. In any other slot, describing food starts its clock, and these are the tab's own stacks.
            var few = new CreativeInventoryTab(items.Count, "vslive-search", world.Api);
            for (int i = 0; i < items.Count; i++) few[i].Itemstack = items[i].Stack;
            var small = new CreativeTab(tabCode, few);
            small.CreateSearchCache(world);
            for (int i = 0; i < items.Count; i++)
            {
                if (small.SearchCache != null && small.SearchCache.TryGetValue(i, out var text)
                    && small.SearchCacheNames != null && small.SearchCacheNames.TryGetValue(i, out var name))
                {
                    var (slot, key, _) = items[i];
                    (names[slot], texts[slot]) = (name, text);
                    if (key.StartsWith("game:", StringComparison.Ordinal))
                        cacheEntries[key] = (name, text);
                }
            }
        }

        static void PumpCreativeSearchCache(ICoreClientAPI capi, VanillaSearchState cache)
        {
            var job = cache.Pending;
            if (job == null
                || GameAccess.Client == null
                || !ReferenceEquals(GameAccess.Client, capi)
                || !ReferenceEquals(GameAccess.ClientWorld, job.World)
                || !ReferenceEquals(job.Creative.tabs, job.TargetTabs)
                || cache.Generation != job.Generation)
            {
                StopCreativeSearchPump(capi, cache);
                return;
            }
            if (ModHost.Stopping
                || oneAtATime.CurrentCount == 0
                || ModJoin.OneAtATime.CurrentCount == 0
                || LiveMod.compileGate.CurrentCount == 0)
                return;

            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                const int budgetMs = 10;
                const int batchSize = 32;
                const int maxCacheHitsPerTick = 512;
                var batch = new List<(int Slot, string Key, ItemStack Stack)>(batchSize);
                int hits = 0;

                while (job.TabIndex < job.Tabs.Count && sw.ElapsedMilliseconds < budgetMs && hits < maxCacheHitsPerTick)
                {
                    var tabWork = job.Tabs[job.TabIndex];
                    var items = tabWork.Items;
                    batch.Clear();

                    while (job.ItemIndex < items.Count && batch.Count < batchSize && hits < maxCacheHitsPerTick)
                    {
                        var item = items[job.ItemIndex++];
                        if (job.TargetEntries.TryGetValue(item.Key, out var hit))
                        {
                            (tabWork.BaseNames[item.Slot], tabWork.BaseTexts[item.Slot]) = hit;
                            hits++;
                        }
                        else
                        {
                            batch.Add(item);
                        }
                    }

                    if (batch.Count > 0)
                        try { FillSearchItems(tabWork.TabCode, job.World, batch, tabWork.BaseNames, tabWork.BaseTexts, job.TargetEntries); }
                        catch (Exception)
                        {
                            // One of them cannot be described. The others still get their texts, and it keeps the one it had.
                            foreach (var item in batch)
                                try { FillSearchItems(tabWork.TabCode, job.World, new() { item }, tabWork.BaseNames, tabWork.BaseTexts, job.TargetEntries); }
                                catch (Exception e) { LiveCore.Log($"creative search text of {item.Stack.Collectible?.Code}: {e.GetBaseException().Message}"); }
                        }

                    if (cache.Generation != job.Generation || !ReferenceEquals(job.Creative.tabs, job.TargetTabs))
                        return;

                    if (job.ItemIndex >= items.Count)
                    {
                        if (tabWork.Tab.TryGetTarget(out var tab))
                        {
                            (tab.SearchCacheNames, tab.SearchCache) = (tabWork.BaseNames, tabWork.BaseTexts);
                            PendingVanillaTabs.Remove(tab);
                        }
                        job.TabIndex++;
                        job.ItemIndex = 0;
                    }
                }

                if (job.TabIndex >= job.Tabs.Count && cache.Generation == job.Generation)
                    StopCreativeSearchPump(capi, cache);
            }
            catch (Exception e)
            {
                if (GameAccess.Client != null && ReferenceEquals(GameAccess.ClientWorld, job.World))
                    LiveCore.Log("creative search cache: " + e.Message);
                StopCreativeSearchPump(capi, cache);
            }
        }

        static Dictionary<string, (string Name, string Text)> SearchTexts(CreativeTabs tabs)
        {
            var kept = new Dictionary<string, (string, string)>();
            foreach (var tab in tabs?.Tabs ?? Enumerable.Empty<CreativeTab>())
            {
                if (tab.SearchCache == null || tab.SearchCacheNames == null) continue;
                bool pendingVanilla = PendingVanillaTabs.TryGetValue(tab, out _);
                for (int i = 0; i < tab.Inventory.Count; i++)
                    if (tab.Inventory[i]?.Itemstack is { Collectible.Code: not null } stack
                        && !(pendingVanilla && string.Equals(stack.Collectible.Code.Domain, "game", StringComparison.Ordinal))
                        && tab.SearchCache.TryGetValue(i, out var text) && tab.SearchCacheNames.TryGetValue(i, out var name)
                        && (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(text)))
                        kept[StackKey(stack)] = (name, text);
            }
            return kept;
        }

        static string StackKey(ItemStack stack) =>
            stack.Collectible.Code + (stack.Attributes is { Count: > 0 } a ? "#" + a.ToJsonToken() : "");

        static void Quietly(Action a)
        {
            try { a(); } catch (Exception e) { LiveCore.Log("content: " + (e.InnerException ?? e).Message); }
        }
    }
}
