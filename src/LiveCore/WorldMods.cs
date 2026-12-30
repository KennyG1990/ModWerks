using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using ProperVersion;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using VsLive.Checks;

namespace VsLive
{
    internal static class WorldMods
    {
        internal static string Confirmation { get; private set; }

        internal static string FileFor(string world)
        {
            if (string.IsNullOrWhiteSpace(world) || world.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Choose a world name without a directory or invalid characters.");
            var folder = TestWorld.Folder(Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR"), world,
                Environment.GetEnvironmentVariable("VSLIVE_MOD_SRC"));
            return Path.Combine(folder ?? GamePaths.Saves, world + ".vcdbs");
        }

        // The engine writes on asset finalization. Inspect only the gamedata row before Main.
        internal static byte[] ReadRecord(string world)
        {
            var path = FileFor(world);
            return File.Exists(path) ? ReadRecordIn(path) : null;
        }

        internal static byte[] ReadRecordIn(string path)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT data FROM gamedata LIMIT 1";
            query.CommandTimeout = 3;
            if (query.ExecuteScalar() is not byte[] data)
                throw new InvalidDataException("Cannot read the world header in " + Path.GetFileName(path));
            var save = SerializerUtil.Deserialize<SaveGame>(data);
            return save.GetData(ModJoin.RecordKey) ?? Array.Empty<byte>();
        }

        static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
        static byte[] expected;
        static string worldName;
        static List<ModJoin.Recorded> members = new();
        internal static IReadOnlyList<ModJoin.Recorded> Members => members;

