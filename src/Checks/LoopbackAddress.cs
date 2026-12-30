using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VsLive.Checks
{
    /// <summary>
    /// Loopback-only validation for --join and clean removal of copied sign-in tokens from throwaway folders.
    /// </summary>
    public static class LoopbackAddress
    {
        public const int DefaultPort = 42420;
        const string RejectMessage = "Only loopback addresses (127.0.0.1, localhost, [::1]) are allowed for --join.";

        public static string NormalizeOrThrow(string raw)
        {
            if (!TryNormalize(raw, out var normalized, out _, out _, out var error))
                throw new ArgumentException(error ?? RejectMessage);
            return normalized;
        }

        public static bool TryNormalize(string raw, out string normalized, out string host, out int port, out string error)
        {
            normalized = null;
            host = null;
            port = DefaultPort;
            error = null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Specify a loopback host[:port] such as 127.0.0.1:42420.";
                return false;
            }

            var s = raw.Trim();
            if (s.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '/', '\\', '?', '#', '@' }) >= 0 ||
                s.Contains("://", StringComparison.Ordinal) ||
                s.StartsWith("vh-", StringComparison.OrdinalIgnoreCase))
            {
                error = RejectMessage;
                return false;
            }

            string rawHost;
            string rawPort = null;

            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1)
                {
                    error = RejectMessage;
                    return false;
                }
                rawHost = s[1..close];
                if (close + 1 < s.Length)
                {
                    if (s[close + 1] != ':' || close + 2 >= s.Length)
                    {
                        error = RejectMessage;
                        return false;
                    }
                    rawPort = s[(close + 2)..];
                }
            }
            else if (string.Equals(s, "::1", StringComparison.Ordinal))
            {
                rawHost = "::1";
            }
            else
            {
                int firstColon = s.IndexOf(':');
                int lastColon = s.LastIndexOf(':');
                if (firstColon != lastColon)
                {
                    error = RejectMessage;
                    return false;
                }
                if (firstColon > 0)
                {
                    rawHost = s[..firstColon];
                    rawPort = s[(firstColon + 1)..];
                    if (string.IsNullOrEmpty(rawPort))
                    {
                        error = "Port number after ':' cannot be empty.";
                        return false;
                    }
                }
                else
                {
                    rawHost = s;
                }
            }

            if (rawPort != null)
            {
                if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                {
                    error = $"Invalid port '{rawPort}'. Port must be between 1 and 65535.";
                    return false;
                }
            }

            if (string.Equals(rawHost, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                host = "localhost";
                normalized = $"localhost:{port}";
                return true;
            }

            if (!IPAddress.TryParse(rawHost, out var ip) || !IPAddress.IsLoopback(ip))
            {
                error = RejectMessage;
                return false;
            }

            host = ip.ToString();
            normalized = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]:{port}" : $"{host}:{port}";
            return true;
        }

        static readonly string[] SensitiveStringKeys =
        {
            "sessionkey",
            "sessionsignature",
            "useremail",
            "entitlements",
            "mptoken",
        };

        // The game's settings, its own backup of them, and what it writes just before it replaces them.
        static readonly string[] SettingsFiles = { "clientsettings.json", "clientsettings.bkp", "clientsettings.tmp" };

        static string OrdinaryData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VintagestoryData");

        /// <summary>
        /// The sign-in the engine takes over from the ordinary game: its key, or null when nobody is signed in there, or when
        /// this folder has a sign-in of its own. Kept in memory while the game runs, for RemoveCopiedSignIn.
        /// </summary>
        public static string CopiedSignIn(string dataPath, string ordinary = null)
        {
            var key = SessionKey(Path.Combine(ordinary ?? OrdinaryData, SettingsFiles[0]));
            return key != null && (SessionKey(Path.Combine(dataPath, SettingsFiles[0])) ?? key) == key ? key : null;
        }

        /// <summary>
        /// The engine takes the player's sign-in from the ordinary game, and the game writes it into the settings of the
        /// folder it plays in. This takes such a copy out again when the game has ended; the next start takes it anew.
        /// A sign-in that is not a copy, made by logging in from the editor's own game, stays.
        /// </summary>
        /// <param name="copied">The key that was copied. Without it, the one the ordinary game has now.</param>
        public static void RemoveCopiedSignIn(string dataPath, string ordinary = null, string copied = null)
        {
            copied ??= SessionKey(Path.Combine(ordinary ?? OrdinaryData, SettingsFiles[0]));
            if (copied == null || IsOrdinary(dataPath, ordinary)) return;
            foreach (var file in SettingsFiles.Select(f => Path.Combine(dataPath, f)).Where(f => SessionKey(f) == copied))
                Forget(file);
        }

        static bool IsOrdinary(string dataPath, string ordinary = null) =>
            string.Equals(FileHolders.RealFolder(dataPath), FileHolders.RealFolder(ordinary ?? OrdinaryData), StringComparison.OrdinalIgnoreCase);

        static string SessionKey(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var settings = JsonNode.Parse(stream)?["stringSettings"] as JsonObject;
                var key = settings?.FirstOrDefault(kv => kv.Key.Equals("sessionkey", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
                return string.IsNullOrEmpty(key) ? null : key;
            }
            catch { return null; }   // no such file, or not readable: nothing to compare
        }

        /// <summary>
        /// Removes any sign-in from a throwaway client data folder without touching the user's own settings.
        /// </summary>
        public static void ScrubCopiedSignIn(string dataPath, string ordinary = null)
        {
            if (string.IsNullOrWhiteSpace(dataPath)) return;
            try { if (IsOrdinary(dataPath, ordinary)) return; }
            catch { return; }
            foreach (var file in SettingsFiles) Forget(Path.Combine(dataPath, file));
        }

        static void Forget(string cfgPath)
        {
            if (!cfgPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(cfgPath); } catch { }
                return;
            }
            if (!File.Exists(cfgPath)) return;

            try
            {
                var raw = File.ReadAllText(cfgPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return;
                if (JsonNode.Parse(raw) is not JsonObject root) return;
                bool changed = false;

                if (root["stringSettings"] is JsonObject strObj)
                {
                    var removeKeys = new List<string>();
                    foreach (var kv in strObj)
                    {
                        foreach (var k in SensitiveStringKeys)
                        {
                            if (string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase))
                            {
                                removeKeys.Add(kv.Key);
                                break;
                            }
                        }
                    }
                    foreach (var k in removeKeys)
                    {
                        strObj.Remove(k);
                        changed = true;
                    }
                }

                if (root["boolSettings"] is JsonObject boolObj)
                {
                    var removeBoolKeys = new List<string>();
                    foreach (var kv in boolObj)
                    {
                        if (string.Equals(kv.Key, "hasgameserver", StringComparison.OrdinalIgnoreCase))
                            removeBoolKeys.Add(kv.Key);
                    }
                    foreach (var k in removeBoolKeys)
                    {
                        boolObj.Remove(k);
                        changed = true;
                    }
                }

                if (!changed) return;
                var tmp = cfgPath + ".scrub.tmp";
                File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, Encoding.UTF8);
                File.Move(tmp, cfgPath, overwrite: true);
            }
            catch
            {
                // Leave file untouched rather than corrupting diagnostics on shutdown race.
            }
        }
    }
}
