using System.Text.Json.Nodes;
using System.Net.Http;
using System.Text;

namespace VsLive.Editor
{
    /// <summary>Asks the running game: every call to its local API goes through here, with the secret it needs.</summary>
    internal sealed class GameClient(MainWindow main)
    {
        internal static volatile string activeGameSecret;

        internal static string GenerateOrInheritGameSecret()
        {
            var env = Environment.GetEnvironmentVariable("VSLIVE_GAME_SECRET");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            return VsLive.Checks.ApiSecret.New();
        }

        internal bool IsGameRunning() => main.Game.session != null && !main.Game.session.HasExited;

        internal void RequireRunningGame(string action)
        {
            if (!IsGameRunning())
                throw new InvalidOperationException($"Start the game with Play before {action}.");
        }

        internal async Task<JsonNode> CallGameApiAsync(HttpMethod method, string routeAndQuery, JsonNode body = null)
        {
            string url = $"http://127.0.0.1:{main.paths.ApiPort}/{routeAndQuery.TrimStart('/')}";
            HttpResponseMessage reply;
            if (method == HttpMethod.Get)
            {
                reply = await http.GetAsync(url);
            }
            else
            {
                string json = body?.ToJsonString() ?? "{}";
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                reply = await http.PostAsync(url, content);
            }

            using (reply)
            {
                var raw = await reply.Content.ReadAsStringAsync();
                var parsed = string.IsNullOrWhiteSpace(raw) ? new JsonObject() : JsonNode.Parse(raw);
                if (!reply.IsSuccessStatusCode)
                    throw new InvalidOperationException((string)parsed?["error"] ?? $"Engine request failed ({(int)reply.StatusCode}).");
                return parsed;
            }
        }

        internal sealed class GameSecretHandler() : System.Net.Http.DelegatingHandler(new System.Net.Http.SocketsHttpHandler { UseProxy = false })
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var secret = activeGameSecret;
                if (!string.IsNullOrEmpty(secret))
                {
                    request.Headers.Remove("X-VsLive-Secret");
                    request.Headers.TryAddWithoutValidation("X-VsLive-Secret", secret);
                }
                return base.SendAsync(request, cancellationToken);
            }
        }

        internal static readonly System.Net.Http.HttpClient http = new(new GameSecretHandler()) { Timeout = TimeSpan.FromMinutes(3) };
        /// <summary>For opening a mod: a mod may hold the game for two minutes, and then its world has to load again. Shorter than what an agent's request waits.</summary>
        internal static readonly System.Net.Http.HttpClient patient = new(new GameSecretHandler()) { Timeout = TimeSpan.FromMinutes(9) };
    }
}
