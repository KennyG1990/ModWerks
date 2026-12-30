using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VsLive
{
    /// <summary>
    /// how the viewport holds the player. Play is the normal game. Free mouse releases the mouse
    /// and leaves the player in control. Eject releases the mouse, stops the player and detaches the
    /// camera so the editor can place it.
    /// </summary>
    public static class ViewportControl
    {
        public enum Mode { Play, Free, Eject }
        public static volatile Mode Current = Mode.Free;
        static readonly bool headless = Environment.GetEnvironmentVariable("VSLIVE_HEADLESS") == "1";
        static bool consumeLeftUp;
        static int captures, pointerMoves;
        static Harmony activeHarmony;
        static bool playerRendererPatched, playerRendererTried;
        static double[] bodyDrawnAt, mountDrawnAt;   // where the game drew them last, for GET /viewport
        static PropertyInfo rendererIsSelfProp;
        static FieldInfo rendererModeField, rendererModelMat;
        static bool rightDragFlying, hasLastMouse;
        static int lastMouseX, lastMouseY;

        static FieldInfo allowCharacter, allowCamera, worldInteract, mainCamera, mountAngles;
        static FieldInfo projMatField, viewMatField, keyboardStateField;
        static FieldInfo playerControlGameField, playerControlPrevField;
        static MethodInfo sendServerPacketsMethod;
        static PropertyInfo widthProp, heightProp;
        static ICoreClientAPI clientApi;
        static float? seatYaw;   // the way the seat under an ejected player faced in the last frame
        static readonly object selectionLock = new();
        static readonly JsonSerializerOptions compactJson = new();

        /// <summary>Monotonically increasing selection sequence number for the current engine process.</summary>
        public static volatile int SelectionSeq;

        /// <summary>Latest viewport selection snapshot recorded from click or raycast API.</summary>
        public static object LastSelection { get; private set; }

        public static void Install(Harmony harmony)
        {
            if (!EngineAccess.Has("Game view in the editor")) return;
            activeHarmony = harmony;
            var clientMain = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.NoObf.ClientMain");
            var update = clientMain == null ? null : EngineAccess.Method(clientMain, "UpdateFreeMouse");
            if (update == null) { LiveCore.Log("viewport control: ClientMain.UpdateFreeMouse not found; Eject is unavailable"); return; }
            allowCharacter = EngineAccess.Field(clientMain, "AllowCharacterControl");
            allowCamera = EngineAccess.Field(clientMain, "AllowCameraControl");
            worldInteract = EngineAccess.Field(clientMain, "mouseWorldInteractAnyway");
            mountAngles = EngineAccess.Field(clientMain, "prevMountAngles");
            mainCamera = EngineAccess.Field(clientMain, "MainCamera");
            projMatField = EngineAccess.Field(clientMain, "PerspectiveProjectionMat");
            viewMatField = EngineAccess.Field(clientMain, "PerspectiveViewMat");
            keyboardStateField = EngineAccess.Field(clientMain, "KeyboardState");
            widthProp = EngineAccess.Property(clientMain, "Width");
            heightProp = EngineAccess.Property(clientMain, "Height");
            // A postfix is already too late. ClientMain drops the mouse slot
            // on capture, and the platform setter warps the Windows cursor.
            harmony.Patch(EngineAccess.PropertySetter(clientMain, "MouseGrabbed"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(AllowGrab)));
            harmony.Patch(EngineAccess.PropertyGetter(clientMain, "MouseGrabbed"),
                postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AgentsKeysCount)));
            harmony.Patch(EngineAccess.PropertySetter(typeof(ClientPlatformWindows), "MouseGrabbed"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(AllowPlatformGrab)));
            // Vintage Story also writes the centre position on release. Leave the
            // Windows pointer alone on Escape or when switching to another app.
            var window = EngineAccess.TypeInFile("OpenTK.Windowing.Desktop", "OpenTK.Windowing.Desktop.NativeWindow");
            harmony.Patch(EngineAccess.PropertySetter(window, "MousePosition"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(AllowPointerMove)));
            harmony.Patch(EngineAccess.PropertySetter(window, "CursorState"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(AllowCursorState)));
            harmony.Patch(EngineAccess.PropertySetter(window, "RawMouseInput"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(AllowRawMouseInput)));
            void Before(string method, string hook) => harmony.Patch(EngineAccess.Method(clientMain, method),
                prefix: new HarmonyMethod(typeof(ViewportControl), hook));
            Before("OnFocusChanged", nameof(FocusChanged));
            Before("OnKeyDown", nameof(KeyDown));
            Before("OnMouseDownRaw", nameof(MouseDown));
            Before("OnMouseUpRaw", nameof(MouseUp));
            Before("OnMouseMove", nameof(MouseMove));
            var playerCam = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.NoObf.PlayerCamera");
            var camRender = playerCam == null ? null : EngineAccess.Method(playerCam, "OnBeforeRenderFrame3D");
            if (camRender != null)
                harmony.Patch(camRender, prefix: new HarmonyMethod(typeof(ViewportControl), nameof(BeforeRenderCamera)));
            var playerControl = EngineAccess.TypeInFile("VintagestoryLib", "Vintagestory.Client.NoObf.SystemPlayerControl");
            if (playerControl != null)
            {
                playerControlGameField = EngineAccess.Field(playerControl, "game");
                playerControlPrevField = EngineAccess.Field(playerControl, "prevControls");
                sendServerPacketsMethod = EngineAccess.Method(playerControl, "SendServerPackets", new[] { typeof(EntityControls), typeof(EntityControls) });
                var onPlayerTick = EngineAccess.Method(playerControl, "OnGameTick");
                if (onPlayerTick != null)
                    harmony.Patch(onPlayerTick, prefix: new HarmonyMethod(typeof(ViewportControl), nameof(BeforePlayerControlTick)),
                        finalizer: new HarmonyMethod(typeof(ViewportControl), nameof(AfterPlayerControlTick)));
                var onPlayerKeyDown = EngineAccess.Method(playerControl, "OnKeyDown");
                if (onPlayerKeyDown != null)
                    harmony.Patch(onPlayerKeyDown, prefix: new HarmonyMethod(typeof(ViewportControl), nameof(BeforePlayerControlKeyDown)));
            }
            harmony.Patch(EngineAccess.Method(typeof(Vintagestory.Client.ClientProgram), "AttemptToOpenWindow"),
                prefix: new HarmonyMethod(typeof(ViewportControl), nameof(StartUnfocused)));
            harmony.Patch(update, postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterUpdateFreeMouse)));
        }

        static void StartUnfocused(object __1)
        {
            EngineAccess.Property(__1.GetType(), "StartFocused").SetValue(__1, false);
        }

        static int transitions;
        static bool ChangeMode(Mode next, string reason)
        {
            var previous = Current;
            if (previous == next) return false;
            Current = next;
            Handles.Cancel();
            // Report transitions, never coordinates or raw input. Number events
            // at the source so log I/O cannot hold up release or obscure their order.
            var line = $"viewport #{++transitions} {previous} -> {next} ({reason}) captures={captures} moves={pointerMoves}";
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { LiveCore.Log(line); }
                catch (Exception) { /* A failed diagnostic must not interrupt input. */ }
            });
            return true;
        }

        internal static void NewWorld()
        {
            consumeLeftUp = false;
            rightDragFlying = false;
            hasLastMouse = false;
            AgentKeys.Clear();
            lock (selectionLock) LastSelection = null;
            Handles.Pick(null);
            ChangeMode(Mode.Free, "new world");
        }

        internal static void RecordSelection(object selection)
        {
            if (selection == null) return;
            lock (selectionLock) LastSelection = selection;
        }

        internal static object SnapshotSelection()
        {
            lock (selectionLock) return LastSelection;
        }

        static bool Leaving(ClientMain game) => game.exitToMainMenu || game.exitToDisconnectScreen;

        // Focus can already be gone before the callback runs. Recheck at each
        // boundary, including release (the engine also centres on release).
        static bool HasPlay(ClientMain game)
        {
            if (headless || Current != Mode.Play) return false;
            if (game != null && !Leaving(game) && game.Platform?.IsFocused == true) return true;
            consumeLeftUp = false;
            ChangeMode(Mode.Free, game == null || Leaving(game) ? "world exit" : "focus lost before callback");
            return false;
        }

        static bool AllowCursorState(object __0)
        {
            if (__0 != null && Convert.ToInt32(__0) == 0 /* CursorState.Normal */) return true;
            return !headless && HasPlay(GameAccess.ClientWorld as ClientMain);
        }

        static bool AllowRawMouseInput(bool __0) => !headless || !__0;

        static bool AllowGrab(ClientMain __instance, bool __0)
        {
            // The outer setter can drop the mouse inventory even if the inner setter refuses.
            if (!ReferenceEquals(__instance, GameAccess.ClientWorld)) return !__0;
            return HasPlay(__instance) || !__0;
        }

        static bool AllowPointerMove()
        {
            if (!HasPlay(GameAccess.ClientWorld as ClientMain)) return false;
            pointerMoves++;
            return true;
        }

        static bool AllowPlatformGrab(ClientPlatformWindows __instance, bool __0)
        {
            var game = GameAccess.ClientWorld as ClientMain;
            if (!HasPlay(game) || !ReferenceEquals(game.Platform, __instance)) return !__0;
            if (!__0) return true;
            if (!__instance.MouseGrabbed) captures++;
            return true;
        }

        static void Release(ClientMain game)
        {
            if (game.MouseGrabbed) game.MouseGrabbed = false;
        }

        static void FocusChanged(ClientMain __instance, bool __0)
        {
            if (__0 || !ReferenceEquals(__instance, GameAccess.ClientWorld)) return;
            Handles.Cancel();
            consumeLeftUp = false;
            rightDragFlying = false;
            hasLastMouse = false;
            if (Current == Mode.Play) ChangeMode(Mode.Free, "focus lost");
            Release(__instance);
        }

        static bool KeyDown(ClientMain __instance, KeyEvent __0)
        {
            if (Current == Mode.Eject && ReferenceEquals(__instance, GameAccess.ClientWorld) && __instance.DialogsOpened == 0 && clientApi != null && Handles.Key(clientApi, __0))
            {
                __0.Handled = true;
                return false;
            }
            if (__0.KeyCode != (int)GlKeys.Escape || Current != Mode.Play ||
                !ReferenceEquals(__instance, GameAccess.ClientWorld)) return true;
            ChangeMode(Mode.Free, "escape");
            Release(__instance);
            return __instance.DialogsOpened > 0;
        }

        static bool IsAltDown(ClientMain game) => IsDown(game, GlKeys.AltLeft, GlKeys.AltRight);

        static bool IsDown(ClientMain game, GlKeys left, GlKeys right)
        {
            if (keyboardStateField?.GetValue(game) is not bool[] keys) return false;
            int l = (int)left, r = (int)right;
            return (l >= 0 && l < keys.Length && keys[l]) || (r >= 0 && r < keys.Length && keys[r]);
        }

        static Vec3d LookDirection(float yaw, float pitch)
        {
            double horiz = -Math.Cos(pitch);
            return new Vec3d(horiz * Math.Sin(yaw), Math.Sin(pitch), horiz * Math.Cos(yaw)).Normalize();
        }

        /// <summary>The matrices and the size of the last picture of the world, or nothing before the first one.</summary>
        internal static (double[] Projection, double[] View, int Width, int Height) Camera(ICoreClientAPI capi)
        {
            var game = capi.World;
            return projMatField?.GetValue(game) is double[] { Length: 16 } projection && viewMatField?.GetValue(game) is double[] { Length: 16 } view
                ? (projection, view, Math.Max(1, widthProp?.GetValue(game) is int w ? w : capi.Render.FrameWidth), Math.Max(1, heightProp?.GetValue(game) is int h ? h : capi.Render.FrameHeight))
                : default;
        }

        /// <summary>From the camera through a pixel of the picture, into the world.</summary>
        internal static (Vec3d Origin, Vec3d Direction) Ray(ICoreClientAPI capi, int x, int y)
        {
            if (Camera(capi) is var (projection, view, width, height) && projection != null)
            {
                var unproj = new Unproject();
                double[] vp = { 0, 0, width, height }, near = new double[4], far = new double[4];
                if (unproj.UnProject(x, height - y, 0, view, projection, vp, near) && unproj.UnProject(x, height - y, 1, view, projection, vp, far) &&
                    near.Take(3).Concat(far.Take(3)).All(double.IsFinite))
                {
                    var along = new Vec3d(far[0] - near[0], far[1] - near[1], far[2] - near[2]);
                    double length = along.Length();
                    return (new Vec3d(near[0], near[1], near[2]), length > 1e-6 ? along / length : LookDirection(capi.Input.MouseYaw, capi.Input.MousePitch));
                }
            }
            var eyes = capi.World.Player.Entity;
            return (eyes.CameraPos.AddCopy(eyes.LocalEyePos), LookDirection(capi.Input.MouseYaw, capi.Input.MousePitch));
        }

        /// <summary>
        /// Raycasts from screen coordinates (pixel or normalized 0..1, defaulting to viewport center) against blocks and entities
        /// using the active camera's unprojected frustum matrices, without moving the Windows cursor or capturing the mouse.
        /// </summary>
        public static object PickScreen(ICoreClientAPI capi, int? px, int? py, double? nx, double? ny, double range = 64.0, bool includeSelf = false)
        {
            if (capi?.World?.Player?.Entity == null || capi.World is not ClientMain game)
                throw new InvalidOperationException("Not in a world yet.");

            int width = Math.Max(1, widthProp?.GetValue(game) is int cw ? cw : capi.Render.FrameWidth);
            int height = Math.Max(1, heightProp?.GetValue(game) is int ch ? ch : capi.Render.FrameHeight);
            int sx = Math.Clamp(px ?? (nx.HasValue && double.IsFinite(nx.Value) ? (int)Math.Round(nx.Value * width) : width / 2), 0, width - 1);
            int sy = Math.Clamp(py ?? (ny.HasValue && double.IsFinite(ny.Value) ? (int)Math.Round(ny.Value * height) : height / 2), 0, height - 1);
            double safeRange = double.IsFinite(range) ? Math.Clamp(range, 1.0, 256.0) : 64.0;

            var player = capi.World.Player.Entity;
            var (origin, dir) = Ray(capi, sx, sy);

            var to = origin + dir * safeRange;
            BlockSelection blockSel = null;
            EntitySelection entitySel = null;
            long selfId = player.EntityId;
            capi.World.RayTraceForSelection(origin, to, ref blockSel, ref entitySel,
                bfilter: null, efilter: e => e != null && (includeSelf || e.EntityId != selfId));

            bool pickEntity = false;
            if (entitySel?.Entity != null)
            {
                if (blockSel?.Block == null) pickEntity = true;
                else
                {
                    var eHit = entitySel.Position != null && entitySel.HitPosition != null
                        ? entitySel.Position.AddCopy(entitySel.HitPosition)
                        : entitySel.Entity.Pos.XYZ;
                    pickEntity = origin.SquareDistanceTo(eHit) <= origin.SquareDistanceTo(blockSel.FullPosition);
                }
            }

            int seq = Interlocked.Increment(ref SelectionSeq);
            var mode = Current.ToString().ToLowerInvariant();
            object result;
            if (pickEntity)
            {
                var ent = entitySel.Entity;
                var hit = entitySel.Position != null && entitySel.HitPosition != null
                    ? entitySel.Position.AddCopy(entitySel.HitPosition)
                    : ent.Pos.XYZ;
                Handles.Pick(ent.EntityId);
                result = new
                {
                    ok = true,
                    seq,
                    kind = "entity",
                    mode,
                    range = safeRange,
                    screen = new { x = sx, y = sy, width, height },
                    entity = new
                    {
                        id = ent.EntityId,
                        code = ent.Code?.ToString(),
                        cls = ent.GetType().Name,
                        asm = LiveMod.BuildOf(ent.GetType().Assembly),
                        alive = ent.Alive,
                        isPlayer = ent is EntityPlayer,
                        x = Math.Round(ent.Pos.X, 2),
                        y = Math.Round(ent.Pos.Y, 2),
                        z = Math.Round(ent.Pos.Z, 2),
                        hit = new { x = Math.Round(hit.X, 2), y = Math.Round(hit.Y, 2), z = Math.Round(hit.Z, 2) },
                    },
                    block = (object)null,
                };
            }
            else if (blockSel?.Block != null && blockSel.Position != null)
            {
                var pos = blockSel.Position;
                var be = capi.World.BlockAccessor.GetBlockEntity(pos);
                var b = blockSel.Block;
                var hit = blockSel.FullPosition;
                Handles.Pick(pos);
                result = new
                {
                    ok = true,
                    seq,
                    kind = "block",
                    mode,
                    range = safeRange,
                    screen = new { x = sx, y = sy, width, height },
                    entity = (object)null,
                    block = new
                    {
                        x = pos.X,
                        y = pos.Y,
                        z = pos.Z,
                        code = b.Code?.ToString(),
                        id = b.Id,
                        face = blockSel.Face?.Code,
                        cls = b.GetType().Name,
                        asm = LiveMod.BuildOf(b.GetType().Assembly),
                        blockEntity = be?.GetType().Name,
                        blockEntityAsm = LiveMod.BuildOf(be?.GetType().Assembly),
                        light = capi.World.BlockAccessor.GetLightLevel(pos, EnumLightLevelType.OnlyBlockLight),
                        hit = new { x = Math.Round(hit.X, 2), y = Math.Round(hit.Y, 2), z = Math.Round(hit.Z, 2) },
                    },
                };
            }
            else
            {
                Handles.Pick(null);
                result = new
                {
                    ok = true,
                    seq,
                    kind = "none",
                    mode,
                    range = safeRange,
                    screen = new { x = sx, y = sy, width, height },
                    entity = (object)null,
                    block = (object)null,
                };
            }

            RecordSelection(result);
            return result;
        }

        static bool MouseDown(ClientMain __instance, MouseEvent __0)
        {
            if (!ReferenceEquals(__instance, GameAccess.ClientWorld) || Leaving(__instance) ||
                !__instance.Platform.IsFocused || !__instance.BlocksReceivedAndLoaded ||
                __instance.DialogsOpened != 0 || !GameAccess.InWorld) return true;

            if (__0.Button == EnumMouseButton.Right && Current == Mode.Eject && !headless)
            {
                rightDragFlying = true;
                hasLastMouse = true;
                lastMouseX = __0.X;
                lastMouseY = __0.Y;
                __0.Handled = true;
                return false;
            }

            if (__0.Button != EnumMouseButton.Left) return true;

            if (Current == Mode.Eject || (Current == Mode.Free && IsAltDown(__instance)))
            {
                Click(__0.X, __0.Y);
                return false;
            }

            if (headless || Current != Mode.Free) return true;
            ChangeMode(Mode.Play, "viewport click");
            consumeLeftUp = true;
            return false;
        }

        /// <summary>The left button goes down over the world with the pointer free: it takes an arrow, or else picks what is there.</summary>
        static void Click(int x, int y)
        {
            consumeLeftUp = true;
            if (clientApi is not { } capi || (Current == Mode.Eject && Handles.Press(capi, x, y))) return;
            try
            {
                var line = "SELECTED " + JsonSerializer.Serialize(PickScreen(capi, x, y, null, null, 64.0, includeSelf: false), compactJson);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { LiveCore.Log(line); }
                    catch (Exception) { }
                });
            }
            catch (Exception) { }
        }

        /// <summary>
        /// An agent's button in the free camera does what the user's own does. The hooks do not see it, and a game that runs
        /// out of sight never has the focus they ask for. False when it is meant for the game.
        /// </summary>
        internal static bool AgentButton(ClientMain game, MouseEvent e, bool down)
        {
            if (e.Button != EnumMouseButton.Left) return false;
            if (!down) return !MouseUp(e);
            if (Current != Mode.Eject || !ReferenceEquals(game, GameAccess.ClientWorld) || Leaving(game) || !game.BlocksReceivedAndLoaded || game.DialogsOpened != 0 || !GameAccess.InWorld) return false;
            Click(e.X, e.Y);
            return true;
        }

        static bool MouseUp(MouseEvent __0)
        {
            if (__0.Button == EnumMouseButton.Right && rightDragFlying)
            {
                rightDragFlying = false;
                hasLastMouse = false;
                __0.Handled = true;
                return false;
            }
            if (__0.Button != EnumMouseButton.Left || !consumeLeftUp) return true;
            consumeLeftUp = false;
            if (clientApi != null) Handles.LetGo(clientApi);
            return false;
        }

        static bool MouseMove(ClientMain __instance, MouseEvent __0)
        {
            if (Current == Mode.Eject && !rightDragFlying && ReferenceEquals(__instance, GameAccess.ClientWorld) && clientApi != null &&
                Handles.Move(clientApi, __0.X, __0.Y, IsDown(__instance, GlKeys.ControlLeft, GlKeys.ControlRight)))
            {
                __0.Handled = true;
                return false;
            }
            if (headless || Current != Mode.Eject || !rightDragFlying ||
                !ReferenceEquals(__instance, GameAccess.ClientWorld) || Leaving(__instance) ||
                !__instance.Platform.IsFocused || __instance.DialogsOpened != 0 || !GameAccess.InWorld)
                return true;

            int dx = __0.DeltaX != 0 ? __0.DeltaX : (hasLastMouse ? __0.X - lastMouseX : 0);
            int dy = __0.DeltaY != 0 ? __0.DeltaY : (hasLastMouse ? __0.Y - lastMouseY : 0);
            lastMouseX = __0.X;
            lastMouseY = __0.Y;
            hasLastMouse = true;
            var capi = clientApi;
            if (capi != null && (dx != 0 || dy != 0))
            {
                const double degPerPx = 0.22;
                ApplyFlyStep(capi, 0, 0, 0, -dx * degPerPx, -dy * degPerPx);
            }
            __0.Handled = true;
            return false;
        }

        static bool BeforePlayerControlKeyDown() => Current != Mode.Eject;

        /// <summary>
        /// The keys that an agent holds in this world; only the game's main thread touches them. The game walks with any key
        /// that is down, but jumps, sneaks and sprints only while it holds the mouse, which it never does out of sight.
        /// </summary>
        internal static readonly HashSet<int> AgentKeys = new();
        [ThreadStatic] static bool readingKeys;

        /// <summary>
        /// Only while the game reads the keys: nothing else is to believe that the mouse is held. A window that wants the mouse
        /// comes first, by the rule of ClientMain.UpdateFreeMouse: the small map in the corner says that it wants it, too, and is
        /// no window.
        /// </summary>
        static void AgentsKeysCount(ref bool __result)
        {
            if (!__result && readingKeys && AgentKeys.Count > 0)
                __result = clientApi?.Gui.OpenedGuis.Any(g => g.DialogType == EnumDialogType.Dialog && g.PrefersUngrabbedMouse) != true;
        }

        static void AfterPlayerControlTick() => readingKeys = false;

        static bool BeforePlayerControlTick(object __instance)
        {
            readingKeys = true;
            if (Current != Mode.Eject || __instance == null) return true;
            var game = playerControlGameField?.GetValue(__instance) as ClientMain;
            if (game == null || !ReferenceEquals(game, GameAccess.ClientWorld)) return true;
            var player = game.EntityPlayer;
            if (player == null) return false;
            var controls = player.MountedOn?.Controls ?? player.Controls;
            if (controls != null)
            {
                controls.StopAllMovement();
                var prev = playerControlPrevField?.GetValue(__instance) as EntityControls;
                if (prev != null && sendServerPacketsMethod != null)
                    sendServerPacketsMethod.Invoke(__instance, new object[] { prev, controls });
            }
            if (player.Controls != null && !ReferenceEquals(player.Controls, controls))
                player.Controls.StopAllMovement();
            return false;
        }

        static void BeforeRenderCamera(float dt)
        {
            var game = GameAccess.ClientWorld as ClientMain;
            var capi = clientApi;
            if (headless || Current != Mode.Eject || !rightDragFlying || game == null || capi == null ||
                Leaving(game) || game.Platform?.IsFocused != true || game.DialogsOpened != 0 || !GameAccess.InWorld)
                return;
            if (keyboardStateField?.GetValue(game) is not bool[] keys) return;

            bool IsDown(GlKeys k) => (int)k >= 0 && (int)k < keys.Length && keys[(int)k];
            double fwd = (IsDown(GlKeys.W) ? 1 : 0) - (IsDown(GlKeys.S) ? 1 : 0);
            double right = (IsDown(GlKeys.D) ? 1 : 0) - (IsDown(GlKeys.A) ? 1 : 0);
            double up = (IsDown(GlKeys.E) || IsDown(GlKeys.Space) ? 1 : 0) -
                        (IsDown(GlKeys.Q) || IsDown(GlKeys.ControlLeft) || IsDown(GlKeys.LControl) ? 1 : 0);
            if (fwd == 0 && right == 0 && up == 0) return;

            double speed = (IsDown(GlKeys.ShiftLeft) || IsDown(GlKeys.LShift) ? 18.0 : 7.0) * Math.Clamp(dt, 0.0, 0.1);
            ApplyFlyStep(capi, fwd * speed, right * speed, up * speed, 0, 0);
        }

        static void EnsurePlayerRendererPatched()
        {
            if (playerRendererTried || activeHarmony == null) return;
            // The game's own classes, also when a mod draws the player with one made from them: Harmony patches a method
            // only where it is written.
            var rendererType = EngineAccess.TypeByName("Vintagestory.GameContent.EntityPlayerShapeRenderer");
            var anyRenderer = EngineAccess.TypeByName("Vintagestory.GameContent.EntityShapeRenderer");
            if (rendererType == null || anyRenderer == null) return;
            playerRendererTried = true;   // once: after a failure halfway, the next try would add the first ones again
            try
            {
                rendererIsSelfProp = EngineAccess.Property(rendererType, "IsSelf");
                rendererModeField = EngineAccess.Field(rendererType, "renderMode");
                var determine = EngineAccess.Method(rendererType, "determineRenderMode");
                if (rendererIsSelfProp == null || rendererModeField == null || determine == null) return;

                activeHarmony.Patch(determine, postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterDetermineRenderMode)));
                rendererModelMat = EngineAccess.Field(rendererType, "ModelMat");
                activeHarmony.Patch(EngineAccess.Method(rendererType, "loadModelMatrixForPlayer"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterPlacingPlayer)));
                activeHarmony.Patch(EngineAccess.Method(anyRenderer, "loadModelMatrix"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterPlacingEntity)));
                activeHarmony.Patch(EngineAccess.Method(rendererType, "getAboveHeadPosition"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterPlacingOwnName)));
                activeHarmony.Patch(EngineAccess.Method(anyRenderer, "getAboveHeadPosition"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterPlacingName)));
                activeHarmony.Patch(EngineAccess.PropertyGetter(typeof(EntityPlayer), "AnimManager"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterChoosingMovements)));
                activeHarmony.Patch(EngineAccess.PropertyGetter(typeof(EntityPlayer), "OtherAnimManager"), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterChoosingOtherMovements)));
                activeHarmony.Patch(EngineAccess.Method(typeof(PerceptionEffects), "OnBeforeGameRender"),
                    prefix: new HarmonyMethod(typeof(ViewportControl), nameof(BeforeEffects)), postfix: new HarmonyMethod(typeof(ViewportControl), nameof(AfterEffects)));
                playerRendererPatched = true;
            }
            catch (Exception ex)
            {
                LiveCore.Log($"viewport control: failed to patch player render mode: {ex.Message}");
            }
        }

        static void AfterDetermineRenderMode(object __instance)
        {
            if (Current != Mode.Eject || __instance == null || rendererIsSelfProp == null || rendererModeField == null)
                return;
            if (rendererIsSelfProp.GetValue(__instance) is true)
                rendererModeField.SetValue(__instance, Enum.ToObject(rendererModeField.FieldType, 2)); // RenderMode.ThirdPerson
        }

        // The game takes the camera for the place of its own player. It draws these around it: the player's body with what it
        // holds, what the player rides, whoever rides along, and the names over them. An ejected camera has left that place,
        // and they all flew with it. Everything else is drawn where it is in the world.
        static Vec3d LeftBehind(EntityPlayer own)
        {
            var at = own.MountedOn?.SeatPosition ?? own.Pos;
            return new Vec3d(at.X - own.CameraPos.X, at.InternalY - own.CameraPos.Y, at.Z - own.CameraPos.Z);
        }

        static bool RidesAlong(Entity entity, EntityPlayer own) =>
            entity.EntityId != own.EntityId && own.MountedOn?.MountSupplier is { } mount && (entity as EntityAgent)?.MountedOn?.MountSupplier == mount;

        static double[] Place(object renderer, EntityPlayer own, bool aroundCamera)
        {
            if (rendererModelMat.GetValue(renderer) is not float[] at) return null;
            if (aroundCamera && Current == Mode.Eject)
            {
                var left = LeftBehind(own);
                at[12] += (float)left.X; at[13] += (float)left.Y; at[14] += (float)left.Z;
            }
            // A model stands on the middle of its block.
            return new[]
            {
                own.CameraPos.X + at[12] + (at[0] + at[8]) / 2, own.CameraPos.Y + at[13] + (at[1] + at[9]) / 2, own.CameraPos.Z + at[14] + (at[2] + at[10]) / 2,
                (Math.Atan2(-at[2], at[0]) * 180 / Math.PI + 270) % 360,   // the way it faces; a model looks along its side
            };
        }

        static void AfterPlacingPlayer(object __instance, Entity entity, bool isSelf)
        {
            if (!isSelf && Current != Mode.Eject || GameAccess.Client?.World?.Player?.Entity is not { } own) return;
            var at = Place(__instance, own, isSelf || RidesAlong(entity, own));
            if (isSelf) bodyDrawnAt = at;
        }

        static void AfterPlacingEntity(object __instance, Entity entity)
        {
            if (Current != Mode.Eject || GameAccess.Client?.World?.Player?.Entity is not { MountedOn: { } seat } own) return;
            bool mount = entity == seat.Entity;
            if (!mount && ((entity as EntityAgent)?.MountedOn is not { } other || other.Entity != seat.Entity)) return;
            var at = Place(__instance, own, true);
            if (mount) mountDrawnAt = at;
        }

        // entityPlayer is always the own player, whoever the name belongs to.
        static void AfterPlacingOwnName(EntityRenderer __instance, EntityPlayer entityPlayer, Vec3d __result)
        {
            if (Current == Mode.Eject && __instance.entity.EntityId == entityPlayer.EntityId) __result.Add(LeftBehind(entityPlayer));
        }

        static void AfterPlacingName(EntityRenderer __instance, EntityPlayer entityPlayer, Vec3d __result)
        {
            if (Current == Mode.Eject && RidesAlong(__instance.entity, entityPlayer)) __result.Add(LeftBehind(entityPlayer));
        }

        // While the mouse is free, the game's effects for a drunk or ill player copy the way the camera looks into the player,
        // every frame and also when it is neither. An ejected camera turned the player with it, on the server too.
        static void BeforeEffects(out (float Yaw, float Pitch)? __state) =>
            __state = Current == Mode.Eject && GameAccess.Client?.World?.Player?.Entity is { } own ? (own.Pos.Yaw, own.Pos.Pitch) : null;

        static void AfterEffects((float Yaw, float Pitch)? __state)
        {
            if (__state is not { } way || GameAccess.Client?.World?.Player?.Entity is not { } own) return;
            own.Pos.Yaw = way.Yaw;
            own.Pos.Pitch = way.Pitch;
            TurnWithSeat(own);
        }

        // A boat or an animal turns whoever sits on it. The game does this where it reads the mouse, which Eject leaves out.
        static void TurnWithSeat(EntityPlayer own)
        {
            if (own.MountedOn is not { Entity: not null, SeatPosition: { } seat } mount) { seatYaw = null; return; }
            bool turns = GameAccess.Client.World.Player.CameraMode == EnumCameraMode.FirstPerson || mount.AngleMode is EnumMountAngleMode.Push or EnumMountAngleMode.PushYaw;
            if (turns && seatYaw is { } was)
            {
                float turn = GameMath.AngleRadDistance(was, seat.Yaw);
                own.Pos.Yaw = GameMath.Mod(own.Pos.Yaw + turn, GameMath.TWOPI);
                own.BodyYaw += turn;
                if (mountAngles?.GetValue(GameAccess.ClientWorld) is Vec3f done) done.Y = seat.Yaw;   // or the game does it once more after Eject
            }
            seatYaw = seat.Yaw;
        }

        // One's own player has two sets of movements. The one for the view from its eyes holds the arms away from the body,
        // which looks wrong from outside. "Other" is always the one that is not used.
        static void AfterChoosingMovements(EntityPlayer __instance, ref IAnimationManager __result)
        {
            if (Current == Mode.Eject && __result == __instance.SelfFpAnimManager && __instance.TpAnimManager is { } outside) __result = outside;
        }

        static void AfterChoosingOtherMovements(EntityPlayer __instance, ref IAnimationManager __result)
        {
            if (Current == Mode.Eject && __result == __instance.TpAnimManager && __instance.SelfFpAnimManager is { } eyes) __result = eyes;
        }

        /// <summary>Moves and rotates the detached camera in camera space when ejected (shared between interactive fly and MCP/API).</summary>
        public static void ApplyFlyStep(ICoreClientAPI capi, double forward, double right, double up, double dyawDeg, double dpitchDeg)
        {
            if (capi?.World?.Player?.Entity is not { } player) return;
            float yaw = capi.Input.MouseYaw + (float)(dyawDeg * Math.PI / 180.0);
            float pitch = capi.Input.MousePitch - (float)(dpitchDeg * Math.PI / 180.0);
            yaw = GameMath.Mod(yaw, (float)(2 * Math.PI));
            pitch = GameMath.Clamp(pitch, 1.5857964f, 4.697389f);
            capi.Input.MouseYaw = yaw;
            capi.Input.MousePitch = pitch;

            var fwd = LookDirection(yaw, pitch);
            var horizRight = new Vec3d(-fwd.Z, 0, fwd.X);
            if (horizRight.LengthSq() < 1e-6)
                horizRight = new Vec3d(Math.Cos(yaw), 0, -Math.Sin(yaw));
            else
                horizRight.Normalize();

            var cam = player.CameraPos;
            cam.X += fwd.X * forward + horizRight.X * right;
            cam.Y += fwd.Y * forward + up;
            cam.Z += fwd.Z * forward + horizRight.Z * right;
        }

        static void AfterUpdateFreeMouse(object __instance)
        {
            if (Current != Mode.Play) worldInteract?.SetValue(__instance, false);
        }

        /// <summary>Registers the viewport hotkeys once the client is in a world (runs on the main thread).</summary>
        public static void RegisterHotKeys(ICoreClientAPI capi)
        {
            clientApi = capi;
            bodyDrawnAt = mountDrawnAt = null;
            EnsurePlayerRendererPatched();
            capi.Input.RegisterHotKey("vslive-eject", "ModWerks: Eject from or possess the player", FreeKey(capi, "vslive-eject", GlKeys.F8, GlKeys.F7, GlKeys.F10), HotkeyType.GUIOrOtherControls);
            capi.Input.SetHotKeyHandler("vslive-eject", _ => { Set(capi, Current == Mode.Eject ? "play" : "eject", null, local: true); return true; });
            capi.Input.RegisterHotKey("vslive-freemouse", "ModWerks: Free the mouse", FreeKey(capi, "vslive-freemouse", GlKeys.F9, GlKeys.F10, GlKeys.F7), HotkeyType.GUIOrOtherControls);
            capi.Input.SetHotKeyHandler("vslive-freemouse", _ => { Set(capi, Current == Mode.Free ? "play" : "free", null, local: true); return true; });
        }

        /// <summary>
        /// The first candidate key (with no modifier) that no other hotkey uses. vs-live once took Shift+F1, which the
        /// game already uses for creative fly speed; keys are now checked against the game's own list,
        /// which includes keys other mods registered before us.
        /// </summary>
        static GlKeys FreeKey(ICoreClientAPI capi, string code, params GlKeys[] candidates)
        {
            foreach (var key in candidates)
            {
                var clash = capi.Input.HotKeys.Values.FirstOrDefault(h => h.Code != code && h.CurrentMapping != null &&
                    h.CurrentMapping.KeyCode == (int)key && !h.CurrentMapping.Ctrl && !h.CurrentMapping.Alt && !h.CurrentMapping.Shift);
                if (clash == null) return key;
                LiveCore.Log($"hotkey {key} for {code} is taken by {clash.Code}; trying the next key");
            }
            LiveCore.Log($"HOTKEY CLASH: no free key for {code} among {string.Join(", ", candidates)}; using {candidates[0]}");
            return candidates[0];
        }

        static bool TryReadNumber(JsonNode node, out double value)
        {
            value = 0;
            if (node is not JsonValue val) return false;
            if (val.TryGetValue(out double d)) { value = d; return true; }
            if (val.TryGetValue(out float f)) { value = f; return true; }
            if (val.TryGetValue(out long l)) { value = l; return true; }
            if (val.TryGetValue(out int i)) { value = i; return true; }
            if (val.TryGetValue(out decimal m)) { value = (double)m; return true; }
            return false;
        }

        static double ReadFiniteDouble(JsonNode parent, string key, double fallback)
        {
            var node = parent?[key];
            if (node == null) return fallback;
            if (!TryReadNumber(node, out double d) || !double.IsFinite(d))
                throw new ApiError(400, $"{key} must be a finite number");
            return d;
        }

        // What is held in use, such as a drawn bow, is put away as when another slot is chosen. Otherwise the body would hold
        // it drawn until Eject ends, and then the arrow would fly. An action on a block the game ends by itself.
        static void PutAway(ICoreClientAPI capi, EntityPlayer player)
        {
            var use = player.Controls.HandUse;
            if (use is not (EnumHandInteract.HeldItemInteract or EnumHandInteract.HeldItemAttack)) return;
            try
            {
                if (player.TryStopHandAction(true, EnumItemUseCancelReason.ChangeSlot))
                    capi.Network.SendHandInteraction(2, capi.World.Player.CurrentBlockSelection, capi.World.Player.CurrentEntitySelection, use, 1, false, EnumItemUseCancelReason.ChangeSlot);
            }
            catch (Exception e) { LiveCore.Log($"viewport control: the item in the hand could not be put away: {e.Message}"); }   // a mod's own item
        }

        /// <summary>Switches mode and, when ejected, places or flies the editor camera. Runs on the client main thread.</summary>
        public static object Set(ICoreClientAPI capi, string mode, JsonNode camera, bool local = false, JsonNode fly = null, bool preserveLookOnResume = false, string cameraMode = null, string handles = null)
        {
            if (handles != null) Handles.Choose(handles);
            EnsurePlayerRendererPatched();
            var game = GameAccess.ClientWorld;
            var normalizedMode = mode?.Trim().ToLowerInvariant();
            var next = normalizedMode switch
            {
                null => Current,
                "play" => local && game is ClientMain client && !Leaving(client) &&
                    client.BlocksReceivedAndLoaded && client.Platform.IsFocused && GameAccess.InWorld
                    ? Mode.Play : Mode.Free,
                "free" => Mode.Free,
                "eject" => Mode.Eject,
                _ => throw new ApiError(400, "mode is play, free or eject"),
            };
            if (camera != null && camera is not JsonObject)
                throw new ApiError(400, "camera must be an object");
            if (fly != null && fly is not JsonObject)
                throw new ApiError(400, "fly must be an object");

            var player = capi.World.Player.Entity;
            var cam = mainCamera.GetValue(game);
            if (!string.IsNullOrWhiteSpace(cameraMode))
            {
                var targetCamMode = cameraMode.Trim().ToLowerInvariant() switch
                {
                    "firstperson" or "first_person" or "fp" => EnumCameraMode.FirstPerson,
                    "thirdperson" or "third_person" or "tp" => EnumCameraMode.ThirdPerson,
                    "overhead" or "oh" => EnumCameraMode.Overhead,
                    _ => throw new ApiError(400, $"cameraMode must be firstperson, thirdperson, or overhead, got '{cameraMode}'"),
                };
                EngineAccess.Method(cam.GetType(), "SetMode")?.Invoke(cam, new object[] { targetCamMode });
            }
            var followPlayer = EngineAccess.Field(cam.GetType(), "UpdateCameraPos");

            double camX = ReadFiniteDouble(camera, "x", player.CameraPos.X);
            double camY = ReadFiniteDouble(camera, "y", player.CameraPos.Y);
            double camZ = ReadFiniteDouble(camera, "z", player.CameraPos.Z);
            bool hasCamPos = camera != null && (camera["x"] != null || camera["y"] != null || camera["z"] != null);
            double? camYaw = camera?["yaw"] != null ? ReadFiniteDouble(camera, "yaw", 0) : null;
            double? camPitch = camera?["pitch"] != null ? ReadFiniteDouble(camera, "pitch", 0) : null;

            double flyFwd = ReadFiniteDouble(fly, "forward", 0);
            double flyRight = ReadFiniteDouble(fly, "right", 0);
            double flyUp = ReadFiniteDouble(fly, "up", 0);
            double flyDyaw = ReadFiniteDouble(fly, "dyaw", 0);
            double flyDpitch = ReadFiniteDouble(fly, "dpitch", 0);

            if (next == Mode.Eject && Current != Mode.Eject)
            {
                PutAway(capi, player);
                player.Controls.StopAllMovement();
                seatYaw = null;
                mountDrawnAt = null;
                // Only the set of movements in use knows what the hands were doing. Eject changes to the other set, and
                // without this the body would go on hitting until Eject ends.
                if (player.AnimManager is PlayerAnimationManager hands)
                {
                    hands.StopHeldAttackAnim();
                    hands.StopHeldUseAnim();
                }
                capi.Input.InWorldMouseButton.Clear();   // the button may be let go over another panel, where the game does not hear it
                // As the game does while the player looks around from its own eyes. Two different ways would make the body waver.
                if (capi.World.Player.CameraMode == EnumCameraMode.FirstPerson) player.BodyYaw = player.Pos.Yaw;
                followPlayer.SetValue(cam, false);   // the camera stays where it is until the editor moves it
            }
            if (next != Mode.Eject && Current == Mode.Eject)
            {
                rightDragFlying = false;
                hasLastMouse = false;
                followPlayer.SetValue(cam, true);    // back behind the player's eyes
                if (!preserveLookOnResume)
                {
                    // Where the player looks, which it may have been told, or turned with a boat, during Eject.
                    capi.Input.MouseYaw = player.Pos.Yaw;
                    capi.Input.MousePitch = player.Pos.Pitch;
                }
                if (capi.World.Player.CameraMode == EnumCameraMode.FirstPerson) player.BodyYaw = player.Pos.Yaw;
            }
            bool changed = ChangeMode(next, local ? "local hotkey" : "API");
            if (next != Mode.Play) Release((ClientMain)game);
            allowCharacter.SetValue(game, next != Mode.Eject);
            allowCamera.SetValue(game, next != Mode.Eject);

            if (next == Mode.Eject)
            {
                if (hasCamPos) player.CameraPos.Set(camX, camY, camZ);
                if (camYaw.HasValue) capi.Input.MouseYaw = GameMath.Mod((float)(camYaw.Value * Math.PI / 180), (float)(2 * Math.PI));
                if (camPitch.HasValue) capi.Input.MousePitch = GameMath.Clamp((float)(Math.PI - camPitch.Value * Math.PI / 180), 1.5857964f, 4.697389f);
                if (fly != null) ApplyFlyStep(capi, flyFwd, flyRight, flyUp, flyDyaw, flyDpitch);
            }
            if (!changed)
            {
                var unchangedLine = $"viewport: {Current}";
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { LiveCore.Log(unchangedLine); }
                    catch (Exception) { }
                });
            }
            return State(capi);
        }

        public static object State(ICoreClientAPI capi)
        {
            var p = capi.World.Player.Entity;
            double yawDeg = Math.Round(capi.Input.MouseYaw * 180.0 / Math.PI, 1);
            double pitchDeg = Math.Round((Math.PI - capi.Input.MousePitch) * 180.0 / Math.PI, 1);
            return new
            {
                mode = Current.ToString().ToLowerInvariant(),
                cameraMode = capi.World.Player.CameraMode.ToString().ToLowerInvariant(),
                mouseGrabbed = capi.Input.MouseGrabbed,
                firstPersonHandHidden = Current == Mode.Eject && playerRendererPatched,
                flying = Current == Mode.Eject && rightDragFlying,
                handles = Handles.Chosen,
                arrows = Handles.OnScreen(capi),
                captures, pointerMoves,
                eyeOffsetY = Math.Round(p.LocalEyePos.Y, 3),
                camera = new { x = Math.Round(p.CameraPos.X, 2), y = Math.Round(p.CameraPos.Y, 2), z = Math.Round(p.CameraPos.Z, 2), yaw = yawDeg, pitch = pitchDeg },
                player = new { x = Math.Round(p.Pos.X, 2), y = Math.Round(p.Pos.Y, 2), z = Math.Round(p.Pos.Z, 2) },
                // Where the game drew the player's own body and what it rides, and which of its two sets of movements it used.
                body = At(bodyDrawnAt),
                mount = Current == Mode.Eject && p.MountedOn?.Entity != null ? At(mountDrawnAt) : null,   // in the ordinary view the game does it right
                movements = p.AnimManager == p.TpAnimManager ? "outside" : "eyes",
            };
        }

        static object At(double[] at) => at == null ? null : new { x = Math.Round(at[0], 2), y = Math.Round(at[1], 2), z = Math.Round(at[2], 2), yaw = Math.Round(at[3], 1) };

        /// <summary>Every hotkey the game knows, with its current keys, for finding free keys.</summary>
        public static object HotKeys(ICoreClientAPI capi) => capi.Input.HotKeys.Values
            .Select(h => new { code = h.Code, name = h.Name, keys = h.CurrentMapping?.ToString(), type = h.KeyCombinationType.ToString(), hasHandler = h.Handler != null })
            .OrderBy(h => h.keys).ToList();
    }
}
