using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;
using VsLive.Checks;

namespace VsLive
{
    /// <summary>
    /// A type under a new name in the open world (RENAME-1). The new type gets the number of the old one, and since the world stores
    /// numbers, everything there is of it is the new type, in land that is not loaded too. Which name became which stands in the
    /// journal of renames. A rename from elsewhere, such as from Git, is found in the mod's own list for the game, config/remaps.json.
    /// A world that was closed meanwhile goes along when it opens, before the game looks at its names.
    /// </summary>
    public static partial class LiveContent
    {
        const string BlockNames = "/bir", ItemNames = "/iir", CreatureNames = "/eir", RenamesKey = "vslive:renames";

        /// <summary>The steps of one mod for one kind of thing, and those this world has not gone along with. Not known: another profile's world.</summary>
        internal sealed record Way(string Mod, string Kind, List<RenameJournal.Step> Steps, List<RenameJournal.Step> Open, bool Known)
        {
            public string Key => $"{Mod} {Kind}";
        }

        /// <summary>What a change of files means for the names of the world, worked out before anything changes.</summary>
        internal sealed class Passage
        {
            /// <summary>For each new name the old one whose place it takes.</summary>
            public Dictionary<AssetLocation, AssetLocation> From = new();
            public List<(Way Way, List<AssetLocation> To)> Ways = new();
            public Dictionary<string, List<(string Set, AssetLocation Now, AssetLocation Old)>> Lists = new();
        }

        static SaveGame SaveOf(ServerMain server) => (SaveGame)EngineAccess.Field(typeof(ServerMain), "SaveGameData").GetValue(server);

        /// <summary>In the save: the last step of each way that the world went along with. Null: this editor never had it open.</summary>
        static Dictionary<string, string> Seen(SaveGame save)
        {
            try { return save.GetData(RenamesKey) is { Length: > 0 } raw ? JsonConvert.DeserializeObject<Dictionary<string, string>>(Encoding.UTF8.GetString(raw)) : null; }
            catch (JsonException e) { LiveCore.Log("what this world knows of renames cannot be read: " + e.Message); return null; }
        }

        static void Keep(SaveGame save, Dictionary<string, string> seen) => save.StoreData(RenamesKey, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(seen)));

        static List<Way> Ways(Dictionary<string, string> seen, string kind) => RenameJournal.Read(GamePaths.DataPath).Select(mod =>
        {
            var steps = mod.Value.Where(s => s.Kind == kind).ToList();
            if (seen == null) return new Way(mod.Key, kind, steps, new(), false);
            if (!seen.TryGetValue($"{mod.Key} {kind}", out var last)) return new Way(mod.Key, kind, steps, steps, true);
            int at = steps.FindLastIndex(s => s.Id == last);
            return new Way(mod.Key, kind, steps, at < 0 ? new() : steps.Skip(at + 1).ToList(), at >= 0);
        }).Where(w => w.Steps.Count > 0).ToList();

        /// <summary>The world has gone along. The game must not do these sets of the list again, and one that was taken back is not done.</summary>
        static void Arrived(SaveGame save, Dictionary<string, string> seen, Way way, List<(string Set, AssetLocation Now, AssetLocation Old)> list)
        {
            seen[way.Key] = way.Steps[^1].Id;
            foreach (var set in way.Steps.Select(s => s.Set).Where(s => s != null).Distinct())
                if (list.Any(l => l.Set == set)) save.RemappingsAppliedByCode[set] = true;
                else save.RemappingsAppliedByCode.Remove(set);
        }

        /// <summary>Whether the open files are those the steps led to. Another copy of the mod may still have the old names.</summary>
        static bool Fits(IEnumerable<AssetLocation> to, System.Func<AssetLocation, bool> has) => !to.Any() || to.Any(has);

