using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using Newtonsoft.Json.Linq;
using Vintagestory;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace VsLive.Engine
{
    internal static class Program
    {
        static string gameDir;
        static string gameLibDir;
        static string gameModsDir;
        static string engineBinDir;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string lpPathName);

        [STAThread]
        static void Main(string[] args)
        {
            engineBinDir = AppContext.BaseDirectory;
            if (args.Length > 0 && args[0] == "--check-game") { Environment.Exit(CheckGame(args)); return; }
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            string rawGame = ReadArg(args, "--game")
                ?? Environment.GetEnvironmentVariable("VSLIVE_GAME_DIR")
                ?? Path.Combine(appData, "Vintagestory");
            gameDir = Path.GetFullPath(rawGame);
            gameLibDir = Path.Combine(gameDir, "Lib");
            gameModsDir = Path.Combine(gameDir, "Mods");

            if (!File.Exists(Path.Combine(gameDir, "VintagestoryLib.dll")) ||
                !Directory.Exists(Path.Combine(gameDir, "assets")))
            {
                throw new DirectoryNotFoundException(
                    $"Vintage Story engine assets/libraries not found in read-only install directory: {gameDir}");
            }

            string rawData = ReadArg(args, "--dataPath")
                ?? Environment.GetEnvironmentVariable("VSLIVE_DATA_PATH")
                ?? Path.Combine(
                    Environment.GetEnvironmentVariable("VSLIVE_RUN_DIR")
                    ?? Path.GetFullPath(Path.Combine(engineBinDir, "..", "run", "editor")),
                    "data");
            string dataPath = Path.GetFullPath(rawData);

            // Configure BaseDirectory, MetadataUpdater, and read-only assembly/native resolvers
            // BEFORE invoking any method whose IL references VintagestoryLib/API types.
            AppContext.SetSwitch("System.Reflection.Metadata.MetadataUpdater.IsSupported", true);
            string baseDir = Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", baseDir);
            Environment.CurrentDirectory = gameDir;

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            Environment.SetEnvironmentVariable("PATH", gameDir + Path.PathSeparator + gameLibDir + Path.PathSeparator + currentPath);
            SetDllDirectory(gameLibDir);

            AssemblyLoadContext.Default.Resolving += ResolveManaged;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveUnmanaged;

            if (args.Contains("--check-start")) { CheckStart(); return; }
            RunHost(args, dataPath, appData);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CheckStart()
        {
            try { GameStart.Hooks(); GameStart.TryHooks(); }
            catch (Exception e) { Console.WriteLine("FAIL the game would not start: " + e); Console.Out.Flush(); Environment.Exit(1); }
            Console.WriteLine("the hooks on the game's start hold");
            Console.Out.Flush();
            Environment.Exit(0);
        }

        static string ReadArg(string[] args, string key)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                    return i + 1 < args.Length ? args[i + 1] : null;
                if (args[i].StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    return args[i][(key.Length + 1)..];
            }
            return null;
        }

        static bool ValidateConnectArgs(string[] args)
        {
            bool hasConnect = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? string.Empty;
                if (a.Equals("--connect", StringComparison.OrdinalIgnoreCase) || a.Equals("-c", StringComparison.Ordinal))
                {
                    hasConnect = true;
                    if (i + 1 >= args.Length)
                        throw new ArgumentException("Specify a loopback host[:port] after " + a + ".");
                    VsLive.Checks.LoopbackAddress.NormalizeOrThrow(args[++i]);
                }
                else if (a.StartsWith("--connect=", StringComparison.OrdinalIgnoreCase))
                {
                    hasConnect = true;
                    VsLive.Checks.LoopbackAddress.NormalizeOrThrow(a["--connect=".Length..]);
                }
                else if (a.Length > 2 && a.StartsWith("-c", StringComparison.Ordinal))
                {
                    hasConnect = true;
                    VsLive.Checks.LoopbackAddress.NormalizeOrThrow(a[2..]);
                }
            }
            return hasConnect;
        }

        static string[] BuildEngineArgs(string[] rawArgs, string dataPath, string logPath)
        {
            var result = new List<string>(rawArgs.Length + 4);
            for (int i = 0; i < rawArgs.Length; i++)
            {
                string a = rawArgs[i];
                if (new[] { "--game=", "--dataPath=", "--logPath=" }.Any(own => a.StartsWith(own, StringComparison.OrdinalIgnoreCase))) continue;   // read already; the game refuses one that comes twice
                if (a.Equals("--game", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--dataPath", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--logPath", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < rawArgs.Length) i++;
                    continue;
                }
                result.Add(a);
            }
            result.Add("--dataPath");
            result.Add(dataPath);
            result.Add("--logPath");
            result.Add(logPath);
            return result.ToArray();
        }

        static Assembly ResolveManaged(AssemblyLoadContext ctx, AssemblyName name)
        {
            string file = name.Name + ".dll";
            foreach (string dir in new[] { gameDir, gameLibDir, gameModsDir, engineBinDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string candidate = Path.Combine(dir, file);
                if (File.Exists(candidate))
                    return ctx.LoadFromAssemblyPath(candidate);
            }
            return null;
        }

        static IntPtr ResolveUnmanaged(Assembly assembly, string unmanagedDllName)
        {
            foreach (string dir in new[] { gameLibDir, gameDir })
            {
                foreach (string name in new[] { unmanagedDllName, unmanagedDllName + ".dll", "lib" + unmanagedDllName + ".dll" })
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                        return handle;
                }
            }
            return IntPtr.Zero;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunHost(string[] rawArgs, string dataPath, string appData)
        {
            bool hasConnect = ValidateConnectArgs(rawArgs);

            string logPath = Path.Combine(dataPath, "Logs");
            string[] engineArgs = BuildEngineArgs(rawArgs, dataPath, logPath);

            GamePaths.DataPath = dataPath;
            GamePaths.CustomLogPath = logPath;
            GamePaths.EnsurePathsExist();

            AppDomain.CurrentDomain.AssemblyResolve += AssemblyResolver.AssemblyResolve;
            bool scrubSignIn = hasConnect || Environment.GetEnvironmentVariable("VSLIVE_SCRUB_SIGNIN") == "1";
            var copied = VsLive.Checks.LoopbackAddress.CopiedSignIn(dataPath);   // as it is now: the player may sign out or in while this plays
            void Forget()
            {
                if (scrubSignIn) VsLive.Checks.LoopbackAddress.ScrubCopiedSignIn(dataPath);
                else if (copied != null) VsLive.Checks.LoopbackAddress.RemoveCopiedSignIn(dataPath, copied: copied);
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Forget();

            SeedPrivateSettings(appData);
            BootLiveCore();

            try
            {
                GameStart.Run(engineArgs);
            }
            finally
            {
                Forget();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedPrivateSettings(string appData)
        {
            // Touch ClientSettings.Inst only after GamePaths.DataPath points to our private folder.
            _ = ClientSettings.Inst;

            if (string.IsNullOrEmpty(ClientSettings.Sessionkey) || string.IsNullOrEmpty(ClientSettings.PlayerUID))
            {
                string realSettings = Path.Combine(appData, "VintagestoryData", "clientsettings.json");
                if (File.Exists(realSettings))
                {
                    try
                    {
                        using var fs = new FileStream(realSettings, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(fs);
                        var obj = JObject.Parse(reader.ReadToEnd());
                        if (obj["stringSettings"] is JObject strings)
                        {
                            string GetStr(string k) => strings.Property(k, StringComparison.OrdinalIgnoreCase)?.Value?.Value<string>();
                            if (GetStr("sessionkey") is { Length: > 0 } sk) ClientSettings.Sessionkey = sk;
                            if (GetStr("sessionsignature") is { Length: > 0 } ss) ClientSettings.SessionSignature = ss;
                            if (GetStr("playeruid") is { Length: > 0 } uid) ClientSettings.PlayerUID = uid;
                            if (GetStr("playername") is { Length: > 0 } pn) ClientSettings.PlayerName = pn;
                            if (GetStr("useremail") is { Length: > 0 } em) ClientSettings.UserEmail = em;
                            if (GetStr("entitlements") is { Length: > 0 } ent) ClientSettings.Entitlements = ent;
                        }
                        if (obj["boolSettings"] is JObject bools &&
                            bools.Property("hasgameserver", StringComparison.OrdinalIgnoreCase)?.Value is JValue hv &&
                            hv.Value is bool hasServer)
                        {
                            ClientSettings.HasGameServer = hasServer;
                        }
                    }
                    catch (Exception)
                    {
                        // Leave defaults cleanly if real settings file is unavailable or malformed.
                    }
                }
            }

            ClientSettings.MultipleInstances = true;
            ClientSettings.SkipNvidiaProfileCheck = true;
            ClientSettings.PauseGameOnLostFocus = false;
            ClientSettings.GameWindowMode = 0;
            ClientSettings.WindowBorder = 0;
            ClientSettings.ModPaths = new List<string> { "Mods", GamePaths.DataPathMods };

            if (Environment.GetEnvironmentVariable("VSLIVE_MUTE") == "1")
            {
                ClientSettings.MasterSoundLevel = 0;
                ClientSettings.MusicLevel = 0;
            }

            ClientSettings.Inst.Save(true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void BootLiveCore()
        {
            string coreDll = Environment.GetEnvironmentVariable("VSLIVE_CORE_DLL");
            if (string.IsNullOrWhiteSpace(coreDll))
                coreDll = Path.Combine(engineBinDir, "LiveCore.dll");
            coreDll = Path.GetFullPath(coreDll);

            var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(coreDll);
            var type = asm.GetType("VsLive.LiveCore", throwOnError: true);
            var boot = type.GetMethod("Boot", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException("VsLive.LiveCore.Boot() not found.");
            boot.Invoke(null, null);
        }

        /// <summary>
        /// Says whether an installed game still has everything vs-live reaches into, without starting it:
        /// VsLive.Engine.exe --check-game [game folder]. Exit code 0 when it has.
        /// </summary>
        static int CheckGame(string[] args)
        {
            var dir = args.Length > 1 ? args[1] : Environment.GetEnvironmentVariable("VSLIVE_GAME_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vintagestory");
            var members = VsLive.Checks.EngineMembers.Built();
            var report = members.Check(dir);
            foreach (var f in members.Features)
                Console.WriteLine($"{f.Name}{(f.Core ? " (core)" : "")}: {f.Members.Sum(m => Math.Max(1, m.Value.Length))} members in {string.Join(", ", f.Files)}");
            Console.WriteLine($"Vintage Story {report.GameVersion}: {report.Checked} members checked, {report.Missing.Count} missing, {report.Milliseconds:0} ms");
            foreach (var problem in report.Sentences()) Console.WriteLine("MISSING  " + problem);
            Console.Out.Flush();
            return report.Missing.Count == 0 ? 0 : 1;
        }
    }
}
