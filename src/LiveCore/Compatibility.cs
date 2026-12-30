using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace VsLive
{
    public sealed partial class LiveMod
    {
        static readonly SemaphoreSlim checking = new(1, 1);

        // A single inventory of the inputs for staging and for both freshness
        // checks. Hash copied assets at the destination and parse the same handle we
        // hash for C# so a save cannot slip between fingerprinting and compilation.
        Dictionary<string, string> SavedFiles(string folder = null, List<SyntaxTree> trees = null)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            void Include(string path, bool code = false)
            {
                var relative = Path.GetRelativePath(srcDir, path);
                if (folder != null && !code)
                {
                    var copy = Path.Combine(folder, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy));
                    File.Copy(path, copy);
                    path = copy;
                }
                using var input = File.OpenRead(path);
                files.Add(relative, Convert.ToHexString(SHA256.HashData(input)));
                if (code && trees != null)
                {
                    input.Position = 0;
                    using var reader = new StreamReader(input);
                    trees.Add(Parse(path, reader.ReadToEnd()));
                }
            }

            Include(Path.Combine(srcDir, "modinfo.json"));
            // The stock loader looks beside modinfo.json for this optional icon.
            var icon = Path.Combine(srcDir, "modicon.png");
            if (File.Exists(icon)) Include(icon);
            var worldConfig = Path.Combine(srcDir, "worldconfig.json");
            if (File.Exists(worldConfig)) Include(worldConfig);
            foreach (var path in AssetPaths(Path.Combine(srcDir, "assets"))) Include(path);
            foreach (var path in SourceFiles()) Include(path, code: true);
            return files;
        }

        // Compile an independent snapshot of saved files, even with Apply on save off.
        // Never take a DLL from an earlier live generation (it may have in-memory edits).
        Dictionary<string, string> Package(string folder)
        {
            var trees = new List<SyntaxTree>();
            var files = SavedFiles(folder, trees);
            if (NoCode) return files;
            var snapshot = current.WithReferences(References()).RemoveAllSyntaxTrees().AddSyntaxTrees(trees);
            using var output = File.Create(Path.Combine(folder, Name + ".dll"));
            var result = snapshot.Emit(output);
            if (!result.Success)
                throw new InvalidDataException(Name + ": " + string.Join(", ", result.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));
            return files;
        }

        sealed record ComparisonInput(LiveMod Mod, string Root, int Generation, object Binding,
            object Membership, Dictionary<string, string> Files)
        {
            internal ComparisonInput(LiveMod mod) : this(mod, mod.SrcDir, mod.Gen, mod.loaded,
                mod.watcher, mod.SavedFiles()) { }

            internal void Check(Dictionary<string, string> actual)
            {
                foreach (var path in Files.Keys.Union(actual.Keys, StringComparer.Ordinal))
                    if (Files.GetValueOrDefault(path) != actual.GetValueOrDefault(path))
                        throw new IOException($"{Mod.Name}: {path} changed during the compatibility check. Run it again.");
            }

            internal bool StillActive => Mod.SrcDir == Root && Mod.Gen == Generation &&
                ReferenceEquals(Mod.loaded, Binding) && ReferenceEquals(Mod.watcher, Membership);
        }

        internal static async Task<object> CheckCompatibility(int timeoutSeconds)
        {
            if (!GameAccess.InWorld || Environment.GetEnvironmentVariable("VSLIVE_EDITOR") != "1")
                throw new ApiError(409, "open a test world in the editor first");
            if (timeoutSeconds is < 1 or > 300) throw new ApiError(400, "timeoutSeconds must be 1 to 300");
            if (!await checking.WaitAsync(0)) throw new ApiError(409, "a server check is already running");
            try { return await CheckServer(timeoutSeconds); }
            finally { checking.Release(); }
        }

        static async Task<object> CheckServer(int timeoutSeconds)
        {
            string profile = Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR"),
                "..", "compat1", Guid.NewGuid().ToString("N")));
            var selected = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var live = Array.Empty<string>();
            var ordinary = Array.Empty<string>();
            var errors = new List<string>();
            int? pid = null, exitCode = null;
            object Report(string result) => new { result, scope = "dedicated server startup only", profile, pid, exitCode,
                selected, live, ordinary, orderChanged = ordinary.Length != 0 && !live.SequenceEqual(ordinary), errors };
            var world = GameAccess.ServerWorld;
            ComparisonInput[] inputs;
            void CheckCurrent()
            {
                foreach (var input in inputs) input.Check(input.Mod.SavedFiles());
                if (world == null || !ReferenceEquals(GameAccess.ServerWorld, world) ||
                    !All.Where(m => m.InWorld && m.IsBound).SequenceEqual(inputs.Select(i => i.Mod)) ||
                    inputs.Any(i => !i.StillActive))
                    throw new IOException("The world or active mods changed during the compatibility check. Run it again.");
            }

            await compileGate.WaitAsync();
            try
            {
                var mods = All.Where(m => m.InWorld && m.IsBound).ToList();
                if (mods.Count < 2) throw new InvalidDataException("Open at least two mods together first.");
                if (mods.Select(m => m.OtherKindNow()).FirstOrDefault(why => why != null) is { } otherKind) throw new InvalidDataException(otherKind);
                var available = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach (string id in new[] { "game", "creative", "survival" }) available[id] = GameVersion.ShortGameVersion;
                inputs = mods.Select(m => new ComparisonInput(m)).ToArray();
                var sources = inputs.Select(i => (Input: i, Info: WorldMods.Inspect(i.Root))).ToList();
                foreach (var (_, info) in sources)
                {
                    if (!available.TryAdd(info.ModID, info.Version)) throw new InvalidDataException("Duplicate mod ID " + info.ModID);
                    selected.Add(info.ModID, info.Version);
                }
                live = await GameAccess.OnServer(api => api.ModLoader.Systems.Where(s => selected.ContainsKey(s.Mod.Info.ModID))
                    .Select(s => s.Mod.Info.ModID + "/" + s.GetType().FullName).ToArray());
                foreach (var (_, info) in sources) WorldMods.CheckDependencies(info, available);
                foreach (var (input, info) in sources)
                {
                    var dest = Path.Combine(profile, "Mods", info.ModID);
                    input.Check(input.Mod.Package(dest));
                    // VSL001 needs source to see OnJsonTesselation. The package has only the DLL.
                    var staged = Newtonsoft.Json.JsonConvert.DeserializeObject<ModInfo>(File.ReadAllText(Path.Combine(dest, "modinfo.json")));
                    if (staged == null || staged.ModID != info.ModID || staged.Version != info.Version)
                        throw new InvalidDataException("Mod identity changed during snapshot. Retry the check.");
                    WorldMods.CheckDependencies(staged, available);
                }
                CheckCurrent();
            }
            catch (Exception e)
            {
                errors.Add(e.Message);
                return Report(e is InvalidDataException ? "refused" : "inconclusive");
            }
            finally { compileGate.Release(); }

            File.WriteAllText(Path.Combine(profile, "selected.json"), JsonSerializer.Serialize(selected.Keys));
            var start = new ProcessStartInfo(Path.Combine(LiveCore.GameDir, "VintagestoryServer.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = profile,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "--dataPath", profile, "--ip", "127.0.0.1", "--port", "0", "--reducedthreads" })
                start.ArgumentList.Add(arg);
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("VSLIVE_")).ToArray()) start.Environment.Remove(key);
            start.Environment.Remove("DOTNET_MODIFIABLE_ASSEMBLIES");
            start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(LiveCore).Assembly.Location;
            start.Environment["VSLIVE_CHECK_PROFILE"] = profile;
            start.Environment["VSLIVE_LOG"] = Path.Combine(profile, "observer.log");
            start.Environment["APPDATA"] = start.Environment["LOCALAPPDATA"] = profile;
            using var process = Process.Start(start);
            pid = process.Id;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var stdout = File.Create(Path.Combine(profile, "stdout.txt"));
            using var stderr = File.Create(Path.Combine(profile, "stderr.txt"));
            var drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(stdout),
                process.StandardError.BaseStream.CopyToAsync(stderr));
            bool expired = false;
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                expired = true;
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
            }
            await drain;
            exitCode = process.ExitCode;
            if (expired) { errors.Add("Dedicated server timed out."); return Report("inconclusive"); }
            var log = Path.Combine(profile, "Logs", "server-main.log");
            if (File.Exists(log)) errors.AddRange(File.ReadLines(log)
                .Where(line => line.Contains("[Error]") || line.Contains("[Fatal]")).Take(15));
            var file = Path.Combine(profile, "observed.json");
            if (!File.Exists(file) || exitCode != 0)
            {
                errors.Add($"Server did not finish cleanly (exit {exitCode}). See the isolated logs.");
                return Report("inconclusive");
            }
            var observed = JsonSerializer.Deserialize<CompatibilityObserver.Snapshot>(File.ReadAllText(file));
            ordinary = observed.Order;
            errors.AddRange(observed.Errors);
            foreach (var (id, version) in selected)
                if (!observed.Versions.TryGetValue(id, out var actual) || actual != version)
                    errors.Add($"{id} {version} was not observed at server startup.");
            // Editing remains available while the server starts. Never let its
            // earlier verdict describe a different world, selection or saved tree.
            if (!compileGate.Wait(0))
            {
                errors.Add("A live change is in progress. Run the compatibility check again.");
                return Report("inconclusive");
            }
            try { CheckCurrent(); }
            catch (Exception e)
            {
                errors.Add(e.Message);
                return Report("inconclusive");
            }
            finally { compileGate.Release(); }
            if (errors.Count != 0) return Report("failed");
            if (!File.Exists(log) || !live.Order().SequenceEqual(ordinary.Order()))
            {
                errors.Add("Server log unavailable or different systems present. Compare the two system lists.");
                return Report("inconclusive");
            }
            return Report(live.SequenceEqual(ordinary) ? "passed" : "order differs");
        }
    }
}
