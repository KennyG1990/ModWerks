using System;
using System.Security.Cryptography;
using System.Text;

namespace VsLive.Checks
{
    /// <summary>
    /// The shared secret in front of the two local APIs. Listening on 127.0.0.1 keeps other computers out,
    /// not other programs on this one: without this, an agent the user denied could approve itself over HTTP.
    /// </summary>
    public static class ApiSecret
    {
        public const string Header = "X-VsLive-Secret";
        public const string EditorVariable = "VSLIVE_EDITOR_SECRET";
        public const string GameVariable = "VSLIVE_GAME_SECRET";

        public static string New() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        /// <summary>
        /// The secret the launcher chose, else a new one. It is taken out of this process's environment, so the game
        /// and the mods running in it never inherit the editor's secret.
        /// </summary>
        public static string TakeOrCreate(string variable)
        {
            var given = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, null);
            return string.IsNullOrWhiteSpace(given) ? New() : given.Trim();
        }

        /// <summary>An API without a secret lets nobody in; it never means "no check".</summary>
        public static bool Matches(string expected, string supplied)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied)) return false;
            var a = Encoding.UTF8.GetBytes(expected);
            var b = Encoding.UTF8.GetBytes(supplied);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }
    }
}
