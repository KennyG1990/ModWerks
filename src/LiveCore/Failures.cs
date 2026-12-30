using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace VsLive
{
    /// <summary>
    /// Every live change the running game could not take, numbered, with where it broke. The MCP server puts the ones
    /// an agent has not seen at the top of its next tool reply, so a failure is heard about before the next change is
    /// made on top of it. The editor's Live edits panel shows the same first line.
    /// </summary>
    public static class Failures
    {
        public sealed record Failure(int Seq, DateTime At, string What, string Error, string Where, string Detail);

        /// <summary>A failure while reading one mod file: the failure names the file, which is what the agent fixes.</summary>
        public sealed class FileError(string file, Exception inner) : Exception($"{file}: {inner.Message}", inner)
        {
            public string File => file;
        }

        static readonly List<Failure> list = new();
        static int seq;

        public static int Last { get { lock (list) return seq; } }

        public static List<Failure> Since(int after) { lock (list) return list.Where(f => f.Seq > after).ToList(); }

        // Keep stack traces and local filesystem details out of the join response.
        internal static ApiError JoinError(string mod, string stage, Exception failure)
        {
            var cause = failure;
            string asset = null;
            while (cause.InnerException != null)
            {
                if (cause is FileError file) asset = file.File;
                if (cause is not (FileError or System.Reflection.TargetInvocationException or
                    AggregateException { InnerExceptions.Count: 1 })) break;
                cause = cause.InnerException;
            }
            var summary = (asset == null ? "" : asset + " — ") + cause.GetType().Name + ": " + cause.Message;
            int end = summary.IndexOfAny(new[] { '\r', '\n' });
            if (end >= 0) summary = summary[..end];
            summary = System.Text.RegularExpressions.Regex.Replace(summary,
                @"(?:[A-Za-z]:[\\/]|\\\\|(?<![\w:])\/).*", "[local path omitted]");
            if (summary.Length > 480) summary = summary[..480] + "…";
            string what = $"{mod} could not join during {stage}";
            Add(what, summary, Where(cause), failure.ToString());
            return new ApiError((cause as ApiError)?.Status ?? 500, $"{what}. {summary}");
        }

        /// <summary>Records a failure and logs it as "what: error at where", then the full detail.</summary>
        public static void Add(string what, Exception e)
        {
            if (e is System.Reflection.TargetInvocationException t && t.InnerException != null) e = t.InnerException;
            if (e is FileError fe)
            {
                var inner = fe.InnerException is System.Reflection.TargetInvocationException ti && ti.InnerException != null ? ti.InnerException : fe.InnerException;
                Add(what, $"{fe.File}: {inner.GetType().Name}: {inner.Message}", Where(inner), inner.ToString());
                return;
            }
            Add(what, $"{e.GetType().Name}: {e.Message}", Where(e), e.ToString());
        }

        public static void Add(string what, string error, string where = null, string detail = null)
        {
            lock (list)
            {
                list.Add(new Failure(++seq, DateTime.Now, what, error, where, detail));
                if (list.Count > 200) list.RemoveAt(0);
            }
            LiveCore.Log($"{what}: {error}{(where != null ? " at " + where : "")}" + (detail != null ? Environment.NewLine + detail : ""));
        }

        /// <summary>The frame that threw and, when that is engine code, the vs-live frame that called into it.</summary>
        static string Where(Exception e)
        {
            var frames = new StackTrace(e, true).GetFrames().Where(f => f.GetMethod() != null).ToList();
            if (frames.Count == 0) return null;
            string Name(StackFrame f)
            {
                var m = f.GetMethod();
                var file = f.GetFileName();
                return $"{m.DeclaringType?.Name}.{m.Name}" + (file != null && f.GetFileLineNumber() > 0 ? $" ({System.IO.Path.GetFileName(file)}:{f.GetFileLineNumber()})" : "");
            }
            bool Ours(StackFrame f) => f.GetMethod().DeclaringType?.Namespace?.StartsWith("VsLive") == true;
            var threw = frames[0];
            var ours = frames.FirstOrDefault(Ours);
            return ours == null || ours == threw ? Name(threw) : $"{Name(threw)}, called from {Name(ours)}";
        }
    }
}
