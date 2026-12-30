using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VsLive
{
    /// <summary>Patches applied to the engine itself before it starts (Spike 0).</summary>
    public static class EnginePatches
    {
        static Harmony coreHarmony;
        public static volatile string LastDisconnectReason;

        public static void Install()
        {
            var harmony = coreHarmony = new Harmony("vs-live.core");

            // Type.GetType loads VintagestoryLib now, before Main has run.
            var modLoader = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Common.ModLoader");
            var assemblyLoader = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Common.ModAssemblyLoader");

            int count = 0;
            foreach (var m in EngineAccess.Methods(modLoader, "LoadModInfos").Concat(EngineAccess.Methods(modLoader, "LoadMods")))
            {
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(EnginePatches), nameof(BeforeModLoaderStep)));
                count++;
            }
            foreach (var m in EngineAccess.Methods(assemblyLoader, "LoadFrom"))
            {
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(EnginePatches), nameof(BeforeModAssemblyLoad)),
                                 postfix: new HarmonyMethod(typeof(EnginePatches), nameof(AfterModAssemblyLoaded)));
                count++;
            }
            LiveCore.Log($"engine patched before Main: {count} Harmony patches on ModLoader and ModAssemblyLoader");

            // Remember the client and server game objects as the engine creates them, for the agent API.
            foreach (var (typeName, postfix) in new[] { ("Vintagestory.Client.NoObf.ClientMain", nameof(AfterClientCreated)),
                                                       ("Vintagestory.Server.ServerMain", nameof(AfterServerCreated)) })
            {
                var type = EngineAccess.TypeInFile("VintagestoryLib", typeName);
                if (type == null) continue;
                foreach (var ctor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(EnginePatches), postfix));
            }

            // Content from mods that are not open shows as black placeholders; say which.
            if (EngineAccess.Has("Names of content from missing mods"))
            foreach (var (typeName, method) in new[] { ("Vintagestory.Server.ServerSystemBlockIdRemapper", "RemapBlocks"),
                                                      ("Vintagestory.Server.ServerSystemItemIdRemapper", "RemapItems") })
            {
                var remap = EngineAccess.Method(EngineAccess.TypeInFile("VintagestoryLib", typeName), method);
                if (remap != null) harmony.Patch(remap, postfix: new HarmonyMethod(typeof(EnginePatches), nameof(AfterRemap)));
            }

            // A world loads every mod it records.
            ModHost.Install(harmony);

            if (EngineAccess.Has("Joining a mod to an open world")) HeldMod.Install(harmony);

            if (EngineAccess.Has("Renames in the open world")) LiveContent.InstallRenames(harmony);
            ViewportControl.Install(harmony);

            bool gameView = EngineAccess.Has("Game view in the editor");
            var screenManager = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.ScreenManager");
            var smRender = screenManager == null || !gameView ? null : EngineAccess.Method(screenManager, "Render", new[] { typeof(float) });
            if (smRender != null) harmony.Patch(smRender, postfix: new HarmonyMethod(typeof(GameAccess), nameof(GameAccess.AfterScreenManagerRender)));

            // GuiScreen has no namespace. This once asked for Vintagestory.Client.GuiScreen, which found nothing, so the
            // reason a client was disconnected was never recorded and nothing said so.
            if (EngineAccess.Has("Disconnect reason"))
            {
                var guiScreen = EngineAccess.TypeInFile("VintagestoryLib", "GuiScreen");
                var discScreen = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.GuiScreenDisconnected");
                var discCtor = EngineAccess.Constructor(discScreen, new[] { typeof(string), screenManager, guiScreen, typeof(string) });
                if (discCtor != null)
                    harmony.Patch(discCtor, postfix: new HarmonyMethod(typeof(EnginePatches), nameof(AfterDisconnectedScreen)));
            }

            LeftOutCreatures.Install(harmony);
            LiveContent.InstallAmbientSoundGuard(harmony);

            // Inside the editor, clicking a side panel takes focus from the game. With the game's
            // "pause on lost focus" setting on, that would open the escape menu and pause the world.
            if (gameView && Environment.GetEnvironmentVariable("VSLIVE_EDITOR") == "1")
            {
                harmony.Patch(EngineAccess.Method(typeof(ChunkTesselatorManager), "OnSeperateThreadGameTick"),
                    prefix: new HarmonyMethod(typeof(EnginePatches), nameof(BeginTerrain)),
                    finalizer: new HarmonyMethod(typeof(EnginePatches), nameof(EndTerrain)));
                harmony.Patch(EngineAccess.Method(typeof(GuiDialogInventory), "ComposeCreativeInvDialog"),
                    prefix: new HarmonyMethod(typeof(EnginePatches), nameof(BeforeCreative)),
                    postfix: new HarmonyMethod(typeof(EnginePatches), nameof(AfterCreative)));
                var escapeMenu = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.NoObf.GuiDialogEscapeMenu");
                var onFocus = escapeMenu == null ? null : EngineAccess.Method(escapeMenu, "OnWindowFocusChanged");
                if (onFocus != null)
                {
                    harmony.Patch(onFocus, prefix: new HarmonyMethod(typeof(EnginePatches), nameof(SkipPauseOnFocusLoss)));
                    LiveCore.Log("editor mode: losing focus to the editor never pauses the game");
                }
            }
        }

        static bool SkipPauseOnFocusLoss() => false;

        // The engine waits only 200 ms before disposing shared chunk data.
        // Count whole batches, including exceptional exits. Never lock around engine work.
        static readonly object terrain = new();
        static int activeBatches;

        static bool BeginTerrain(out bool __state)
        {
            lock (terrain)
            {
                __state = !ModHost.Stopping && !JoinRecovery.Leaving;
                if (__state) activeBatches++;
                return __state;
            }
        }

        static void EndTerrain(bool __state)
        {
            if (!__state) return;
            lock (terrain)
            {
                if (--activeBatches == 0) Monitor.PulseAll(terrain);
            }
        }

        // Called on the /quit request thread with Stopping set, or with Leaving set after a failed join. A timeout
        // goes back through ModHost.Stop's refusal path, reopening admission before any leave.
        internal static void DrainTerrain()
        {
            lock (terrain)
            {
                if (activeBatches == 0) return;
                LiveCore.Log("leaving: waiting for the active terrain batch");
                if (!Monitor.Wait(terrain, 3000) || activeBatches != 0)
                    throw new ApiError(409, "Terrain is still being built. The game stayed open. Retry Stop.");
                LiveCore.Log("leaving: terrain worker acknowledged the end of the batch");
            }
        }

        // Dispose also runs when reusing a grid. Only unsubscribe a replaced
        // grid, otherwise its rendered slots retain every mod block in the old creative tab.
        static void BeforeCreative(GuiComposer ___creativeInvDialog, out GuiElementItemSlotGrid __state) =>
            __state = ___creativeInvDialog?.GetSlotGrid("slotgrid");

        static void AfterCreative(GuiComposer ___creativeInvDialog, GuiElementItemSlotGrid __state)
        {
            if (__state == null || __state == ___creativeInvDialog?.GetSlotGrid("slotgrid")) return;
            var type = typeof(GuiElementItemSlotGridBase);
            var inventory = (IInventory)EngineAccess.Field(type, "inventory").GetValue(__state);
            inventory.SlotNotified -= EngineAccess.Method(type, "OnSlotNotified").CreateDelegate<Action<int>>(__state);
        }

        static void AfterClientCreated(object __instance)
        {
            LastDisconnectReason = null;
            ViewportControl.NewWorld();
            GameAccess.Entered(__instance);
            LiveContent.InstallJsonPatchHooks(coreHarmony);
        }

        static void AfterDisconnectedScreen(string __0)
        {
            LastDisconnectReason = __0;
            LiveCore.Log($"client disconnected: {__0}");
        }
        static void AfterServerCreated(object __instance)
        {
            GameAccess.ServerWorld = __instance;
            WorldContent.Reset();
            LiveContent.InstallSpecialistRecipeHooks(coreHarmony);
            LiveContent.InstallJsonPatchHooks(coreHarmony);
        }

        static void AfterRemap() => WorldContent.AfterRemap();

        static void BeforeModLoaderStep(MethodBase __originalMethod)
        {
            LiveCore.Log($"ENGINE: intercepted {__originalMethod.DeclaringType.Name}.{__originalMethod.Name} (before mods load)");
        }

        /// <summary>An editor mod rebuilt in this engine loads as its newest build, not its first file.</summary>
        static bool BeforeModAssemblyLoad(object[] __args, ref Assembly __result)
        {
            var current = LiveMod.CurrentFor(__args?.FirstOrDefault() as string);
            if (current == null) return true;
            __result = current;
            return false;
        }

        static void AfterModAssemblyLoaded(object[] __args, object __result)
        {
            if (__result is not Assembly asm) return;
            LiveCore.Log($"ENGINE: mod assembly loaded: {asm.GetName().Name} ({string.Join(", ", __args)})");
            if (asm.GetName().Name == "VSEssentials")
                LiveContent.InstallJsonPatchHooks(coreHarmony, asm);
            if (asm.GetName().Name == "VSSurvivalMod")
                LiveContent.InstallSpecialistRecipeHooks(coreHarmony, asm);
            LiveMod.OnAssemblyLoaded(asm);
        }
    }
}