        static string Digest(string world, byte[] record, string selected = "") =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                world.ToUpperInvariant() + "\0" + selected + "\0" + Convert.ToBase64String(record))));

        static string Receipt(string world, byte[] record) => Path.Combine(
            Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR"), "world-sources", Digest(world, record) + ".approved");

        // A downloaded save cannot silently point the compiler at arbitrary local paths.
        // Consent is specific to this world, this exact list and the selected source.
        static List<ModJoin.Recorded> Review(string world, string selected, byte[] raw, string consent)
        {
            if (raw == null) return new();
            var list = ModJoin.Read(raw);
            foreach (var r in list)
                if (r == null || string.IsNullOrWhiteSpace(r.Src) || !Path.IsPathFullyQualified(r.Src) ||
                    !Same.Equals(Path.GetFullPath(r.Src), r.Src) ||
                    !Same.Equals(Path.GetFileName(r.Src), r.Name) || string.IsNullOrWhiteSpace(r.Name))
                    throw new InvalidDataException("Invalid mod source in the world record. Restore the original record before Play.");
            bool legacy = list.Count == 0 || list.Any(x => string.IsNullOrEmpty(x.Id));
            bool known = !legacy && File.Exists(Receipt(world, raw));
            var moves = legacy ? new() : MovedMods.Find(list.Select(r => new MovedMods.Known(r.Name, r.Src, r.Id, r.Version)).ToList(), selected, IdIn, Older);
            var asks = moves.Where(m => m.Ask != null).Select(m => m.Ask).ToList();
            var now = list.Select((r, i) => moves.FirstOrDefault(m => m.At == i) is { } m ? r with { Src = m.To } : r).ToList();
            if (known && asks.Count == 0) return now;
            if (legacy && list.Any(r => Same.Equals(Path.GetFullPath(r.Src), selected)))
                throw new InvalidDataException("This older world lists only added mods. Open its original source folder, then select this world again. Recorded folders:\n" +
                    string.Join("\n", list.Select(r => r.Src)));
            // A yes counts for exactly what was asked: these moves, from these versions to those.
            string token = Digest(world, raw, string.Join("\0", moves.Select(m => m.To).Concat(asks).Prepend(selected)));
            if (token == consent) return now;
            Confirmation = token;
            throw new InvalidDataException((legacy ? "Older save. The original mod may be missing from its list."
                    : known ? "A mod of this world is played from another folder." : "Unrecognized world source list.") +
                string.Concat(asks.Select(a => "\n" + a)) +
                (asks.Count == 0 ? "" : "\nWhat the world has from a mod and the other copy lacks is lost.") +
                $"\nOnly continue if these are ALL the sources you trust for {world}. Missing mods can erase placed data.\n" +
                string.Join("\n", now.Select(r => r.Src).Append(selected).Distinct(Same)));
        }

        static (string Id, string Version)? IdIn(string folder)
        {
            try
            {
                var info = JsonConvert.DeserializeObject<ModInfo>(File.ReadAllText(Path.Combine(folder, "modinfo.json")));
                return info == null ? null : (info.ModID, info.Version);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }   // no mod there
        }

        static bool Older(string a, string b) => SemVer.TryParse(a, out var x) && SemVer.TryParse(b, out var y) && x < y;

        internal static ModInfo Inspect(string src)
        {
            if (MovedMods.OnNetwork(src)) throw new InvalidDataException($"{src} {MovedMods.NoNetwork}");
            string file = Path.Combine(src, "modinfo.json");
            if (!File.Exists(file)) throw new InvalidDataException($"Missing source. Restore {file} and retry.");
            ModInfo info;
            try { info = JsonConvert.DeserializeObject<ModInfo>(File.ReadAllText(file)); }
            catch (Exception e) { throw new InvalidDataException($"Cannot read {file}. {e.Message}", e); }
            if (info == null || string.IsNullOrWhiteSpace(info.ModID) || !ModInfo.IsValidModID(info.ModID))
                throw new InvalidDataException($"Invalid mod ID in {file}.");
            var error = ModDoctor.Check(src).FirstOrDefault(f => f.Severity == Severity.Error);
            if (error != null) throw new InvalidDataException($"{src} — {error}");
            return info;
        }

        internal static void CheckDependencies(ModInfo info, Dictionary<string, string> versions)
        {
            foreach (var dep in info.Dependencies)
            {
                if (!versions.TryGetValue(dep.ModID, out string version))
                    throw new InvalidDataException($"{info.ModID} needs {dep.ModID}. Include that source first.");
                if (!string.IsNullOrEmpty(dep.Version) && dep.Version != "*" &&
                    (!SemVer.TryParse(dep.Version, out var requested) || !SemVer.TryParse(version, out var provided) || provided < requested))
                    throw new InvalidDataException($"{info.ModID} needs {dep.ModID} {dep.Version}. Found {version}.");
            }
        }

        static Dictionary<string, string> Versions(IEnumerable<ModJoin.Recorded> mods)
        {
            var versions = new Dictionary<string, string>(Same);
            foreach (string id in new[] { "game", "creative", "survival" }) versions[id] = GameVersion.ShortGameVersion;
            foreach (var r in mods)
                if (!versions.TryAdd(r.Id, r.Version)) throw new InvalidDataException($"Duplicate mod ID {r.Id} in {r.Src}.");
            return versions;
        }

        internal static void CheckJoin(string src)
        {
            var info = Inspect(src);
            var versions = Versions(members);
            if (versions.ContainsKey(info.ModID)) throw new ApiError(409, $"Duplicate mod ID {info.ModID} in {src}.");
            CheckDependencies(info, versions);
        }

        internal static void CheckReload()
        {
            var versions = Versions(members);
            foreach (var r in members)
            {
                var info = Inspect(r.Src);
                if (!Same.Equals(info.ModID, r.Id) || info.Version != r.Version)
                    throw new ApiError(409, $"Restore {r.Id} {r.Version} in {r.Src} before reloading.");
                CheckDependencies(info, versions);
                LiveMod.Get(r.Name).CheckStagedCode();
            }
        }

        internal static void Prepare(string world, string selected, string consent = null)
        {
            selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
            if (MovedMods.OnNetwork(selected)) throw new InvalidDataException($"{selected} {MovedMods.NoNetwork}");   // before anything of it is recorded
            FinishRecovery(world);
            var raw = ReadRecord(world);
            var list = Review(world, selected, raw, consent);
            if (!list.Any(r => Same.Equals(r.Src, selected))) list.Add(new(Path.GetFileName(selected), selected));
            var names = new HashSet<string>(Same);
            var infos = new List<ModInfo>();
            var next = new List<ModJoin.Recorded>();
            foreach (var r in list)
            {
                if (!names.Add(r.Name)) throw new InvalidDataException($"Duplicate folder name {r.Name}. Use distinct source folder names.");
                ModHost.CheckFolder(r.Name, r.Src);
                var info = Inspect(r.Src);
                if (r.Id != null && !Same.Equals(r.Id, info.ModID))
                    throw new InvalidDataException($"Expected mod {r.Id} in {r.Src}, found {info.ModID}. Restore the original mod.");
                infos.Add(info);
                next.Add(r with { Id = info.ModID, Version = info.Version });
            }
            var versions = Versions(next);
            foreach (var info in infos) CheckDependencies(info, versions);
            // Compile providers before consumers so cross-mod dependencies resolve on reopen, while keeping editor Focus on selected.
            LiveMod selectedMod = null;
            foreach (var r in OrderForCompile(next, infos, selected))
            {
                var mod = LiveMod.Open(r.Src, ModHost.StagedOf(r.Name), r.Name);
                if (!mod.Compiled) throw new InvalidDataException($"{r.Id} failed to compile in {r.Src}.\n{mod.Errors.FirstOrDefault()}");
                mod.CheckStagedCode();
                if (Same.Equals(r.Src, selected)) selectedMod = mod;
            }
            if (selectedMod != null) LiveMod.SelectSource(selectedMod);
            worldName = world;
            expected = raw ?? Array.Empty<byte>();
            members = next;
            LiveCore.Log($"World sources checked for {world}: {string.Join(", ", members.Select(m => m.Id + " " + m.Version))}");
            if (raw != null)
                foreach (var was in ModJoin.Read(raw))
                    if (members.FirstOrDefault(m => Same.Equals(m.Id, was.Id)) is { } m && !Same.Equals(m.Src, was.Src))
                        LiveCore.Log($"{world} had {m.Id} in {was.Src}. It is played from {m.Src} now.");
        }

        static List<ModJoin.Recorded> OrderForCompile(List<ModJoin.Recorded> next, List<ModInfo> infos, string selected)
        {
            var indexed = next.Select((r, i) => (Record: r, Info: infos[i], Index: i))
                .OrderBy(x => Same.Equals(x.Record.Src, selected))
                .ToList();
            var result = new List<ModJoin.Recorded>(next.Count);
            var visited = new HashSet<int>();
            var visiting = new HashSet<int>();

            void Visit(int pos)
            {
                if (!visited.Add(pos)) return;
                visiting.Add(pos);
                var deps = indexed[pos].Info.Dependencies;
                if (deps != null)
                {
                    foreach (var dep in deps)
                    {
                        if (string.IsNullOrWhiteSpace(dep?.ModID)) continue;
                        for (int j = 0; j < indexed.Count; j++)
                        {
                            if (j == pos || visiting.Contains(j)) continue;
                            if (Same.Equals(indexed[j].Record.Id, dep.ModID) || Same.Equals(indexed[j].Record.Name, dep.ModID))
                            {
                                Visit(j);
                                break;
                            }
                        }
                    }
                }
                visiting.Remove(pos);
                result.Add(indexed[pos].Record);
            }

            for (int i = 0; i < indexed.Count; i++) Visit(i);
            return result;
        }

        internal static void Bind(ISaveGame save, string file)
        {
            var raw = save.GetData(ModJoin.RecordKey) ?? Array.Empty<byte>();
            if (!Same.Equals(Path.GetFullPath(file), Path.GetFullPath(FileFor(worldName))) ||
                !raw.SequenceEqual(expected)) throw new InvalidDataException("World source list changed during entry. Check the selected save.");
            Store(save, members);
        }

        // The game can die while a failed join is being undone, or another program can hold the save open.
        static void FinishRecovery(string world)
        {
            var checkpoint = new WorldCheckpoint(FileFor(world));
            WorldCheckpoint.Outcome found;
            string other;
            try { (found, other) = checkpoint.PutBackUnfinished(ReadRecordIn, TimeSpan.FromSeconds(5)); }
            catch (Exception e)
            {
                throw new InvalidDataException($"A mod failed while it joined {world}, and the save from just before that could not be put back: {e.Message}\n" +
                    $"Both are kept. Before the join: {checkpoint.Copy}\nAs the mod left it: {checkpoint.Save}\nClose any program that uses them and open the world again.", e);
            }
            var what = found switch
            {
                WorldCheckpoint.Outcome.PutBack => $"A mod did not finish joining {world}, so the world went back to how it was just before. As the mod left it: {other}",
                WorldCheckpoint.Outcome.PlayedSince => $"A mod did not finish joining {world}, but the save was changed after that, so it is left as it is. The world from before the join: {other}",
                WorldCheckpoint.Outcome.CopyUnreadable => $"A mod did not finish joining {world}. The copy from before the join cannot be read, so the world opens as the mod left it. The copy: {other}",
                _ => null,
            };
            // The editor shows this line in its list of edits.
            if (what != null) Failures.Add("World recovery", what);
            else if (found == WorldCheckpoint.Outcome.Finished) LiveCore.Log($"{world}: the last join finished. Its copy is not needed: {other}");
        }

        /// <summary>The mods this world records now. The result puts that list back, in the open save too when it is given one.</summary>
        internal static Action<ISaveGame> Remember()
        {
            var (list, bytes) = (members, expected);
            return save =>
            {
                (members, expected) = (list, bytes);
                save?.StoreData(ModJoin.RecordKey, bytes);
            };
        }

        internal static void Add(ISaveGame save, LiveMod mod, ModInfo info) =>
            Store(save, members.Append(new ModJoin.Recorded(mod.Name, mod.SrcDir, info.ModID, info.Version)).ToList());

        static void Store(ISaveGame save, List<ModJoin.Recorded> next)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(next));
            save.StoreData(ModJoin.RecordKey, bytes);
            members = next;
            expected = bytes;
            try
            {
                string path = Receipt(worldName, bytes);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "");
            }
            catch (Exception e) { LiveCore.Log("Source list will require review next time. " + e.Message); }
        }
    }
}
