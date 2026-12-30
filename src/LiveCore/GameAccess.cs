using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenTK.Graphics.OpenGL4;
using SkiaSharp;

using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace VsLive
{
    /// <summary>
    /// The live core's handle on the running game for the agent API: the client and server
    /// objects the engine created, their main threads, chat, frames and the game window.
    /// </summary>
    public static class GameAccess
    {
        public static object ClientWorld;   // Vintagestory.Client.NoObf.ClientMain
        public static object ServerWorld;   // Vintagestory.Server.ServerMain
        public static IntPtr Window { get; private set; }

        // Both worlds stay referenced after they close, until the next ones are made. A closed world is no world:
        // nothing runs in it any more, so a request to it would only wait, and "in world" would be untrue.
        public static ICoreClientAPI Client => ClientWorld is Vintagestory.Client.NoObf.ClientMain { disposed: true } ? null : ApiOf(ClientWorld) as ICoreClientAPI;
        public static ICoreServerAPI Server => ServerWorld is Vintagestory.Server.ServerMain { stopped: true } ? null : ApiOf(ServerWorld) as ICoreServerAPI;

        public static void RequireServer()
        {
            if (Server == null)
                throw new ApiError(409, LiveCore.IsJoinMode
                    ? $"there is no local game server (joined to external server {LiveCore.JoinAddress})"
                    : "there is no running game server");
        }

        static ICoreAPI ApiOf(object world)
        {
            if (world is IWorldAccessor w) return w.Api;
            return world == null ? null : EngineAccess.Field(world.GetType(), "api")?.GetValue(world) as ICoreAPI;
        }

        public static bool InWorld
        {
            get { try { return !ReferenceEquals(leaving, ClientWorld) && Client?.World?.Player?.Entity != null; } catch { return false; } }
        }

        // The world that is about to be left. The main thread leaves it when it gets there. Until then it is still there,
        // and "in world" would send whoever waits for the next one on into the loading of it.
        static volatile object leaving;
        internal static void Leaving() => leaving = ClientWorld;
        internal static void Entered(object world) { ClientWorld = world; leaving = null; }
        internal static void Stays() => leaving = null;

        /// <summary>
        /// This request acts as the player, or sends something through the client ("player" in Commands.json). A client
        /// that loads would pass it on before it has signed in to its own server. That one takes any other first message
        /// for a query, sends the client away, and the world is closed.
        /// </summary>
        internal static readonly AsyncLocal<bool> AsPlayer = new();
        static bool BetweenWorlds => leaving != null || Client != null && !InWorld;
        /// <summary>For what must not come between a world that is being left and the next one.</summary>
        internal static void NotWhileLoading() { if (BetweenWorlds) throw Loading(); }
        /// <summary>From the moment a world is left until its successor is made. The game has neither client nor server for a while.</summary>
        internal static bool IsLeaving => leaving != null;
        static ApiError Loading() => new(409, "the world is loading: wait until /status says \"in world\"");

        // ------------------------------------------------------------ main threads

        /// <summary>
        /// How long work may hold a game thread once it has started, for this request and all it calls. A started call
        /// normally owns its turn until it is done, however long that takes. A joining mod's own code may never be done.
        /// </summary>
        internal static readonly AsyncLocal<int?> MostRunning = new();

        /// <param name="began">When the game started on it, by Environment.TickCount64. Waiting so far counts.</param>
        static async Task<T> Finished<T>(Task<T> work, string side, long began)
        {
            if (MostRunning.Value is { } most && await Task.WhenAny(work, Task.Delay((int)Math.Clamp(began + most - Environment.TickCount64, 0, most))) != work)
            {
                _ = work.ContinueWith(t => LiveCore.Log($"the game {side} came back after all{(t.IsFaulted ? ": " + t.Exception.InnerException?.Message : "")}"));
                throw new ApiError(504, $"the game {side} has not come back from this for {most / 60_000} minutes, and nothing can interrupt it");
            }
            return await work;
        }

        public static Task<T> OnClient<T>(System.Func<ICoreClientAPI, T> work, int waitMs = 8000) =>
            OnMainThread(Client, "client", api => work((ICoreClientAPI)api), waitMs);

        public static Task<T> OnServer<T>(System.Func<ICoreServerAPI, T> work, int waitMs = 8000) =>
            OnMainThread(Server, "server", api => work((ICoreServerAPI)api), waitMs);

        public static async Task<T> OnScreenManager<T>(System.Func<object, T> work, int waitMs = 8000)
        {
            var cpType = EngineAccess.TypeByName("Vintagestory.Client.ClientProgram");
            var smType = EngineAccess.TypeByName("Vintagestory.Client.ScreenManager");
            var manager = cpType == null ? null : EngineAccess.Field(cpType, "screenManager")?.GetValue(null);
            if (manager == null || smType == null) throw new ApiError(409, "the game screen manager is not initialized yet");
            var enqueue = EngineAccess.Method(smType, "EnqueueMainThreadTask", new[] { typeof(Action) })
                ?? throw new MissingMethodException("ScreenManager.EnqueueMainThreadTask not found");
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            int claimed = 0;
            long began = Environment.TickCount64;
            enqueue.Invoke(null, new object[]
            {
                (Action)(() =>
                {
                    if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0) return;
                    Volatile.Write(ref began, Environment.TickCount64);
                    try { done.SetResult(work(manager)); }
                    catch (Exception e) { done.SetException(e); }
                })
            });
            var winner = await Task.WhenAny(done.Task, Task.Delay(waitMs));
            if (winner != done.Task && Interlocked.CompareExchange(ref claimed, 2, 0) == 0)
                throw new ApiError(504, $"the game screen manager did not run the request within {waitMs / 1000} s");
            return await Finished(done.Task, "screen manager", Volatile.Read(ref began));
        }

        const int BusyMs = 22000;

        static async Task<T> OnMainThread<T>(ICoreAPI api, string side, System.Func<ICoreAPI, T> work, int waitMs)
        {
            if (api == null)
                throw new ApiError(409, side == "server" && LiveCore.IsJoinMode
                    ? $"there is no local game server (joined to external server {LiveCore.JoinAddress})"
                    : $"there is no running game {side}");
            bool asPlayer = side == "client" && AsPlayer.Value;   // the game's thread does not know the request
            if (asPlayer && !InWorld) throw Loading();
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Only a queued callback can expire. Once started it owns the pass until completion.
            int claimed = 0;
            long began = Environment.TickCount64;
            api.Event.EnqueueMainThreadTask(() =>
            {
                if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0) return;
                Volatile.Write(ref began, Environment.TickCount64);
                try { done.SetResult(asPlayer && !InWorld ? throw Loading() : work(api)); }
                catch (Exception e) { done.SetException(e); }
            }, "vs-live-agent");
            // On a crowded computer one step of the game can take seconds. A game that is not paused gets more time: an error
            // would send an agent looking for a fault that is not there.
            bool Paused() => Client?.IsGamePaused == true;
            long until = Environment.TickCount64 + waitMs, longest = until + (waitMs >= 8000 ? BusyMs : 0);
            while (!done.Task.IsCompleted && Volatile.Read(ref claimed) == 0 && Environment.TickCount64 < (Paused() ? until : longest))
                await Task.WhenAny(done.Task, Task.Delay(100));
            if (!done.Task.IsCompleted && Interlocked.CompareExchange(ref claimed, 2, 0) == 0)
                throw new ApiError(504, $"the game {side} did not run the request within {(Environment.TickCount64 - (until - waitMs)) / 1000} s" +
                    (Paused() ? " (the game is paused)" : " (it is not paused: it is very busy, or it hangs)"));
            return await Finished(done.Task, side, Volatile.Read(ref began));
        }

        // ------------------------------------------------------------ chat

        public sealed record ChatLine(DateTime At, int Group, string Type, string Text);
        static readonly List<ChatLine> chat = new();
        static object chatAttachedTo;

        public static IReadOnlyList<ChatLine> ChatSince(DateTime since)
        {
            lock (chat) return chat.Where(c => c.At >= since).ToList();
        }

        public static IReadOnlyList<ChatLine> RecentChat(int count)
        {
            lock (chat) return chat.Skip(Math.Max(0, chat.Count - count)).ToList();
        }

        static readonly Regex markup = new("<[^>]+>", RegexOptions.Compiled);

        // ------------------------------------------------------------ frames

        static ScreenshotRenderer shots;
        static long pictures;

        /// <summary>
        /// Returns when the game has drawn what was changed just now: the picture it was at may still show the old, so it is
        /// the one after that. A game that draws nothing is waited for 10 s, well within what those who ask allow for an answer.
        /// </summary>
        internal static async Task Drawn()
        {
            long until = Environment.TickCount64 + 10_000, wanted = Interlocked.Read(ref pictures) + 2;
            while (Interlocked.Read(ref pictures) < wanted && shots != null && Client != null && Environment.TickCount64 < until) await Task.Delay(5);
        }
        static TaskCompletionSource<(int, int, byte[])> menuShotPending;

        static unsafe (int, int, byte[]) ReadDefaultFramebuffer()
        {
            var viewport = new int[4];
            GL.GetInteger(GetPName.Viewport, viewport);
            int w = viewport[2], h = viewport[3];
            GL.GetInteger(GetPName.ReadFramebufferBinding, out int previous);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, 0);
            var bytes = new byte[w * h * 4];
            fixed (byte* p = bytes) GL.ReadPixels(0, 0, w, h, PixelFormat.Bgra, PixelType.UnsignedByte, (IntPtr)p);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, previous);

            // OpenGL rows start at the bottom; images start at the top.
            var flipped = new byte[bytes.Length];
            int stride = w * 4;
            for (int y = 0; y < h; y++) System.Buffer.BlockCopy(bytes, y * stride, flipped, (h - 1 - y) * stride, stride);
            return (w, h, flipped);
        }

        internal static void AfterScreenManagerRender()
        {
            var request = Interlocked.Exchange(ref menuShotPending, null);
            if (request == null) return;
            try { request.SetResult(ReadDefaultFramebuffer()); }
            catch (Exception e) { request.SetException(e); }
        }

        /// <summary>The next rendered frame as a PNG, at most maxWidth pixels wide.</summary>
        public static async Task<byte[]> Screenshot(int maxWidth)
        {
            var cpType = EngineAccess.TypeByName("Vintagestory.Client.ClientProgram");
            var smType = EngineAccess.TypeByName("Vintagestory.Client.ScreenManager");
            var manager = cpType == null ? null : EngineAccess.Field(cpType, "screenManager")?.GetValue(null);
            var curScreen = manager == null || smType == null ? null : EngineAccess.Field(smType, "CurrentScreen")?.GetValue(manager);
            var runningType = EngineAccess.TypeByName("Vintagestory.Client.GuiScreenRunningGame");
            bool onRunningScreen = curScreen != null && runningType != null && runningType.IsInstanceOfType(curScreen);

            Task<(int, int, byte[])> raw;
            if (InWorld && onRunningScreen && shots != null && ReferenceEquals(shots.Owner, ClientWorld))
            {
                raw = shots.Request();
            }
            else
            {
                if (manager == null) throw new ApiError(409, "the game client is not rendering yet");
                var next = new TaskCompletionSource<(int, int, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
                raw = (Interlocked.CompareExchange(ref menuShotPending, next, null) ?? next).Task;
            }
            // On a crowded computer a frame can take longer than that. Only a game that draws none at all is at fault.
            const int plenty = 25_000;   // an agent's tool waits 30 s
            if (await Task.WhenAny(raw, Task.Delay(plenty)) != raw)
                throw new ApiError(504, $"no frame was rendered within {plenty / 1000} s (is the game window minimized?)");
            var (w, h, pixels) = await raw;
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            Marshal.Copy(pixels, 0, bmp.GetPixels(), pixels.Length);
            var output = bmp;
            if (maxWidth > 0 && w > maxWidth)
                output = bmp.Resize(new SKImageInfo(maxWidth, (int)((long)h * maxWidth / w), SKColorType.Bgra8888, SKAlphaType.Opaque),
                                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            try
            {
                using var data = output.Encode(SKEncodedImageFormat.Png, 100);
                return data.ToArray();
            }
            finally { if (!ReferenceEquals(output, bmp)) output.Dispose(); }
        }

        sealed class ScreenshotRenderer : IRenderer
        {
            public object Owner;
            TaskCompletionSource<(int, int, byte[])> pending;
            public double RenderOrder => 1.0;
            public int RenderRange => 0;

            public Task<(int, int, byte[])> Request()
            {
                var next = new TaskCompletionSource<(int, int, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
                var existing = Interlocked.CompareExchange(ref pending, next, null);
                return Task.FromResult((existing ?? next).Task).Unwrap();
            }

            // Runs on the render thread after the whole frame (world and GUI) is on the default framebuffer.
            public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
            {
                Interlocked.Increment(ref pictures);
                var request = Interlocked.Exchange(ref pending, null);
                if (request == null) return;
                try { request.SetResult(ReadDefaultFramebuffer()); }
                catch (Exception e) { request.SetException(e); }
            }

            public void Dispose() { }
        }

        // ------------------------------------------------------------ attaching to a new game client

        /// <summary>Called every half second: hooks chat and frames into a client once it is in a world.</summary>
        public static void Tick()
        {
            if (Window == IntPtr.Zero) Window = FindOwnWindow();
            var world = ClientWorld;
            if (world == null || ReferenceEquals(chatAttachedTo, world) || !InWorld) return;
            Client?.Event.EnqueueMainThreadTask(() => EnsureClientAttachedOnMainThread(Client), "vs-live-agent-attach");
        }

        /// <summary>Idempotently attaches chat capture, screenshot renderer, and hotkeys on the client main thread.</summary>
        public static void EnsureClientAttachedOnMainThread(ICoreClientAPI capi)
        {
            var world = ClientWorld;
            if (capi == null || world == null || ReferenceEquals(chatAttachedTo, world) || !InWorld) return;
            chatAttachedTo = world;
            capi.Event.ChatMessage += (group, message, type, data) =>
            {
                lock (chat)
                {
                    chat.Add(new ChatLine(DateTime.Now, group, type.ToString(), markup.Replace(message ?? "", "")));
                    if (chat.Count > 500) chat.RemoveRange(0, chat.Count - 500);
                }
            };
            var renderer = new ScreenshotRenderer { Owner = world };
            capi.Event.RegisterRenderer(renderer, EnumRenderStage.Done, "vs-live-screenshot");
            shots = renderer;
            capi.Event.RegisterRenderer(new DebugOverlayRenderer(), EnumRenderStage.AfterFinalComposition, "vs-live-debug-overlay");
            Handles.Attach(capi);
            ViewportControl.RegisterHotKeys(capi);
            LiveCore.Log("agent API attached to the game client (chat and screenshots)");
        }

        // ------------------------------------------------------------ the game window

        /// <summary>
        /// Saves and exits. Closing the window directly exits the process while the single-player server may still
        /// be writing chunks: a stop at 20:49 saved the player and map regions but no chunks, and the blocks placed
        /// in that session were lost. So the engine first leaves the world, the server finishes its
        /// save, and only then does the engine exit. This also works when the window is gone.
        /// A world still loading has no game screen to leave yet: the leave waits for it, since leaving nothing and then
        /// waiting for a save that never starts held a build for 15 minutes.
        /// </summary>
        public static bool RequestClose()
        {
            var sm = EngineAccess.TypeByName("Vintagestory.Client.ScreenManager");
            var running = EngineAccess.TypeByName("Vintagestory.Client.GuiScreenRunningGame");
            var platform = sm == null ? null : EngineAccess.Field(sm, "Platform").GetValue(null);
            if (platform == null) return false;
            var enqueue = EngineAccess.Method(sm, "EnqueueMainThreadTask", new[] { typeof(Action) });
            var serverRunning = EngineAccess.Property(platform.GetType(), "IsServerRunning");
            var exit = EngineAccess.Methods(platform.GetType(), "WindowExit").First(m => m.GetParameters().Length == 2);
            var softExit = Enum.Parse(exit.GetParameters()[1].ParameterType, "SoftExit");

            EnginePatches.DrainTerrain();
            var left = new TaskCompletionSource<bool>();
            Action leave = () =>
            {
                var manager = EngineAccess.Field(EngineAccess.TypeByName("Vintagestory.Client.ClientProgram"), "screenManager").GetValue(null);
                var screen = EngineAccess.Field(sm, "CurrentScreen").GetValue(manager);
                bool inGame = screen != null && running.IsInstanceOfType(screen);
                if (inGame)
                {
                    var exitOrRedirect = EngineAccess.Method(running, "ExitOrRedirect");
                    exitOrRedirect.Invoke(screen, new object[] { false, "ModWerks: quit (saving first)", softExit });
                }
                // No world screen and no server: nothing is loading, so there is nothing to save.
                left.TrySetResult(inGame || !(bool)serverRunning.GetValue(platform));
            };
            Task.Run(async () =>
            {
                // A world that is still loading has no game screen yet; leave once it has one.
                for (bool said = false; ; said = true)
                {
                    left = new TaskCompletionSource<bool>();
                    enqueue.Invoke(null, new object[] { leave });
                    if (await left.Task) break;
                    if (!said) LiveCore.Log("quit: the world is still loading; leaving it once it has loaded");
                    await Task.Delay(500);
                }
                await Task.Delay(1500);
                while ((bool)serverRunning.GetValue(platform)) await Task.Delay(250);
                LiveCore.Log("quit: the server stopped; exiting");
                enqueue.Invoke(null, new object[] { (Action)(() => exit.Invoke(platform, new[] { "ModWerks: quit after saving", softExit })) });
                await Task.Delay(30_000);
                LiveCore.Log("quit: window teardown stalled after server stop; exiting process cleanly");
                Environment.Exit(0);
            });
            LiveCore.Log("quit: leaving the world so the server can finish saving");
            return true;
        }

        // The game's window is found while it is still a top-level window: the editor makes it a
        // child of its own window later, after which it no longer shows up here.
        static IntPtr FindOwnWindow()
        {
            uint me = (uint)Environment.ProcessId;
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == me && IsWindowVisible(h) && GetWindowTextLength(h) > 0) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
    }

    /// <summary>An error the agent API returns with an HTTP status.</summary>
    public sealed class ApiError : Exception
    {
        public int Status { get; }
        public ApiError(int status, string message) : base(message) => Status = status;
    }
}
