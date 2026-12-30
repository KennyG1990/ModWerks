using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

namespace VsLive
{
    /// <summary>Boot sequence and shared logging for the live core.</summary>
    public static class LiveCore
    {
        public static string GameDir { get; private set; }
        public static string JoinAddress { get; private set; }
        public static bool IsJoinMode => !string.IsNullOrEmpty(JoinAddress);
        static string logPath;
        static readonly object logLock = new();
        static int booted;

        public static void Log(string msg)
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [vs-live] {msg}";
            lock (logLock)
            {
                Console.WriteLine(line);
                if (logPath != null) File.AppendAllText(logPath, line + Environment.NewLine);
            }
        }

        public static void Boot()
        {
            if (Interlocked.Exchange(ref booted, 1) != 0) return;
            try
            {
                logPath = Environment.GetEnvironmentVariable("VSLIVE_LOG");
                if (logPath != null) Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                var configuredGame = Environment.GetEnvironmentVariable("VSLIVE_GAME_DIR");
                GameDir = !string.IsNullOrWhiteSpace(configuredGame) ? Path.GetFullPath(configuredGame) : AppContext.BaseDirectory;
                Log($"startup hook running before the engine's Main. process={Environment.ProcessPath}");

                // The game ships with this switch off in its runtimeconfig. Turn it back on
                // before anything reads it, so in-place code updates are allowed.
                AppContext.SetSwitch("System.Reflection.Metadata.MetadataUpdater.IsSupported", true);
                AssemblyLoadContext.Default.Resolving += ResolveFromGameDirs;
                AppDomain.CurrentDomain.AssemblyResolve += ResolveLiveModDependency;

                if (Environment.GetEnvironmentVariable("VSLIVE_CHECK_PROFILE") is { Length: > 0 } profile)
                {
                    CompatibilityObserver.Install(profile);
                    return;
                }
                Stage2();
            }
            catch (Exception e)
            {
                if (Environment.GetEnvironmentVariable("VSLIVE_EDITOR") == "1")
                {
                    // An editor startup failure must not let the unpatched client open a save.
                    try
                    {
                        var file = Environment.GetEnvironmentVariable("VSLIVE_ENTRY_RESULT");
                        if (file != null) File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(
                            new { message = e.Message, confirmation = WorldMods.Confirmation }));
                        Log("Play refused before world load: " + e);
                    }
                    finally { Environment.Exit(4); }
                }
                Log("BOOT FAILED: " + e);
                if (Environment.GetEnvironmentVariable("VSLIVE_CHECK_PROFILE") != null) Environment.Exit(5);
            }
        }

        // Harmony and Roslyn live in the game's Lib folder; make sure they resolve from there,
        // along with any already-loaded live dependency mod assembly (MODDEPS-1).
        // The folders come first: LiveMod itself needs Roslyn to start, so asking it for Roslyn asks a list that is not there
        // yet. The stock server of the compatibility check could not start because of that.
        static Assembly ResolveFromGameDirs(AssemblyLoadContext ctx, AssemblyName name)
        {
            foreach (var dir in new[] { GameDir, Path.Combine(GameDir, "Lib") })
            {
                var path = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
            }
            return LiveMod.Get(name.Name)?.Loaded;
        }

        static Assembly ResolveLiveModDependency(object sender, ResolveEventArgs args)
        {
            var shortName = new AssemblyName(args.Name).Name;
            return shortName != null ? LiveMod.Get(shortName)?.Loaded : null;
        }

        // Separate method so Harmony/Roslyn types are only touched after the resolver is in place.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Stage2()
        {
            Log($"MetadataUpdater.IsSupported={System.Reflection.Metadata.MetadataUpdater.IsSupported}, " +
                $"DOTNET_MODIFIABLE_ASSEMBLIES={Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES")}");
            var engine = Checks.EngineAccess.Start(GameDir);
            Log($"engine check: Vintage Story {engine.GameVersion}, {engine.Checked} members checked, {engine.Missing.Count} missing, {engine.Milliseconds:0} ms");
            foreach (var problem in engine.Sentences()) Log("ENGINE CHANGED: " + problem);
            EnginePatches.Install();
            ModHost.Init();
            var rawJoin = Environment.GetEnvironmentVariable("VSLIVE_JOIN");
            if (!string.IsNullOrWhiteSpace(rawJoin))
            {
                JoinAddress = VsLive.Checks.LoopbackAddress.NormalizeOrThrow(rawJoin);
                Log($"join mode active: connecting to loopback server {JoinAddress} (no local server)");
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VSLIVE_MOD_SRC")) &&
                    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VSLIVE_MOD_OUT")))
                    LiveMod.Init();
            }
            else if (Environment.GetEnvironmentVariable("VSLIVE_EDITOR") == "1")
                WorldMods.Prepare(Environment.GetEnvironmentVariable("VSLIVE_WORLD"), Environment.GetEnvironmentVariable("VSLIVE_MOD_SRC"),
                    Environment.GetEnvironmentVariable("VSLIVE_CONFIRM_SET"));
            else LiveMod.Init();
            AgentApi.Start();
        }
    }
}
