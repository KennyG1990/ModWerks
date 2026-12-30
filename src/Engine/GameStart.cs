using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.ClientNative;
using VSPlatform;

namespace VsLive.Engine
{
    /// <summary>
    /// The game starts itself, with its own ClientProgram. Nothing of that is written again here: what a game
    /// inside an editor needs otherwise is changed from outside, before it starts.
    /// </summary>
    internal static class GameStart
    {
        // Out of sight until the editor takes the window in. Tests never show it.
        static readonly Vector2i OffScreen = new(-32000, -32000), Headless = new(-16000, -16000);
        static readonly bool headless = Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1";
        static readonly bool hosted = headless || Environment.GetEnvironmentVariable("VSLIVE_EDITOR") == "1";
        static int replaced;
        static bool hasWindow;

        public static void Run(string[] args)
        {
            Hooks();
            ClientProgram.Main(args);   // returns when the game has ended
        }

        /// <summary>Every hook, set before the game starts. A build tries this without a game (--check-start).</summary>
        public static void Hooks()
        {
            var harmony = new Harmony("vslive.engine");
            void Hook(Type owner, string method, string before = null, string after = null, string rewrite = null)
            {
                HarmonyMethod Mine(string name) => name == null ? null : new HarmonyMethod(typeof(GameStart), name);
                harmony.Patch(EngineAccess.Method(owner, method), Mine(before), Mine(after), Mine(rewrite));
            }

            // An ordinary game may be running. It must not take this start for its own second one, nor hear from it.
            Hook(typeof(UriHandler), "TryConnectClientPipe", before: nameof(NobodyElse));
            Hook(typeof(UriHandler), "StartPipeServer", before: nameof(Skip));
            // A crash goes into the log, which the editor reads. The game's own crash window would wait for nobody.
            harmony.Patch(EngineAccess.Constructor(typeof(CrashReporter), new[] { typeof(EnumAppSide) }), postfix: new HarmonyMethod(typeof(GameStart), nameof(NoCrashWindow)));
            Hook(typeof(ClientProgram), "AttemptToOpenWindow", before: nameof(BeforeWindow), after: nameof(AfterWindow));
            if (hosted) Hook(typeof(ClientProgram), "Start", rewrite: nameof(LeaveTheWindowAlone));
            if (headless) Hook(typeof(ClientPlatformWindows), "SetDirectMouseMode", before: nameof(NeverDirect));

            Hook(EngineAccess.TypeInFile("xplatforminterface", "VSPlatform.XPlatImpl"), "ShowMessageBox", before: nameof(SayIt));
            if (hosted && replaced != 2) throw new InvalidOperationException($"This version of the game opens and closes its window in another way ({replaced} of 2 places found). The editor cannot hold it.");
        }

        /// <summary>Whether the hooks do what they are for, as far as that shows without a game.</summary>
        public static void TryHooks()
        {
            void Must(bool good, string what) { if (!good) throw new InvalidOperationException(what); }
            var crash = new CrashReporter(EnumAppSide.Client);
            Must(EngineAccess.Field(typeof(CrashReporter), "launchCrashReporterGui").GetValue(crash) is false, "a crash would open the game's own crash window");
            Must(!UriHandler.Instance.TryConnectClientPipe(), "the start would be handed to an ordinary game that is running");
            string said = "";
            try { XPlatformInterfaces.GetInterface().ShowMessageBox("Title", "a reason not to start"); }
            catch (InvalidOperationException e) { said = e.Message; }
            Must(said.Contains("a reason not to start"), "a box of the game's would wait where nobody sees it");
        }

        static bool NobodyElse(ref bool __result) => __result = false;
        static bool Skip() => false;
        static void NoCrashWindow(CrashReporter __instance) => EngineAccess.Field(typeof(CrashReporter), "launchCrashReporterGui").SetValue(__instance, false);
        static void NeverDirect(ref bool __0) => __0 = false;

        // The game tells with a box what keeps it from starting, such as files left over from an older version. In an editor
        // nobody would see the box, and both would wait for ever. As an error it is in the crash log, which the editor shows.
        static bool SayIt(string __0, string __1)
        {
            if (!hasWindow) throw new InvalidOperationException($"The game does not start. {__0}: {__1}");
            ScreenManager.Platform?.Logger.Error($"{__0}: {__1}");
            return false;
        }

        static void BeforeWindow(NativeWindowSettings __1)
        {
            hasWindow = true;
            __1.Title = "ModWerks: the game";
            __1.StartFocused = false;
            if (hosted) __1.Location = headless ? Headless : OffScreen;
            // The game marks its settings as new until something is written to them after this point. A larger viewport later
            // would then change the resolution scale in the middle of making its buffers, and free the new ones twice.
            if (ClientSettings.IsNewSettingsFile) ClientSettings.SSAA = ClientSettings.SSAA;
        }

        static void AfterWindow(GameWindow __result)
        {
            if (!headless) return;
            __result.CursorState = CursorState.Normal;
            __result.RawMouseInput = false;
        }

        // The game centres its window at the start and minimises it at the end. In an editor both would be seen.
        static IEnumerable<CodeInstruction> LeaveTheWindowAlone(IEnumerable<CodeInstruction> code)
        {
            foreach (var step in code)
            {
                if (step.operand is MethodInfo { Name: nameof(NativeWindow.CenterWindow) or nameof(GLFW.IconifyWindow) })
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Pop) { labels = step.labels, blocks = step.blocks };   // the window it was for
                    continue;
                }
                yield return step;
            }
        }
    }
}