        static Passage Renames(ICoreServerAPI api, string kind, IEnumerable<AssetLocation> now, IEnumerable<AssetLocation> held,
            System.Func<AssetLocation, bool> has, HashSet<AssetLocation> gone, System.Func<AssetLocation, bool> missing)
        {
            var codes = now.ToHashSet();
            var found = new Passage();
            if (codes.Count + gone.Count == 0) return found;
            List<(string Set, AssetLocation Now, AssetLocation Old)> List(string mod) =>
                found.Lists.TryGetValue(mod, out var list) ? list : found.Lists[mod] = OldNames((AssetManager)api.Assets, kind, mod);
            var mods = codes.Concat(gone).Select(c => c.Domain).ToHashSet();
            var ways = Ways(Seen(SaveOf((ServerMain)api.World)) ?? new(), kind).Where(w => mods.Contains(w.Mod)).ToList();
            foreach (var way in ways.Where(w => w.Open.Count > 0))
            {
                var walked = RenameJournal.Walk(held.Select(c => KeyValuePair.Create(c, c.ToString())), way.Open);
                var changed = walked.Names.Where(n => n.Value != n.Key.ToString()).Select(n => (Old: n.Key, Now: new AssetLocation(n.Value))).ToList();
                foreach (var (old, to) in changed.Where(c => codes.Contains(c.Now)))
                {
                    // Several renames at once can give a name of the open world to another type of it. A world that opens has no such trouble.
                    if (has(to) || !gone.Contains(old) && !missing(old))
                        throw new InvalidOperationException($"{old} is now {to}, but the open world has another {to}. Close the world and press Play: everything in it goes along.");
                    found.From[to] = old;
                }
                List(way.Mod);
                found.Ways.Add((way, changed.Where(c => walked.Led.Contains(c.Old)).Select(c => c.Now).ToList()));
            }
            foreach (var code in codes.Where(c => !has(c) && !found.From.ContainsKey(c)))
            {
                var from = List(code.Domain).Where(l => l.Now.Equals(code)).Select(l => l.Old).Reverse()
                    .Concat(ways.Where(w => w.Mod == code.Domain).SelectMany(w => RenameJournal.Partners(w.Steps, code.ToString())).Select(n => new AssetLocation(n))).ToList();
                // A deleted type whose name comes back is itself again, unless a type of today takes that name.
                var old = from.FirstOrDefault(gone.Contains) ?? (missing(code) ? null : from.FirstOrDefault(missing));
                if (old != null && !old.Equals(code) && !found.From.ContainsValue(old)) found.From[code] = old;
            }
            return found;
        }

        /// <summary>Once the new types stand.</summary>
        static void Went(ServerMain server, Passage passage, System.Func<AssetLocation, bool> has)
        {
            if (passage.From.Count + passage.Ways.Count == 0) return;
            var save = SaveOf(server);
            var seen = Seen(save) ?? new();
            foreach (var (way, to) in passage.Ways)
                if (Fits(to, has)) Arrived(save, seen, way, passage.Lists[way.Mod]);
            foreach (var set in passage.From.Keys.Select(c => c.Domain).Distinct().SelectMany(m => passage.Lists.GetValueOrDefault(m) ?? new()).Where(l => l.Set != null).GroupBy(l => l.Set))
                if (set.All(l => !has(l.Old))) save.RemappingsAppliedByCode[set.Key] = true;
            Keep(save, seen);
        }

        /// <summary>The names these types had. A client that failed at a rename still has the old one when the change comes again.</summary>
        static IEnumerable<(AssetLocation Old, AssetLocation Now)> HadNames(ICoreServerAPI api, string kind, IReadOnlyList<AssetLocation> codes)
        {
            if (codes.Count == 0) yield break;
            var ways = Ways(null, kind);
            var lists = new Dictionary<string, List<(string Set, AssetLocation Now, AssetLocation Old)>>();
            foreach (var code in codes)
            {
                if (!lists.TryGetValue(code.Domain, out var list))
                    try { list = lists[code.Domain] = OldNames((AssetManager)api.Assets, kind, code.Domain); }
                    catch (Failures.FileError) { list = lists[code.Domain] = new(); }
                foreach (var name in ways.Where(w => w.Mod == code.Domain).SelectMany(w => RenameJournal.Partners(w.Steps, code.ToString()))) yield return (new AssetLocation(name), code);
                foreach (var line in list.Where(l => l.Now.Equals(code))) yield return (line.Old, code);
            }
        }

        /// <summary>The lines of a mod's list for one kind of thing, in the order the game goes through them.</summary>
        static List<(string Set, AssetLocation Now, AssetLocation Old)> OldNames(AssetManager assets, string kind, string domain) =>
            Lines(assets, new AssetLocation(domain, kind == CreatureNames ? "config/remapentities.json" : "config/remaps.json"))
                .Where(l => l.Words.Length >= 4 && l.Words[0] == kind).Select(l => (l.Set, new AssetLocation(l.Words[2]), new AssetLocation(l.Words[3]))).ToList();

