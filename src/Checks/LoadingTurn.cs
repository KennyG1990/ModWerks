using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VsLive.Checks
{
    /// <summary>
    /// The games on one computer load one after another. A world that loads takes all there is for a while: alone it
    /// needs less than a minute, and among a few others many minutes, and so do they. A game that nobody watches waits for its
    /// turn, and for memory. A game in a window starts at once, and the others wait for that one.
    /// Windows keeps the turn, between all editors of whoever is signed in, and takes it back from an editor that is gone.
    /// </summary>
    public sealed class LoadingTurn : IDisposable
    {
        public sealed class Rules
        {
            public string Name = Environment.GetEnvironmentVariable("VSLIVE_LOADING_TURN") is { Length: > 0 } own ? own : "ModWerks.GameLoads";
            /// <summary>So long a game may load before the next one gets the turn all the same.</summary>
            public TimeSpan Longest = TimeSpan.FromMinutes(10);
            /// <summary>So long one waits at most. Longer than one may load, or all that wait for one that hangs would start at once.</summary>
            public TimeSpan Patience = TimeSpan.FromMinutes(30);
            /// <summary>What a game needs while it loads, and how long to wait for it. After that it starts with what there is.</summary>
            public double MemoryGB = 3.5;
            public TimeSpan ForMemory = TimeSpan.FromMinutes(3);
            public Func<double> FreeGB = FreeMemoryGB;
        }

        readonly ManualResetEventSlim loaded = new();

        LoadingTurn() { }

        /// <summary>Returns when the game may start, null when it was called off. Dispose it when the world is there, or the game is gone.</summary>
        /// <param name="waits">False for a game that somebody watches.</param>
        /// <param name="tell">Is told what is waited for, each time that changes. On a thread of its own.</param>
        public static Task<LoadingTurn> Take(bool waits, Action<string> tell, CancellationToken off, Rules rules = null)
        {
            rules ??= new Rules();
            var turn = new LoadingTurn();
            var starts = new TaskCompletionSource<LoadingTurn>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Windows gives a mutex to a thread, so one thread takes it, keeps it and gives it back.
            new Thread(() => Hold(turn, starts, waits, tell, off, rules)) { IsBackground = true, Name = "turn to load a game" }.Start();
            return starts.Task;
        }

        static void Hold(LoadingTurn turn, TaskCompletionSource<LoadingTurn> starts, bool waits, Action<string> tell, CancellationToken off, Rules rules)
        {
            Mutex between = null;
            bool mine = false;
            string told = null;
            void Tell(string what)
            {
                if (what == told) return;
                told = what;
                tell?.Invoke(what);
            }
            try
            {
                between = new Mutex(false, @"Local\" + rules.Name);
                var waited = Stopwatch.StartNew();
                while (!(mine = Mine(between, waits ? 250 : 0)) && waits && waited.Elapsed < rules.Patience && !off.IsCancellationRequested)
                    Tell("another game on this computer is still loading");
                waited.Restart();
                while (waits && !off.IsCancellationRequested && waited.Elapsed < rules.ForMemory && rules.FreeGB() is var free && free < rules.MemoryGB)
                {
                    Tell($"this computer has less than {rules.MemoryGB:0.#} GB of free memory");
                    off.WaitHandle.WaitOne(500);
                }
            }
            catch (Exception ex) { Trace.TraceWarning("The turn to load a game: " + ex.Message); }   // never a reason not to play
            starts.TrySetResult(off.IsCancellationRequested ? null : turn);
            // One that started beside another takes the turn as soon as that one is done: it still loads.
            var loads = Stopwatch.StartNew();
            while (!mine && between != null && !off.IsCancellationRequested && !turn.loaded.IsSet && loads.Elapsed < rules.Longest) mine = Mine(between, 250);
            if (mine)
            {
                if (!off.IsCancellationRequested && rules.Longest - loads.Elapsed is var left && left > TimeSpan.Zero) turn.loaded.Wait(left);
                between.ReleaseMutex();
            }
            between?.Dispose();
        }

        static bool Mine(Mutex between, int wait)
        {
            try { return between.WaitOne(wait); }
            catch (AbandonedMutexException) { return true; }   // its editor is gone
        }

        public void Dispose() => loaded.Set();

        public static double FreeMemoryGB()
        {
            var now = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref now) ? now.Free / (double)(1L << 30) : double.MaxValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus
        {
            public uint Length, Load;
            public ulong All, Free, AllPages, FreePages, AllVirtual, FreeVirtual, More;
        }

        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatus now);
    }
}
