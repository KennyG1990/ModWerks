using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VsLive.Checks
{
    /// <summary>The newest entry of the game's client-crash.log, and the lesson it matches, if any.</summary>
    public sealed record Crash(DateTime At, string Error, IReadOnlyList<string> Frames, string KnownCause, string Fix, int Lesson);

    /// <summary>
    /// Reads the game's crash log so a crash reaches the editor, the harness and agents without anyone pasting it.
    /// Known crashes are matched to the lesson that explains them. When you solve a new crash, add its signature
    /// here with its lesson issue.
    /// </summary>
    public static class CrashLog
    {
        public const int CrashNotSurfaced = 51, StubWithoutTextures = 59, ThreadCrashUnseen = 60,
                         StagedCopyKeptDeletedFiles = 73, LiveTextureWithoutColors = 74,
                         HalfInstalledType = 79;

        sealed record Signature(string[] AllOf, string Cause, string Fix, int Lesson);

        static readonly Signature[] Known =
        {
            new(new[] { "IndexOutOfRangeException", "UpdateSSBOMesh" },
                "A block whose shape is a mesh (OBJ or glTF) is in the chunk mesh. The 1.22 chunk renderer takes quads only.",
                "Run vs_check (rule VSL001): give the block a class that empties its chunk mesh and a block entity that draws it.",
                ModDoctor.MeshBlockInChunk),
            new(new[] { "NullReferenceException", "BlockToolRack.OnCollectTextures" },
                "A tool or rackable item has a JSON shape with no \"textures\" (for example an empty stub next to an OBJ). The tool rack reads every tool's shape textures while the world loads.",
                "Give the item's .json shape \"textures\": {} (rule VSL008), or remove the stub.",
                StubWithoutTextures),
            new(new[] { "Object reference not set", "BlockToolRack.OnCollectTextures" },
                "A tool or rackable item has a JSON shape with no \"textures\" (for example an empty stub next to an OBJ). The tool rack reads every tool's shape textures while the world loads.",
                "Give the item's .json shape \"textures\": {} (rule VSL008), or remove the stub.",
                StubWithoutTextures),
            new(new[] { "NullReferenceException", "TextureAtlasManager.GetRandomColor" },
                "A texture was put in the atlas after startup without its colours. The world map, particles and block colours read them.",
                "Place textures added while the game runs through the engine's own runtime update, which also computes the colours (LiveContent.PlaceNewTextures).",
                LiveTextureWithoutColors),
            new(new[] { "NullReferenceException", "Block.GetColorWithoutTint" },
                "A block type was in the client's tables without being loaded (no api), and the world map thread drew it. A live content pass that failed halfway leaves one behind.",
                "A failed client pass must put the replaced types back, and a type read from a packet gets its api before it goes in (LiveContent.ClientPass).",
                HalfInstalledType),
            new(new[] { "NullReferenceException", "WorldAPI.get_CurrentPlayStyle" },
                "A mod's worldconfig.json omits \"playStyles\" (or sets it to null). Vintage Story 1.22.7 iterates mod.WorldConfig.PlayStyles without a null check when starting a world or hovering a save.",
                "Run vs_check (rule VSL011) and add \"playStyles\": [] to root worldconfig.json.",
                ModDoctor.WorldConfigIssue),
            new(new[] { "Object reference not set", "WorldAPI.get_CurrentPlayStyle" },
                "A mod's worldconfig.json omits \"playStyles\" (or sets it to null). Vintage Story 1.22.7 iterates mod.WorldConfig.PlayStyles without a null check when starting a world or hovering a save.",
                "Run vs_check (rule VSL011) and add \"playStyles\": [] to root worldconfig.json.",
                ModDoctor.WorldConfigIssue),
            new(new[] { "NullReferenceException", "GuiScreenSingleplayer.getHoverText" },
                "A mod's worldconfig.json omits \"playStyles\" (or sets it to null). Vintage Story 1.22.7 iterates mod.WorldConfig.PlayStyles without a null check when starting a world or hovering a save.",
                "Run vs_check (rule VSL011) and add \"playStyles\": [] to root worldconfig.json.",
                ModDoctor.WorldConfigIssue),
            new(new[] { "Object reference not set", "GuiScreenSingleplayer.getHoverText" },
                "A mod's worldconfig.json omits \"playStyles\" (or sets it to null). Vintage Story 1.22.7 iterates mod.WorldConfig.PlayStyles without a null check when starting a world or hovering a save.",
                "Run vs_check (rule VSL011) and add \"playStyles\": [] to root worldconfig.json.",
                ModDoctor.WorldConfigIssue),
            new(new[] { "NullReferenceException", "GenStructures.LoadStructures" },
                "A mod's worldgen/structures.json omits \"rocktypeRemapGroups\", \"schematicYOffsets\", or \"structures\" (or sets them to null). Vintage Story 1.22.7 iterates them without null checks during standard worldgen startup.",
                "Run vs_check (rule VSL012) and ensure worldgen/structures.json declares rocktypeRemapGroups: {}, schematicYOffsets: {}, and structures: [...].",
                ModDoctor.WorldgenIssue),
            new(new[] { "Object reference not set", "GenStructures.LoadStructures" },
                "A mod's worldgen/structures.json omits \"rocktypeRemapGroups\", \"schematicYOffsets\", or \"structures\" (or sets them to null). Vintage Story 1.22.7 iterates them without null checks during standard worldgen startup.",
                "Run vs_check (rule VSL012) and ensure worldgen/structures.json declares rocktypeRemapGroups: {}, schematicYOffsets: {}, and structures: [...].",
                ModDoctor.WorldgenIssue),
            new(new[] { "NullReferenceException", "DiscDepositGenerator.GetAbsAvgQuantity" },
                "A mod's worldgen/deposits JSON omits required attributes fields (such as \"thickness\", \"radius\", \"yPosRel\", or \"depth\"). Vintage Story 1.22.7 dereferences DepositVariant attributes without null checks in DiscDepositGenerator.GetAbsAvgQuantity.",
                "Run vs_check (rule VSL012) and ensure every disc* deposit defines attributes.thickness, attributes.radius, and yPosRel or depth as required by its generator.",
                ModDoctor.WorldgenIssue),
            new(new[] { "Object reference not set", "DiscDepositGenerator.GetAbsAvgQuantity" },
                "A mod's worldgen/deposits JSON omits required attributes fields (such as \"thickness\", \"radius\", \"yPosRel\", or \"depth\"). Vintage Story 1.22.7 dereferences DepositVariant attributes without null checks in DiscDepositGenerator.GetAbsAvgQuantity.",
                "Run vs_check (rule VSL012) and ensure every disc* deposit defines attributes.thickness, attributes.radius, and yPosRel or depth as required by its generator.",
                ModDoctor.WorldgenIssue),
            new(new[] { "NullReferenceException", "ServerEventAPI.TriggerInitWorldGen" },
                "A mod registered a static method directly with sapi.Event.InitWorldGenerator. Vintage Story 1.22.7 calls item.Target.GetType().Name inside ServerEventAPI.TriggerInitWorldGen without a null check, throwing when Delegate.Target is null.",
                "Wrap the InitWorldGenerator handler in a non-null instance target or closure (and register InitWorldGenerator before ChunkColumnGeneration) so Delegate.Target is non-null.",
                ModDoctor.WorldgenIssue),
            new(new[] { "Object reference not set", "ServerEventAPI.TriggerInitWorldGen" },
                "A mod registered a static method directly with sapi.Event.InitWorldGenerator. Vintage Story 1.22.7 calls item.Target.GetType().Name inside ServerEventAPI.TriggerInitWorldGen without a null check, throwing when Delegate.Target is null.",
                "Wrap the InitWorldGenerator handler in a non-null instance target or closure (and register InitWorldGenerator before ChunkColumnGeneration) so Delegate.Target is non-null.",
                ModDoctor.WorldgenIssue),
        };

        public static string PathIn(string gameLogsDir) => Path.Combine(gameLogsDir, "client-crash.log");

        public static string ServerPathIn(string gameLogsDir) => Path.Combine(gameLogsDir, "server-crash.log");

        /// <summary>
        /// The newest crash at or after <paramref name="since"/>, or null. Covers client-crash.log and
        /// server-crash.log for fatal shutdown crashes, plus client-main.log and server-main.log for
        /// thread crashes that log "[Fatal]" and hold on a modal dialog without writing a crash log.
        /// </summary>
        public static Crash Latest(string gameLogsDir, DateTime since)
        {
            if (string.IsNullOrWhiteSpace(gameLogsDir) || !Directory.Exists(gameLogsDir)) return null;
            var candidates = new (Crash crash, bool isCrashLog)[]
            {
                (FromCrashLog(PathIn(gameLogsDir), since), true),
                (FromCrashLog(ServerPathIn(gameLogsDir), since), true),
                (FromMainLog(Path.Combine(gameLogsDir, "client-main.log"), since), false),
                (FromMainLog(Path.Combine(gameLogsDir, "server-main.log"), since), false),
            };
            Crash best = null;
            bool bestIsCrashLog = false;
            foreach (var (crash, isCrashLog) in candidates)
            {
                if (crash == null) continue;
                if (best == null ||
                    crash.At > best.At ||
                    (crash.At == best.At && (
                        (crash.KnownCause != null && best.KnownCause == null) ||
                        (crash.KnownCause == null) == (best.KnownCause == null) && isCrashLog && !bestIsCrashLog)))
                {
                    best = crash;
                    bestIsCrashLog = isCrashLog;
                }
            }
            return best;
        }

        static string ReadShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            return r.ReadToEnd();
        }

        static bool IsNonFatalLogLine(string line) =>
            line.Contains("[Notification]") || line.Contains("[Event]") || line.Contains("[Warning]") ||
            line.Contains("[Debug]") || line.Contains("[VerboseDebug]");

        static Crash FromMainLog(string path, DateTime since)
        {
            if (!File.Exists(path) || File.GetLastWriteTime(path) < since) return null;
            var lines = ReadShared(path).Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            int fatal = lines.FindLastIndex(l => l.Contains("[Fatal]"));
            if (fatal < 0) return null;
            var m = Regex.Match(lines[fatal], @"^(\d{1,2}\.\d{1,2}\.\d{4} \d{1,2}:\d{2}:\d{2})");
            if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, new[] { "d.M.yyyy H:mm:ss", "dd.MM.yyyy HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
            if (at < since.AddSeconds(-2)) return null;
            var after = lines.Skip(fatal + 1)
                .TakeWhile(l => !IsNonFatalLogLine(l) &&
                    (l.StartsWith("   ") || l.StartsWith("\t") || l.Contains("[Error]") || l.Contains("[Fatal]") || l.Contains("Exception") || l.StartsWith("--- End of")))
                .Take(40)
                .ToList();
            var error = after.FirstOrDefault(l => l.Contains("Exception")) ?? lines[fatal];
            int tag = error.IndexOf("] ", StringComparison.Ordinal);
            if (tag >= 0) error = error[(tag + 2)..];
            int fatalTag = lines[fatal].IndexOf("] ", StringComparison.Ordinal);
            string fatalHeader = fatalTag >= 0 ? lines[fatal][(fatalTag + 2)..] : lines[fatal];
            string fullError = error == fatalHeader ? fatalHeader.Trim() : (fatalHeader.Trim() + " " + error.Trim()).Trim();
            var frames = after.Where(l => l.TrimStart().StartsWith("at ")).Take(6).Select(l => l.Trim()).ToList();
            return Match(at, fullError, frames);
        }

        static Crash Match(DateTime at, string error, List<string> frames)
        {
            var all = error + "\n" + string.Join("\n", frames);
            var known = Known.FirstOrDefault(s => s.AllOf.All(k => all.Contains(k, StringComparison.Ordinal)));
            return new Crash(at, error, frames, known?.Cause, known?.Fix, known?.Lesson ?? 0);
        }

        static Crash FromCrashLog(string path, DateTime since)
        {
            if (!File.Exists(path) || File.GetLastWriteTime(path) < since) return null;
            var text = ReadShared(path);

            var heads = Regex.Matches(text, @"^(\d{1,2}-\w{3}-\d{2} \d{1,2}:\d{2}:\d{2}): Critical error occurred", RegexOptions.Multiline);
            if (heads.Count == 0) return null;
            var head = heads[^1];
            if (!DateTime.TryParseExact(head.Groups[1].Value, new[] { "dd-MMM-yy HH:mm:ss", "d-MMM-yy H:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) at = File.GetLastWriteTime(path);
            if (at < since.AddSeconds(-2)) return null;

            var body = text[(head.Index + head.Length)..];
            var next = body.IndexOf("Game Version:", StringComparison.Ordinal);
            if (next >= 0) body = body[..next];
            var lines = body.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            var error = lines.FirstOrDefault(l => Regex.IsMatch(l, @"^\S*(Exception|Error)\b")) ?? lines.FirstOrDefault(l => l.Contains("Exception")) ?? "unknown error";
            var frames = lines.Where(l => l.TrimStart().StartsWith("at ")).Take(6).Select(l => l.Trim()).ToList();

            return Match(at, error.Trim(), frames);
        }

        public static string Describe(Crash c) =>
            $"The game crashed at {c.At:HH:mm:ss}: {c.Error}" +
            (c.KnownCause != null ? $" Known cause: {c.KnownCause} Fix: {c.Fix} (lesson {c.Lesson})" : " Not a known crash: read the frames, and when you solve it add its signature to src/Checks/CrashLog.cs.");
    }
}