        static List<(string Set, string[] Words)> Lines(AssetManager assets, AssetLocation file)
        {
            // The game lets go of what it has read.
            if (!assets.Assets.TryGetValue(file, out var asset) || asset.Data == null && asset.Origin?.TryLoadAsset(asset) != true) return new();
            try
            {
                var root = JToken.Parse(Encoding.UTF8.GetString(asset.Data).TrimStart('\uFEFF'));
                return (root is JObject sets ? sets.Properties().SelectMany(p => p.Value.Select(l => (p.Name, (string)l))) : root.Select(l => ((string)null, (string)l)))
                    .Select(l => (l.Item1, l.Item2?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())).ToList();
            }
            catch (Exception e) { throw new Failures.FileError(file.ToString(), e); }
        }

        /// <summary>
        /// Creatures are saved with their name, and the game looks each one up once when land loads. So every old name leads to the
        /// name of today, not to one in between. A new table, because land may be loading from the one there is.
        /// </summary>
        static Dictionary<string, string> Led(Dictionary<string, string> names, IEnumerable<KeyValuePair<AssetLocation, AssetLocation>> oldToNow)
        {
            var next = new Dictionary<string, string>(names);
            foreach (var (from, to) in oldToNow)
            {
                var (old, now) = (from.ToString(), to.ToString());
                next.Remove(now);
                foreach (var name in next.Where(n => n.Value == old).Select(n => n.Key).ToList()) next[name] = now;
                next[old] = now;
            }
            return next;
        }

        // ------------------------------------------------------------------ a world that opens

