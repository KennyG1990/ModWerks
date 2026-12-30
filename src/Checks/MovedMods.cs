using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VsLive.Checks
{
    /// <summary>
    /// A world remembers in which folders its mods were. The editor gets unpacked anew, and folders get moved. This finds the
    /// mods again: the opened one, and the others beside it. The folder's name and the mod's ID must be the same.
    /// </summary>
    public static class MovedMods
    {
        public sealed record Known(string Name, string Src, string Id, string Version);

        /// <summary>Which mod of the list is played from where, and what a person has to agree to first. No Ask: nothing can be lost by it.</summary>
        public sealed record Move(int At, string To, string Ask);

        static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

        /// <summary>A folder on another computer. The editor neither plays nor looks at one: reading it can hand out the user's Windows sign-in.</summary>
        public static bool OnNetwork(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            if (folder.StartsWith(@"\\") || folder.StartsWith("//")) return true;
            try
            {
                var root = Path.GetPathRoot(folder);
                return !string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':' && new DriveInfo(root).DriveType == DriveType.Network;
            }
            catch { return false; }
        }

        public const string NoNetwork = "is on another computer. The editor plays mods from this computer only. Copy the mod's folder here and open it from there.";

        /// <param name="at">The ID and version of the mod in a folder, or null. Never asked about a folder on another computer.</param>
        /// <param name="older">Whether the first version is older than the second.</param>
        public static List<Move> Find(IReadOnlyList<Known> list, string selected, Func<string, (string Id, string Version)?> at, Func<string, string, bool> older)
        {
            (string Id, string Version)? In(string folder) => OnNetwork(folder) ? null : at(folder);
            var moves = new List<Move>();
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (Same.Equals(r.Src, selected) || string.IsNullOrEmpty(r.Id)) continue;
                bool stays = Same.Equals(In(r.Src)?.Id, r.Id);
                bool opened = Same.Equals(Path.GetFileName(selected), r.Name);
                string to = opened ? selected : Path.Combine(Path.GetDirectoryName(selected) ?? selected, r.Name);
                if (!opened && (stays || Same.Equals(to, r.Src))) continue;
                if (In(to) is not { } found || !Same.Equals(found.Id, r.Id) || list.Any(x => Same.Equals(x.Src, to))) continue;
                string ask = stays ? $"There are two copies of {r.Id}. This world was played with {r.Version} in {r.Src}, and you opened {found.Version} in {to}. To play it as before, open the first."
                    : older(found.Version, r.Version) ? $"This world was played with {r.Id} {r.Version}. The one in {to} is older: {found.Version}."
                    : opened ? null
                    : $"{r.Id} is no longer in {r.Src}. There is one in {to}.";
                moves.Add(new(i, to, ask));
            }
            return moves;
        }
    }
}
