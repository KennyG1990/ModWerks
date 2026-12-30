using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace VsLive.Checks
{
    /// <summary>
    /// Every command, from Commands.json: the MCP tools, the game's API and the editor's API. The tool
    /// list, the permission checks, the options accepted and the help all come from here, so none of them can disagree.
    /// A command that is not in the table does not exist; scripts/commands.py makes sure each one has its handler.
    /// </summary>
    public static class Commands
    {
        public const string Game = "game", Editor = "editor";

        /// <summary>One option. Also: other names it answers to. Here: the tool uses it itself and no route takes it.</summary>
        public sealed record Option(string Name, string Type, string Help, string[] Also, bool Required, bool Here)
        {
            public IEnumerable<string> Names => Also.Prepend(Name);
        }

        public sealed class Tool
        {
            public string Name { get; init; }
            public string Does { get; init; }
            public string Permission { get; init; }
            public string[] Uses { get; init; }
            public IReadOnlyList<Option> Options { get; init; }
            public bool AnyOption { get; init; }
            internal JsonObject Watch { get; init; }
        }

        public sealed class Route
        {
            public string Api { get; init; }
            /// <summary>Method and path, such as "POST /compile": what the API's switch has a case for.</summary>
            public string Name { get; init; }
            public string Does { get; init; }
            public IReadOnlyList<Option> Options { get; init; }
            public bool AnyOption { get; init; }
            /// <summary>Changes nothing, even as a POST.</summary>
            public bool Reads { get; init; }
            /// <summary>It acts as the player, or sends something through the game's client: not before the player is in the world.</summary>
            public bool Player { get; init; }
            /// <summary>Only the user may do this, in the editor's window.</summary>
            public bool UserOnly { get; init; }
            /// <summary>Answers without the API's secret.</summary>
            public bool NoSecret { get; init; }
        }

        static readonly Lazy<Table> table = new(() => new Table());

        public static IReadOnlyList<Tool> Tools => table.Value.Tools;
        public static IReadOnlyList<Route> Routes => table.Value.Routes;

        public static Tool FindTool(string name) =>
            name != null && table.Value.ToolsByName.TryGetValue(name, out var tool) ? tool : null;

        /// <summary>The route for a request, or null. A trailing slash makes no difference.</summary>
        public static Route Find(string api, string method, string path)
        {
            path = path.TrimEnd('/');
            return table.Value.RoutesByName.GetValueOrDefault($"{api} {method} {(path.Length == 0 ? "/" : path)}");
        }

        /// <summary>Every route of an API with its options, for the answer to a request it does not know.</summary>
        public static string[] Help(string api) =>
            Routes.Where(r => r.Api == api).Select(r => r.Name + (r.Options.Count == 0 ? ""
                : r.Name.StartsWith("GET", StringComparison.Ordinal) ? "?" + string.Join("&", r.Options.Select(o => o.Name + "="))
                : " {" + string.Join(", ", r.Options.Select(o => o.Name)) + "}")).ToArray();

        /// <summary>Null when the route takes everything it was given; otherwise what it does not know and what it takes.</summary>
        public static string Refusal(Route route, JsonNode body, IEnumerable<string> query)
        {
            if (route.AnyOption) return null;
            // Names in an address ignore case, as they always have. Names in a body do not.
            var unknown = query.Where(k => !Takes(route.Options, k, StringComparison.OrdinalIgnoreCase)).ToList();
            if (body is JsonObject given)
                unknown.AddRange(given.Select(o => o.Key).Where(k => !Takes(route.Options, k, StringComparison.Ordinal)));
            return Refusal(route.Name, route.Options, unknown);
        }

        /// <summary>The same for a tool.</summary>
        public static string Refusal(Tool tool, JsonObject args) =>
            tool.AnyOption || args == null ? null
                : Refusal(tool.Name, tool.Options, args.Select(a => a.Key).Where(k => !Takes(tool.Options, k, StringComparison.Ordinal)).ToList());

        static bool Takes(IReadOnlyList<Option> options, string name, StringComparison how) =>
            options.Any(o => o.Names.Any(n => n.Equals(name, how)));

        static string Refusal(string command, IReadOnlyList<Option> options, List<string> unknown) =>
            unknown.Count == 0 ? null
                : $"{command} does not take {string.Join(", ", unknown.Select(u => $"'{u}'"))}. " +
                  (options.Count == 0 ? "It takes no options." : $"It takes: {string.Join(", ", options.Select(o => o.Name))}.");

        /// <summary>
        /// What a tool passes on to a route: the options it was given that the route takes. The others are for the tool
        /// itself, or for another route of it. The tool has already refused any that nobody takes.
        /// </summary>
        public static JsonObject Forward(Route route, JsonObject args) =>
            new(args.Where(a => Takes(route.Options, a.Key, StringComparison.Ordinal)).Select(a => KeyValuePair.Create(a.Key, a.Value?.DeepClone())));

        /// <summary>
        /// Whether this call only looks. The tool asks this to choose between reading and changing, and the permission
        /// check asks it to choose the permission, so a call that changes something never passes as watching.
        /// </summary>
        public static bool OnlyLooks(Tool tool, JsonObject args)
        {
            if (tool.Permission == "watch") return true;
            if (tool.Watch is not { } rule) return false;
            // By its first name only: a call that gives both names could mean either.
            if (rule["if"] is JsonNode flag)
                return args?[(string)flag] is JsonValue on && on.TryGetValue(out bool yes) && yes;
            if (rule["action"] is JsonNode look && args?["action"] is JsonNode action)
                return action is JsonValue v && v.TryGetValue(out string s) && string.Equals(s?.Trim(), (string)look, StringComparison.OrdinalIgnoreCase);
            if (args == null || rule["without"] is not JsonNode without) return true;
            if (without is JsonArray names)
                return !tool.Options.Where(o => names.Any(n => (string)n == o.Name)).SelectMany(o => o.Names).Any(n => args[n] != null);
            // "any": every option but the action and the exceptions makes it a change.
            var except = (rule["except"] as JsonArray ?? new()).Select(n => (string)n).Append("action").ToList();
            var free = tool.Options.Where(o => except.Contains(o.Name)).SelectMany(o => o.Names).ToHashSet();
            return args.All(a => free.Contains(a.Key));
        }

        /// <summary>The tools as MCP's tools/list gives them.</summary>
        public static JsonArray ToolList() => new(Tools.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Does,
            ["inputSchema"] = Schema(t),
        }).ToArray());

        static JsonObject Schema(Tool tool)
        {
            var properties = new JsonObject();
            foreach (var o in tool.Options)
            {
                var p = new JsonObject();
                if (o.Type.Contains('|'))
                    p["type"] = new JsonArray(o.Type.Split('|').Select(t => (JsonNode)t).ToArray());
                else
                    p["type"] = o.Type == "object-array" ? "array" : o.Type;
                if (o.Type == "array") p["items"] = new JsonObject { ["type"] = "string" };
                else if (o.Type == "object-array") p["items"] = new JsonObject { ["type"] = "object" };
                if (o.Help != null) p["description"] = o.Help;
                properties[o.Name] = p;
            }
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
            var required = tool.Options.Where(o => o.Required).Select(o => (JsonNode)o.Name).ToArray();
            if (required.Length > 0) schema["required"] = new JsonArray(required);
            return schema;
        }

        sealed class Table
        {
            public readonly List<Tool> Tools = new();
            public readonly List<Route> Routes = new();
            public readonly Dictionary<string, Tool> ToolsByName = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, Route> RoutesByName = new(StringComparer.Ordinal);

            public Table()
            {
                using var file = typeof(Commands).Assembly.GetManifestResourceStream("Commands.json")
                    ?? throw new InvalidOperationException("Commands.json is missing from " + typeof(Commands).Assembly.GetName().Name);
                var root = JsonNode.Parse(file).AsObject();
                foreach (var (name, t) in root["tools"].AsObject())
                {
                    var tool = new Tool
                    {
                        Name = name, Does = (string)t["does"], Permission = (string)t["permission"], Watch = t["watch"] as JsonObject,
                        Uses = Texts(t["uses"]), Options = Options(t["options"]), AnyOption = t["anyOption"] != null,
                    };
                    Tools.Add(tool);
                    ToolsByName.Add(name, tool);
                }
                foreach (var api in new[] { Game, Editor })
                    foreach (var (name, r) in root[api].AsObject())
                    {
                        var options = Options(r["options"]);
                        if ((string)r["optionsOf"] is string other)   // passed on whole to a route of the game
                            options.AddRange(Options(root[Game][other[(Game.Length + 1)..]]["options"]));
                        var route = new Route
                        {
                            Api = api, Name = name, Does = (string)r["does"], Options = options, AnyOption = r["anyOption"] != null,
                            Reads = Is(r["reads"]) || name.StartsWith("GET", StringComparison.Ordinal), Player = Is(r["player"]), UserOnly = Is(r["userOnly"]), NoSecret = Is(r["noSecret"]),
                        };
                        Routes.Add(route);
                        foreach (var at in Texts(r["also"]).Prepend(name)) RoutesByName.Add($"{api} {at}", route);
                    }
            }

            static bool Is(JsonNode n) => n is JsonValue v && v.TryGetValue(out bool b) && b;
            static string[] Texts(JsonNode n) => (n as JsonArray)?.Select(x => (string)x).ToArray() ?? Array.Empty<string>();
            static List<Option> Options(JsonNode n) => (n as JsonObject)?.Select(o =>
                new Option(o.Key, (string)o.Value["type"], (string)o.Value["help"], Texts(o.Value["also"]), Is(o.Value["required"]), Is(o.Value["here"]))).ToList() ?? new();
        }
    }
}
