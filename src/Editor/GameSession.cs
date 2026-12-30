using System.Diagnostics;
using System.IO;
using VsLive.Checks;

namespace VsLive.Editor
{
    /// <summary>Where things are: the game install, the engine host, the live core, the mod being edited, run output.</summary>
    sealed class EditorPaths
    {
        public string Root, GameDir, EngineExe, LiveCore, ModDir, ModName, RunDir, DataPath, GameLogs, PlayStyle;
        public string JoinAddress, JoinPassword;
        public List<string> AddModPaths = new();
        public bool ExplicitMod, ExplicitDataPath;
        public int ApiPort = 47800;
        public bool Headless;
        public int? InitialWidth, InitialHeight;

        public static string NormalizePlayStyle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return raw.Trim().ToLowerInvariant() switch
            {
                "standard" or "survival" or "surviveandbuild" => "preset-surviveandbuild",
                "exploration" => "preset-exploration",
                "wilderness" or "wildernesssurvival" => "preset-wildernesssurvival",
                "homosapiens" => "preset-homosapiens",
                "creative" or "creativebuilding" => "creativebuilding",
                _ => raw.Trim(),
            };
        }

        public static EditorPaths From(string[] args)
        {
            string Arg(string name)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                        return i + 1 < args.Length ? args[i + 1] : "";
                    if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                        return args[i][(name.Length + 1)..];
                }
                return null;
            }

            // The editor builds into <repo>\bin, next to VsLive.Engine.exe and LiveCore.dll.
            var bin = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var root = Path.GetDirectoryName(bin);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var explicitModArg = Arg("--mod");
            var modDir = Path.GetFullPath(explicitModArg ?? Path.Combine(root, "samples", "LiveSpike"));
            var runDir = Path.Combine(root, "run", "editor");
            var rawJoin = Arg("--join") ?? Environment.GetEnvironmentVariable("VSLIVE_JOIN");
            string joinAddress = rawJoin != null ? LoopbackAddress.NormalizeOrThrow(rawJoin) : null;
            var joinPassword = Arg("--pw") ?? Arg("--join-password") ?? Environment.GetEnvironmentVariable("VSLIVE_JOIN_PW");
            var explicitDataPathArg = Arg("--dataPath") ?? Environment.GetEnvironmentVariable("VSLIVE_DATA_PATH");
            var dataPath = Path.GetFullPath(explicitDataPathArg ?? (joinAddress != null
                ? Path.Combine(runDir, "join-" + Guid.NewGuid().ToString("N")[..8], "data")
                : Path.Combine(runDir, "data")));
            var playStyle = NormalizePlayStyle(Arg("--playStyle") ?? Environment.GetEnvironmentVariable("VSLIVE_PLAYSTYLE"));
            var apiPort = int.TryParse(Environment.GetEnvironmentVariable("VSLIVE_API_PORT"), out int envPort) && envPort is > 0 and <= 65534 ? envPort : 47800;
            var addModPaths = new List<string>();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "--api-port" && int.TryParse(args[i + 1], out int p) && p is > 0 and <= 65534) apiPort = p;
                else if (string.Equals(args[i], "--addModPath", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args[i + 1]))
                    addModPaths.Add(Path.GetFullPath(args[i + 1]));
                else if (string.Equals(args[i], "--mod-paths", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    foreach (var part in args[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        addModPaths.Add(Path.GetFullPath(part));
                }
            }
            if (Environment.GetEnvironmentVariable("VSLIVE_ADD_MOD_PATHS") is { Length: > 0 } envMods)
            {
                foreach (var part in envMods.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    addModPaths.Add(Path.GetFullPath(part));
            }
            bool headless = args.Contains("--headless") || Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1";
            int? initialWidth = int.TryParse(Arg("--width"), out int rw) ? Math.Clamp(rw, 900, 3840) : null;
            int? initialHeight = int.TryParse(Arg("--height"), out int rh) ? Math.Clamp(rh, 600, 2160) : null;
            return new EditorPaths
            {
                ApiPort = apiPort,
                Headless = headless,
                InitialWidth = initialWidth,
                InitialHeight = initialHeight,
                Root = root,
                GameDir = Path.GetFullPath(Arg("--game") ?? Environment.GetEnvironmentVariable("VSLIVE_GAME_DIR") ?? Path.Combine(appData, "Vintagestory")),
                EngineExe = Path.Combine(bin, "VsLive.Engine.exe"),
                LiveCore = Path.Combine(bin, "LiveCore.dll"),
                ModDir = modDir,
                ModName = Path.GetFileName(modDir),
                RunDir = runDir,
                DataPath = dataPath,
                GameLogs = Path.Combine(dataPath, "Logs"),
                PlayStyle = playStyle,
                JoinAddress = joinAddress,
                JoinPassword = joinPassword,
                AddModPaths = addModPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                ExplicitMod = !string.IsNullOrWhiteSpace(explicitModArg),
                ExplicitDataPath = !string.IsNullOrWhiteSpace(explicitDataPathArg),
            };
        }

        public string LiveLog => Path.Combine(RunDir, "vs-live.log");
    }

    /// <summary>One run of the stripped VsLive.Engine host with the live core attached.</summary>
    sealed class GameSession
    {
        public Process Process { get; private set; }
        public IntPtr Window { get; private set; }
        public string Secret { get; private set; }
        public string JoinAddress { get; private set; }
        public bool ScrubSignIn { get; private set; }
        EditorPaths paths;
        string world;
        string testFolder;
        public string EntryResult { get; private set; }

        static (string CoreDll, string StagedEngine) StageEngineAndCore(EditorPaths paths)
        {
            if (!File.Exists(paths.LiveCore)) throw new FileNotFoundException("LiveCore.dll is missing; build src/LiveCore first.", paths.LiveCore);
            if (!File.Exists(paths.EngineExe)) throw new FileNotFoundException("VsLive.Engine.exe is missing; build src/Engine first.", paths.EngineExe);
            if (!File.Exists(Path.Combine(paths.GameDir, "VintagestoryLib.dll")) ||
                !Directory.Exists(Path.Combine(paths.GameDir, "assets")))
                throw new DirectoryNotFoundException($"Vintage Story read-only install files were not found in {paths.GameDir}.");

            Directory.CreateDirectory(paths.RunDir);
            foreach (var join in Directory.GetDirectories(paths.RunDir, "join-*"))   // of a game that ended together with its editor
                VsLive.Checks.LoopbackAddress.ScrubCopiedSignIn(Path.Combine(join, "data"));
            VsLive.Checks.FileHolders.DeleteWhenFree(paths.LiveLog);

            // The engine runs its own copies of VsLive.Engine and LiveCore, so bin can be rebuilt independently.
            // The previous engine holds those copies until it exits.
            WaitForLastEngine(paths);
            var core = Path.Combine(paths.RunDir, "core");
            Directory.CreateDirectory(core);
            foreach (var ext in new[] { ".dll", ".pdb" })
            {
                var from = Path.ChangeExtension(paths.LiveCore, ext);
                if (File.Exists(from)) VsLive.Checks.FileHolders.CopyWhenFree(from, Path.Combine(core, "LiveCore" + ext));
            }
            var engineStage = Path.Combine(paths.RunDir, "engine");
            Directory.CreateDirectory(engineStage);
            foreach (var ext in new[] { ".exe", ".dll", ".pdb", ".runtimeconfig.json", ".deps.json" })
            {
                var from = Path.ChangeExtension(paths.EngineExe, ext);
                if (File.Exists(from)) VsLive.Checks.FileHolders.CopyWhenFree(from, Path.Combine(engineStage, "VsLive.Engine" + ext));
            }
            return (Path.Combine(core, "LiveCore.dll"), Path.Combine(engineStage, "VsLive.Engine.exe"));
        }

        public static GameSession Start(EditorPaths paths, string world, bool applyOnSave, string confirmation = null, string gameSecret = null)
        {
            var testFolder = Checks.TestWorld.Folder(paths.RunDir, world, paths.ModDir);
            var modRoot = Path.Combine(paths.RunDir, "modroots", paths.ModName.ToLowerInvariant());
            Directory.CreateDirectory(modRoot);
            var (coreDll, stagedEngine) = StageEngineAndCore(paths);
            Directory.CreateDirectory(paths.DataPath);

            var psi = new ProcessStartInfo(stagedEngine) { UseShellExecute = false, WorkingDirectory = paths.GameDir };
            psi.ArgumentList.Add("--game");
            psi.ArgumentList.Add(paths.GameDir);
            psi.ArgumentList.Add("--dataPath");
            psi.ArgumentList.Add(paths.DataPath);
            psi.ArgumentList.Add("--addModPath");
            psi.ArgumentList.Add(modRoot);
            psi.ArgumentList.Add("--openWorld");
            psi.ArgumentList.Add(world);
            var normalizedPlayStyle = EditorPaths.NormalizePlayStyle(paths.PlayStyle);
            if (!string.IsNullOrWhiteSpace(normalizedPlayStyle))
            {
                psi.ArgumentList.Add("--playStyle");
                psi.ArgumentList.Add(normalizedPlayStyle);
            }
            psi.Environment["VSLIVE_API_PORT"] = paths.ApiPort.ToString();
            if (!string.IsNullOrEmpty(gameSecret))
                psi.Environment["VSLIVE_GAME_SECRET"] = gameSecret;
            psi.Environment["DOTNET_MODIFIABLE_ASSEMBLIES"] = "debug";
            psi.Environment["VSLIVE_LOG"] = paths.LiveLog;
            psi.Environment["VSLIVE_MOD_SRC"] = paths.ModDir;
            psi.Environment["VSLIVE_MOD_OUT"] = Path.Combine(modRoot, paths.ModName.ToLowerInvariant());
            psi.Environment["VSLIVE_MOD_ROOT"] = modRoot;
            psi.Environment["VSLIVE_RUN_DIR"] = paths.RunDir;
            psi.Environment["VSLIVE_GAME_DIR"] = paths.GameDir;
            psi.Environment["VSLIVE_DATA_PATH"] = paths.DataPath;
            psi.Environment["VSLIVE_CORE_DLL"] = coreDll;
            psi.Environment["VSLIVE_MOD_ASM"] = paths.ModName;
            psi.Environment["VSLIVE_EDITOR"] = "1";
            if (paths.Headless) psi.Environment["VSLIVE_HEADLESS"] = "1";
            psi.Environment["VSLIVE_WORLD"] = world;
            var entryResult = Path.Combine(paths.RunDir, "entry-" + Guid.NewGuid().ToString("N") + ".json");
            psi.Environment["VSLIVE_ENTRY_RESULT"] = entryResult;
            psi.Environment["VSLIVE_CONFIRM_SET"] = confirmation ?? "";
            psi.Environment["VSLIVE_APPLY_ON_SAVE"] = applyOnSave ? "1" : "0";
            var process = Process.Start(psi);
            File.WriteAllText(EnginePidFile(paths), process.Id.ToString());
            return new GameSession { Process = process, paths = paths, world = world, EntryResult = entryResult, testFolder = testFolder, Secret = gameSecret };
        }

        public static GameSession StartJoin(
            EditorPaths paths,
            string joinAddress,
            string joinPassword,
            IReadOnlyList<string> addModPaths,
            bool includeOpenMod,
            string gameSecret = null)
        {
            string normalizedJoin = LoopbackAddress.NormalizeOrThrow(joinAddress);
            var (coreDll, stagedEngine) = StageEngineAndCore(paths);
            Directory.CreateDirectory(paths.DataPath);

            var psi = new ProcessStartInfo(stagedEngine) { UseShellExecute = false, WorkingDirectory = paths.GameDir };
            psi.ArgumentList.Add("--game");
            psi.ArgumentList.Add(paths.GameDir);
            psi.ArgumentList.Add("--dataPath");
            psi.ArgumentList.Add(paths.DataPath);
            psi.ArgumentList.Add("--connect");
            psi.ArgumentList.Add(normalizedJoin);
            if (!string.IsNullOrEmpty(joinPassword))
            {
                psi.ArgumentList.Add("--pw");
                psi.ArgumentList.Add(joinPassword);
            }

            // The game takes this option once, with every folder behind it. Given twice, it ends the game before it has begun.
            var modPaths = new List<string>();
            void AddModPath(string dir) { if (!modPaths.Contains(dir, StringComparer.OrdinalIgnoreCase)) modPaths.Add(dir); }
            if (includeOpenMod && Directory.Exists(paths.ModDir))
            {
                var modRoot = Path.Combine(paths.RunDir, "modroots", paths.ModName.ToLowerInvariant());
                Directory.CreateDirectory(modRoot);
                AddModPath(Path.GetFullPath(modRoot));
                psi.Environment["VSLIVE_MOD_SRC"] = paths.ModDir;
                psi.Environment["VSLIVE_MOD_OUT"] = Path.Combine(modRoot, paths.ModName.ToLowerInvariant());
                psi.Environment["VSLIVE_MOD_ROOT"] = modRoot;
                psi.Environment["VSLIVE_MOD_ASM"] = paths.ModName;
            }
            else
            {
                psi.Environment.Remove("VSLIVE_MOD_SRC");
                psi.Environment.Remove("VSLIVE_MOD_OUT");
                psi.Environment.Remove("VSLIVE_MOD_ROOT");
                psi.Environment.Remove("VSLIVE_MOD_ASM");
            }

            if (addModPaths != null)
            {
                foreach (var dir in addModPaths)
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    var full = Path.GetFullPath(dir);
                    if (Directory.Exists(full)) AddModPath(full);
                }
            }
            if (modPaths.Count > 0) psi.ArgumentList.Add("--addModPath");
            foreach (var dir in modPaths) psi.ArgumentList.Add(dir);

            psi.Environment["VSLIVE_API_PORT"] = paths.ApiPort.ToString();
            if (!string.IsNullOrEmpty(gameSecret))
                psi.Environment["VSLIVE_GAME_SECRET"] = gameSecret;
            psi.Environment["DOTNET_MODIFIABLE_ASSEMBLIES"] = "debug";
            psi.Environment["VSLIVE_LOG"] = paths.LiveLog;
            psi.Environment["VSLIVE_RUN_DIR"] = paths.RunDir;
            psi.Environment["VSLIVE_GAME_DIR"] = paths.GameDir;
            psi.Environment["VSLIVE_DATA_PATH"] = paths.DataPath;
            psi.Environment["VSLIVE_CORE_DLL"] = coreDll;
            psi.Environment["VSLIVE_EDITOR"] = "1";
            psi.Environment["VSLIVE_JOIN"] = normalizedJoin;
            psi.Environment["VSLIVE_SCRUB_SIGNIN"] = "1";
            if (paths.Headless) psi.Environment["VSLIVE_HEADLESS"] = "1";
            var entryResult = Path.Combine(paths.RunDir, "entry-" + Guid.NewGuid().ToString("N") + ".json");
            psi.Environment["VSLIVE_ENTRY_RESULT"] = entryResult;
            var process = Process.Start(psi);
            File.WriteAllText(EnginePidFile(paths), process.Id.ToString());
            return new GameSession
            {
                Process = process,
                paths = paths,
                world = normalizedJoin,
                EntryResult = entryResult,
                Secret = gameSecret,
                JoinAddress = normalizedJoin,
                ScrubSignIn = true,
            };
        }

        static string EnginePidFile(EditorPaths paths) => Path.Combine(paths.RunDir, "engine.pid");

        /// <summary>
        /// Waits for the engine this editor started last time to exit. A crashed engine is torn down by Windows
        /// error reporting and keeps the live core open meanwhile, so starting at once failed.
        /// </summary>
        static void WaitForLastEngine(EditorPaths paths)
        {
            var file = EnginePidFile(paths);
            if (!File.Exists(file) || !int.TryParse(File.ReadAllText(file).Trim(), out int pid)) return;
            Process old;
            try { old = Process.GetProcessById(pid); } catch (ArgumentException) { return; }
            using (old)
            {
                bool same;
                try { same = old.ProcessName.Equals("VsLive.Engine", StringComparison.OrdinalIgnoreCase) && old.StartTime <= File.GetLastWriteTime(file).AddSeconds(5); }
                catch (Exception) { return; }   // it exited while we looked
                if (!same) return;              // the id now belongs to another program
                if (!old.WaitForExit(90_000))
                    throw new IOException($"The engine from the last run (process {pid}) has not exited and still holds the live core. " +
                                          "If its window is gone, end it in Task Manager, then press Play again.");
            }
        }


        public bool HasExited => Process.HasExited;
        public string ExitCode => Process.HasExited ? $"0x{Process.ExitCode:x}" : "still running";

        /// <summary>Waits for the game to open its window; returns zero if the game exits first.</summary>
        public async Task<IntPtr> WaitForWindowAsync(TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until && !Process.HasExited)
            {
                var h = Native.FindMainWindow(Process.Id);
                if (h != IntPtr.Zero) return Window = h;
                await Task.Delay(200);
            }
            return IntPtr.Zero;
        }

        // A refusal or silence never authorizes a window close or kill.
        // Return null only when this session's process has actually exited.
        public async Task<string> StopAsync(TimeSpan quiet)
        {
            if (Process.HasExited) return null;
            try
            {
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
                if (!string.IsNullOrEmpty(Secret))
                    http.DefaultRequestHeaders.TryAddWithoutValidation("X-VsLive-Secret", Secret);
                using var body = new System.Net.Http.StringContent(System.Text.Json.JsonSerializer.Serialize(new { process = Process.Id }));
                using var response = await http.PostAsync($"http://127.0.0.1:{paths.ApiPort}/quit", body);
                if (!response.IsSuccessStatusCode)
                {
                    var reply = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync());
                    return (string)reply?["error"] ?? "Stop was refused. Check the game log.";
                }
            }
            catch (Exception e)
            {
                return Process.HasExited ? null : $"Stop was not confirmed. Check the game and retry. {e.Message}";
            }
            var lastChange = DateTime.UtcNow;
            var giveUp = DateTime.UtcNow.AddMinutes(15);
            long last = Progress();
            while (!Process.HasExited && DateTime.UtcNow < giveUp)
            {
                await Task.Delay(500);
                long now = Progress();
                if (now != last) { last = now; lastChange = DateTime.UtcNow; }
                else if (DateTime.UtcNow - lastChange > quiet) break;
            }
            return Process.HasExited ? null : "The game is still closing. Check the save log before retrying Stop.";
        }

        // Sizes and write times of the world's save files and the server logs: they move while the game saves.
        long Progress()
        {
            long sum = 0;
            try
            {
                var data = Path.GetDirectoryName(paths.GameLogs);
                var files = Directory.GetFiles(testFolder ?? Path.Combine(data, "Saves"), world + ".vcdbs*")
                    .Concat(Directory.GetFiles(paths.GameLogs, "server-*.log"))
                    .Concat(Directory.GetFiles(paths.GameLogs, "client-*.log"));
                if (File.Exists(paths.LiveLog)) files = files.Append(paths.LiveLog);
                foreach (var f in files) { var i = new FileInfo(f); sum += i.Length ^ i.LastWriteTimeUtc.Ticks; }
            }
            catch { }
            return sum;
        }
    }
}
