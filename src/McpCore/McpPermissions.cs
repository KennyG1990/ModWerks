using System.Text.Json.Nodes;
using VsLive.Checks;

namespace VsLive.Mcp
{
    /// <summary>Permission scopes granted to external AI agents via OAuth 2.1 or the stdio bridge.</summary>
    [Flags]
    public enum McpScope
    {
        None = 0,
        Watch = 1 << 0,
        Play = 1 << 1,
        Edit = 1 << 2,
        Control = 1 << 3,
        All = Watch | Play | Edit | Control,
    }

    /// <summary>The permission each MCP tool call needs.</summary>
    public static class McpPermissions
    {
        public static readonly (McpScope Scope, string Name, string Title, string Description)[] All =
        {
            (McpScope.Watch, "watch", "Watch", "Read status, screenshots, logs, blocks, entities, and assets"),
            (McpScope.Play, "play", "Play", "Move, look, interact, select, inspect entities, and run commands"),
            (McpScope.Edit, "edit", "Edit", "Create/edit mod code, assets, world settings, and place blocks"),
            (McpScope.Control, "control", "Control", "Start/stop game, open mods, change preferences, package & ship"),
        };

        /// <summary>
        /// What a call needs: watching when it only looks, otherwise the tool's own permission. Both are in
        /// Commands.json. A tool that is not there needs the most.
        /// </summary>
        public static McpScope RequiredScope(string toolName, JsonObject args)
        {
            if (Commands.FindTool(toolName) is not { } tool) return McpScope.Control;
            if (Commands.OnlyLooks(tool, args)) return McpScope.Watch;
            var scope = ParseScopes(tool.Permission);
            return scope == McpScope.None ? McpScope.Control : scope;
        }

        public static bool IsAllowed(string toolName, JsonObject args, McpScope granted, out McpScope required)
        {
            required = RequiredScope(toolName, args);
            return (granted & required) == required;
        }

        public static McpScope ParseScopes(string scopeText)
        {
            if (string.IsNullOrWhiteSpace(scopeText)) return McpScope.None;
            var result = McpScope.None;
            foreach (var part in scopeText.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var norm = part.Trim().ToLowerInvariant();
                if (norm.StartsWith("vslive:", StringComparison.Ordinal)) norm = norm["vslive:".Length..];
                switch (norm)
                {
                    case "watch": result |= McpScope.Watch; break;
                    case "play": result |= McpScope.Play; break;
                    case "edit": result |= McpScope.Edit; break;
                    case "control": result |= McpScope.Control; break;
                    case "all": result |= McpScope.All; break;
                }
            }
            return result;
        }

        public static McpScope ParseScopes(IEnumerable<string> names)
        {
            var result = McpScope.None;
            if (names == null) return result;
            foreach (var name in names) result |= ParseScopes(name);
            return result;
        }

        public static string[] ToNames(McpScope scope) =>
            All.Where(entry => (scope & entry.Scope) == entry.Scope).Select(entry => entry.Name).ToArray();

        public static string ToScopeString(McpScope scope) => string.Join(" ", ToNames(scope));

        public static string TitleOf(McpScope scope) =>
            All.FirstOrDefault(entry => entry.Scope == scope).Title ?? scope.ToString();
    }

    /// <summary>JSON-RPC error carried out of MCP tool validation or transport.</summary>
    public sealed class RpcError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