        internal static void InstallRenames(Harmony harmony)
        {
            harmony.Patch(EngineAccess.Method(typeof(ServerSystemRemapperAssistant), "AutoRemapBlocksAndItems"),
                prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeOldNames)), postfix: new HarmonyMethod(typeof(LiveContent), nameof(AfterOldNames)));
            harmony.Patch(EngineAccess.Method(typeof(ServerSystemRemapperAssistant), "OnFinalizeAssets"), postfix: new HarmonyMethod(typeof(LiveContent), nameof(AfterOldCreatures)));
            harmony.Patch(EngineAccess.Method(typeof(ServerMain), nameof(ServerMain.LoadEntity)), prefix: new HarmonyMethod(typeof(LiveContent), nameof(BeforeCreature)));
        }

        static ServerMain ServerOf(ServerSystem system) => (ServerMain)EngineAccess.Field(typeof(ServerSystem), "server").GetValue(system);

        static System.Func<AssetLocation, bool> Registered(ServerMain server, string kind) =>
            kind == BlockNames ? server.BlocksByCode.ContainsKey : server.ItemsByCode.ContainsKey;

        static bool Rename(Dictionary<int, AssetLocation> map, Dictionary<int, string> to)
        {
            bool changed = false;
            foreach (var (id, name) in to)
            {
                if (map[id].ToString() == name) continue;
                LiveCore.Log($"this world's {map[id]} is {name} (id {id})");
                map[id] = new AssetLocation(name);
                changed = true;
            }
            return changed;
        }

        static IEnumerable<KeyValuePair<int, string>> Names(Dictionary<int, AssetLocation> map) => map.Where(m => m.Value != null).Select(m => KeyValuePair.Create(m.Key, m.Value.ToString()));

        /// <summary>The world goes along with the steps made while it was closed.</summary>
        static void BeforeOldNames(ServerSystem __instance)
        {
            try
            {
                var server = ServerOf(__instance);
                var save = SaveOf(server);
                var seen = save.IsNewWorld ? new() : Seen(save);
                foreach (var kind in new[] { BlockNames, ItemNames })
                    foreach (var way in Ways(seen, kind).Where(w => w.Open.Count > 0))
                    {
                        bool fits = save.IsNewWorld;
                        if (!fits)
                            StoredIds(server, kind == BlockNames, map =>
                            {
                                var walked = RenameJournal.Walk(Names(map), way.Open);
                                fits = Fits(walked.Led.Where(id => walked.Names[id] != map[id].ToString()).Select(id => new AssetLocation(walked.Names[id])).ToList(), Registered(server, kind));
                                return fits && Rename(map, walked.Names);
                            });
                        if (fits) Arrived(save, seen, way, OldNames(server.AssetManager, kind, way.Mod));
                    }
                if (seen != null) Keep(save, seen);
                if (!save.IsNewWorld && !server.Config.DisableAutoRemap) Crossed(server, save);
            }
            catch (Exception e) { LiveCore.Log("renames could not be followed in this world: " + e.GetBaseException().Message); }
        }

        /// <summary>
        /// The game goes through the mods' lists line by line, and gives two numbers one name where something deleted still has the new
        /// one. Then only one of them is a block again. Where that would happen, the same lines are followed here, and nothing is lost.
        /// </summary>
        static void Crossed(ServerMain server, SaveGame save)
        {
            var open = server.AssetManager.Assets.Keys.Where(k => k.Path == "config/remaps.json" && k.Domain != "game").ToList()
                .SelectMany(k => Lines(server.AssetManager, k)).Where(l => l.Set != null && !save.RemappingsAppliedByCode.ContainsKey(l.Set)).ToList();
            if (open.Count == 0 || open.Any(l => l.Words.Length < 4 || l.Words[1] != "remapq")) return;
            // The same line in a second set would give the names back.
            var once = open.DistinctBy(l => $"{l.Words[0]} {l.Words[2]} {l.Words[3]}").ToList();
            var walks = new List<(bool Blocks, Dictionary<int, string> Names)>();
            bool crossed = false;
            foreach (var kind in new[] { BlockNames, ItemNames })
                StoredIds(server, kind == BlockNames, map =>
                {
                    var walked = RenameJournal.Walk(Names(map), once.Where(l => l.Words[0] == kind).Select(l => new RenameJournal.Step("", kind, l.Set, new[] { new[] { l.Words[3], l.Words[2] } })));
                    crossed |= walked.Pushed.Count > 0;
                    walks.Add((kind == BlockNames, walked.Names));
                    return false;
                });
            if (!crossed) return;
            foreach (var (blocks, names) in walks) StoredIds(server, blocks, map => Rename(map, names));
            foreach (var (set, _) in open) save.RemappingsAppliedByCode[set] = true;
        }

        /// <summary>
        /// The game has followed the lists. A world from elsewhere may still hold a name that was taken back meanwhile, and files can
        /// go back without the editor, with Git or from a copy.
        /// </summary>
        static void AfterOldNames(ServerSystem __instance)
        {
            try
            {
                var server = ServerOf(__instance);
                var save = SaveOf(server);
                var seen = Seen(save);
                foreach (var kind in new[] { BlockNames, ItemNames })
                {
                    var ways = Ways(seen, kind);
                    if (ways.Count == 0) continue;
                    var has = Registered(server, kind);
                    var steps = ways.SelectMany(w => w.Steps).ToList();
                    var known = steps.SelectMany(s => s.Names).SelectMany(n => n).ToHashSet();
                    StoredIds(server, kind == BlockNames, map =>
                    {
                        var names = new Dictionary<int, string>(Names(map));
                        var held = names.Values.ToHashSet();
                        foreach (var (id, name) in names.Where(n => known.Contains(n.Value) && !has(new AssetLocation(n.Value))).ToList())
                            if (RenameJournal.Became(steps, name, n => has(new AssetLocation(n)) && !held.Contains(n)) is { } now) held.Add(names[id] = now);
                        return Rename(map, names);
                    });
                    seen ??= new();
                    foreach (var way in ways.Where(w => !w.Known)) seen[way.Key] = way.Steps[^1].Id;
                }
                Keep(save, seen ?? new());
            }
            catch (Exception e) { LiveCore.Log("renames that this world does not know could not be followed: " + e.GetBaseException().Message); }
        }

        /// <summary>Land of any age can load later, so every name a creature ever had leads to its name of today.</summary>
        static void AfterOldCreatures(ServerSystem __instance)
        {
            try
            {
                var server = ServerOf(__instance);
                var save = SaveOf(server);
                var seen = Seen(save) ?? new();
                var names = new Dictionary<string, string>(server.EntityCodeRemappings);
                bool Is(string name) => server.EntityTypesByCode.ContainsKey(new AssetLocation(name));
                foreach (var way in Ways(null, CreatureNames))
                {
                    foreach (var name in way.Steps.SelectMany(s => s.Names).SelectMany(n => n).Distinct())
                        if (!Is(name) && !(names.TryGetValue(name, out var to) && Is(to)) && RenameJournal.Became(way.Steps, name, Is) is { } now) names[name] = now;
                    seen[way.Key] = way.Steps[^1].Id;
                }
                server.EntityCodeRemappings = names;
                Keep(save, seen);
            }
            catch (Exception e) { LiveCore.Log("renamed creatures of this world could not be followed: " + e.GetBaseException().Message); }
        }

        /// <summary>Land is read in the background. A creature that was read just before its rename comes with the old name.</summary>
        static void BeforeCreature(ServerMain __instance, Entity entity)
        {
            if (entity?.Code != null && !__instance.EntityTypesByCode.ContainsKey(entity.Code) && __instance.EntityCodeRemappings.TryGetValue(entity.Code.ToString(), out var now))
                entity.Code = new AssetLocation(now);
        }
    }
}
