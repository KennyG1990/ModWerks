using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    internal sealed record CodeTemplateInfo(
        string Id,
        string Label,
        string BaseType,
        string Summary,
        bool SupportsAutoRegister,
        string RegistrationKind,
        string DefaultClassSuffix);

    internal sealed record CreatedCodeResult(
        string RelPath,
        string FullPath,
        string TemplateId,
        string ClassName,
        string Namespace,
        string RegisteredCode,
        bool AutoRegistered,
        bool ModInfoUpdated,
        List<string> Findings);

    internal sealed record ParsedCodeSummary(
        string Namespace,
        string[] DeclaredTypes,
        string[] ModSystems,
        bool HasHarmonyPatches);

    /// <summary>
    /// Scaffolds VS 1.22.7 C# mod classes across all 13 modding surfaces, upgrades content mods to code mods
    /// cleanly while preserving JSON comments, and summarizes C# declarations for the Inspector.
    /// </summary>
    internal static class CodeTemplateService
    {
        static readonly Regex IdentifierRx = new(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.Compiled);
        static readonly Regex SlugRx = new(@"\A[A-Za-z0-9][A-Za-z0-9_-]*\z", RegexOptions.Compiled);
        static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };
        static readonly HashSet<string> ReservedFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            ".vscode", ".vs", ".idea", ".git", "bin", "obj", "assets"
        };
        static readonly Regex NamespaceDeclRx = new(@"\bnamespace\s+(?<ns>[A-Za-z_][A-Za-z0-9_.]*)", RegexOptions.Compiled);
        static readonly Regex TypeDeclRx = new(@"\b(?:public|internal|private|protected)?\s*(?:sealed|abstract|static|partial)?\s*(?:class|struct|record|enum|interface)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*:\s*(?<base>[A-Za-z_][A-Za-z0-9_.]*))?", RegexOptions.Compiled);

        static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
            "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this",
            "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
            "using", "virtual", "void", "volatile", "while"
        };

        public static readonly IReadOnlyList<CodeTemplateInfo> Templates = new CodeTemplateInfo[]
        {
            new("modsystem", "ModSystem Entry", "ModSystem", "Lifecycle entry point (StartPre, Start, StartServerSide, StartClientSide, Dispose).", false, "none", "ModSystem"),
            new("block", "Custom Block", "Block", "Interactive block subclass registered via RegisterBlockClass.", true, "blockClass", "Block"),
            new("blockentity", "BlockEntity State", "BlockEntity", "Persistent block entity state synced via ToTreeAttributes/FromTreeAttributes.", true, "blockEntityClass", "BlockEntity"),
            new("blockbehavior", "BlockBehavior", "BlockBehavior", "Reusable block interaction/drop behavior registered via RegisterBlockBehaviorClass.", true, "blockBehaviorClass", "BlockBehavior"),
            new("item", "Custom Item", "Item", "Interactive held item subclass registered via RegisterItemClass.", true, "itemClass", "Item"),
            new("collectiblebehavior", "CollectibleBehavior", "CollectibleBehavior", "Held item tooltip/use behavior registered via RegisterCollectibleBehaviorClass.", true, "collectibleBehaviorClass", "CollectibleBehavior"),
            new("entitybehavior", "EntityBehavior", "EntityBehavior", "Entity tick and WatchedAttributes behavior registered via RegisterEntityBehaviorClass.", true, "entityBehaviorClass", "EntityBehavior"),
            new("aitask", "AI Task (AiTaskBase)", "AiTaskBase", "Server creature AI task registered with AiTaskRegistry.Register<T>.", true, "aiTask", "AiTask"),
            new("command", "Chat Command", "ModSystem", "Server chat command tree via ICoreServerAPI.ChatCommands.Create.", false, "command", "CommandSystem"),
            new("config", "Config & Hotkey", "ModSystem", "JSON mod config persistence (LoadModConfig/StoreModConfig) plus client hotkey.", false, "config", "ConfigSystem"),
            new("network", "Network Channel", "ModSystem", "Client/server ProtoContract packet channel via api.Network.RegisterChannel.", false, "network", "NetworkSystem"),
            new("dialog", "Client GUI Dialog", "GuiDialog", "Composeable client UI dialog toggled by hotkey via SingleComposer.", false, "dialog", "Dialog"),
            new("harmony", "Harmony Patch", "ModSystem", "Runtime Harmony prefix/postfix patch with automatic UnpatchAll in Dispose.", false, "harmony", "HarmonySystem"),
        };

        public static CodeTemplateInfo FindTemplate(string id)
        {
            var norm = NormalizeTemplateId(id);
            return Templates.FirstOrDefault(t => string.Equals(t.Id, norm, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unsupported C# template '{id}'. Choose: {string.Join(", ", Templates.Select(t => t.Id))}.");
        }

        public static string NormalizeTemplateId(string raw) => (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "mod" or "system" or "mod_system" => "modsystem",
            "blockclass" => "block",
            "block_entity" or "blockentityclass" or "be" => "blockentity",
            "block_behavior" or "blockbehaviorclass" => "blockbehavior",
            "itemclass" => "item",
            "collectible" or "itembehavior" or "collectible_behavior" => "collectiblebehavior",
            "entity" or "entity_behavior" => "entitybehavior",
            "ai" or "ai_task" => "aitask",
            "cmd" or "chatcommand" => "command",
            "cfg" or "hotkey" => "config",
            "net" or "packet" or "networking" => "network",
            "gui" or "hud" or "guidialog" => "dialog",
            "patch" or "harmonypatch" => "harmony",
            var other => other
        };

        public static string ToPascalIdentifier(string raw, string fallback = "Custom")
        {
            var parts = Regex.Split((raw ?? "").Trim(), @"[^A-Za-z0-9]+")
                .Where(s => s.Length > 0)
                .Select(s => char.ToUpperInvariant(s[0]) + (s.Length > 1 ? s[1..] : ""))
                .ToList();
            var joined = parts.Count > 0 ? string.Concat(parts) : fallback;
            if (!char.IsLetter(joined[0]) && joined[0] != '_')
                joined = "_" + joined;
            return CSharpKeywords.Contains(joined) ? joined + "Mod" : joined;
        }

        public static void ValidateClassName(string className)
        {
            if (string.IsNullOrWhiteSpace(className) || !IdentifierRx.IsMatch(className) ||
                CSharpKeywords.Contains(className) || WindowsReservedNames.Contains(className))
                throw new ArgumentException($"Invalid C# class name '{className}'. Use a valid non-reserved C# identifier (letters, digits, underscores, starting with a letter or underscore).");
        }

        public static void ValidateNamespace(string ns)
        {
            if (string.IsNullOrWhiteSpace(ns))
                throw new ArgumentException("Namespace cannot be empty.");
            foreach (var seg in ns.Split('.'))
            {
                if (!IdentifierRx.IsMatch(seg) || CSharpKeywords.Contains(seg))
                    throw new ArgumentException($"Invalid C# namespace segment '{seg}' in '{ns}'.");
            }
        }

        public static ParsedCodeSummary SummarizeCSharp(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return new ParsedCodeSummary("", Array.Empty<string>(), Array.Empty<string>(), false);

            var nsMatch = NamespaceDeclRx.Match(source);
            var ns = nsMatch.Success ? nsMatch.Groups["ns"].Value : "";
            var types = new List<string>();
            var modSystems = new List<string>();
            foreach (Match m in TypeDeclRx.Matches(source))
            {
                var name = m.Groups["name"].Value;
                var baseName = m.Groups["base"].Value;
                if (!types.Contains(name, StringComparer.Ordinal))
                    types.Add(name);
                if (string.Equals(baseName, "ModSystem", StringComparison.Ordinal) &&
                    !modSystems.Contains(name, StringComparer.Ordinal))
                    modSystems.Add(name);
            }
            bool hasHarmony = source.Contains("HarmonyLib", StringComparison.Ordinal) ||
                              source.Contains("[HarmonyPatch", StringComparison.Ordinal);
            return new ParsedCodeSummary(ns, types.ToArray(), modSystems.ToArray(), hasHarmony);
        }

        public static CreatedCodeResult CreateCodeFile(
            string modDir,
            string templateId,
            string className,
            string registrationCode,
            string ns,
            string folder,
            bool autoRegister,
            bool overwrite,
            string gameDir,
            IEnumerable<string> extraReferences = null)
        {
            var project = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("Open a valid mod with modinfo.json before creating C# files.");
            var tpl = FindTemplate(templateId);

            string modId = string.IsNullOrWhiteSpace(project.ModId) ? "mymod" : project.ModId.Trim().ToLowerInvariant();
            string modNs = !string.IsNullOrWhiteSpace(ns) ? ns.Trim() : ToPascalIdentifier(project.Name, ToPascalIdentifier(modId, "ModCode"));
            ValidateNamespace(modNs);

            string cls = !string.IsNullOrWhiteSpace(className) ? className.Trim() : BuildDefaultClassName(tpl, modNs, registrationCode);
            ValidateClassName(cls);

            string slug;
            if (string.IsNullOrWhiteSpace(registrationCode))
            {
                slug = Regex.Replace(cls, "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant();
            }
            else
            {
                var trimmedCode = registrationCode.Trim();
                if (!SlugRx.IsMatch(trimmedCode))
                    throw new ArgumentException($"Invalid registration code '{registrationCode}'. Use letters, digits, '-' or '_'.");
                slug = trimmedCode.ToLowerInvariant();
            }
            if (string.IsNullOrEmpty(slug)) slug = "custom";
            string fullRegCode = $"{modId}:{slug}";
            string classRegName = $"{modNs}.{cls}";

            string relDir = "";
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var segments = folder.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                foreach (var seg in segments)
                {
                    if (seg == "." || seg == ".." || ReservedFolders.Contains(seg))
                        throw new ArgumentException($"Invalid or reserved relative folder '{folder}'.");
                }
                relDir = string.Join('/', segments) + "/";
            }
            string relPath = $"{relDir}{cls}.cs";
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!overwrite && File.Exists(fullPath))
                throw new InvalidOperationException($"C# file already exists: {AssetModel.ForwardRel(modDir, fullPath)}");

            string code = RenderTemplate(tpl.Id, modId, modNs, cls, slug, fullRegCode, classRegName, autoRegister);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            AssetUndoHistory.WriteAtomic(fullPath, new UTF8Encoding(false).GetBytes(code));

            bool upgradedModInfo = UpgradeModInfoToCodeIfNeeded(modDir);
            ModProjectGenerator.EnsureProjectFile(modDir, gameDir, extraReferences);

            var findings = Checks.ModDoctor.Check(modDir).Select(f => f.ToString()).ToList();
            return new CreatedCodeResult(
                AssetModel.ForwardRel(modDir, fullPath),
                fullPath,
                tpl.Id,
                cls,
                modNs,
                tpl.SupportsAutoRegister ? (tpl.Id == "aitask" ? slug : classRegName) : slug,
                tpl.SupportsAutoRegister && autoRegister,
                upgradedModInfo,
                findings);
        }

        static string BuildDefaultClassName(CodeTemplateInfo tpl, string modNs, string registrationCode)
        {
            var basePart = !string.IsNullOrWhiteSpace(registrationCode)
                ? ToPascalIdentifier(registrationCode, "Custom")
                : modNs;
            if (tpl.Id == "aitask")
                return basePart.StartsWith("AiTask", StringComparison.OrdinalIgnoreCase) ? basePart : "AiTask" + basePart;
            return basePart.EndsWith(tpl.DefaultClassSuffix, StringComparison.OrdinalIgnoreCase)
                ? basePart
                : basePart + tpl.DefaultClassSuffix;
        }

        internal static bool UpgradeModInfoToCodeIfNeeded(string modDir)
        {
            var infoPath = Path.Combine(modDir, "modinfo.json");
            if (!File.Exists(infoPath)) return false;
            var oldBytes = File.ReadAllBytes(infoPath);
            var raw = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            if (JToken.Parse(raw, AssetModel.RelaxedJson) is not JObject obj) return false;
            var curType = ((string)AssetModel.GetIgnoreCase(obj, "type"))?.Trim();
            if (string.Equals(curType, "code", StringComparison.OrdinalIgnoreCase))
                return false;

            var updated = CommentPreservingJson.ApplyUpdates(raw, new[]
            {
                new KeyValuePair<string, JToken>("type", new JValue("code"))
            });
            AssetUndoHistory.WriteAtomic(infoPath, new UTF8Encoding(false).GetBytes(updated));
            return true;
        }

        static string RenderTemplate(
            string id,
            string modId,
            string ns,
            string cls,
            string slug,
            string fullRegCode,
            string classRegName,
            bool autoRegister)
        {
            return id switch
            {
                "modsystem" => RenderModSystem(modId, ns, cls),
                "block" => RenderBlock(ns, cls, classRegName, autoRegister),
                "blockentity" => RenderBlockEntity(ns, cls, classRegName, autoRegister),
                "blockbehavior" => RenderBlockBehavior(ns, cls, classRegName, autoRegister),
                "item" => RenderItem(ns, cls, classRegName, autoRegister),
                "collectiblebehavior" => RenderCollectibleBehavior(ns, cls, classRegName, autoRegister),
                "entitybehavior" => RenderEntityBehavior(modId, ns, cls, $"{modId}-{slug}", autoRegister),
                "aitask" => RenderAiTask(ns, cls, $"{modId}-{slug}", autoRegister),
                "command" => RenderCommand(modId, ns, cls, slug),
                "config" => RenderConfig(modId, ns, cls, slug),
                "network" => RenderNetwork(modId, ns, cls, slug),
                "dialog" => RenderDialog(modId, ns, cls, slug),
                "harmony" => RenderHarmony(modId, ns, cls),
                _ => throw new ArgumentException($"Unsupported template '{id}'.")
            };
        }

        static string RenderModSystem(string modId, string ns, string cls) =>
$@"using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace {ns}
{{
    public class {cls} : ModSystem
    {{
        public override void Start(ICoreAPI api)
        {{
            api.Logger.Notification(""[{modId}] {cls} loaded on {{0}}"", api.Side);
        }}

        public override void StartServerSide(ICoreServerAPI api)
        {{
        }}

        public override void StartClientSide(ICoreClientAPI api)
        {{
        }}

        public override void Dispose()
        {{
            base.Dispose();
        }}
    }}
}}
";

        static string RenderBlock(string ns, string cls, string regName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace {ns}
{{
    public class {cls} : Block
    {{
        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
        {{
            if (world.Side == EnumAppSide.Server && byPlayer is IServerPlayer sp)
                sp.SendMessage(GlobalConstants.GeneralChatGroup, ""Interacted with {cls}."", EnumChatType.Notification);
            return true;
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterBlockClass(""{regName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderBlockEntity(string ns, string cls, string regName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace {ns}
{{
    public class {cls} : BlockEntity
    {{
        public int InteractionCount {{ get; private set; }}

        public void RecordInteraction()
        {{
            InteractionCount++;
            MarkDirty();
        }}

        public override void ToTreeAttributes(ITreeAttribute tree)
        {{
            base.ToTreeAttributes(tree);
            tree.SetInt(""interactionCount"", InteractionCount);
        }}

        public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldForResolving)
        {{
            base.FromTreeAttributes(tree, worldForResolving);
            InteractionCount = tree.GetInt(""interactionCount"", 0);
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterBlockEntityClass(""{regName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderBlockBehavior(string ns, string cls, string regName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace {ns}
{{
    public class {cls} : BlockBehavior
    {{
        string tag = ""active"";

        public {cls}(Block block) : base(block) {{ }}

        public override void Initialize(JsonObject properties)
        {{
            base.Initialize(properties);
            tag = properties?[""tag""]?.AsString(""active"") ?? ""active"";
        }}

        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref EnumHandling handling)
        {{
            if (blockSel?.Position == null) return false;
            handling = EnumHandling.Handled;
            return true;
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterBlockBehaviorClass(""{regName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderItem(string ns, string cls, string regName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace {ns}
{{
    public class {cls} : Item
    {{
        public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handHandling)
        {{
            if (!firstEvent || slot?.Itemstack == null)
            {{
                base.OnHeldInteractStart(slot, byEntity, blockSel, entitySel, firstEvent, ref handHandling);
                return;
            }}
            handHandling = EnumHandHandling.PreventDefault;
            if (byEntity?.World?.Side == EnumAppSide.Server && byEntity is EntityPlayer ep && ep.Player is IServerPlayer sp)
                sp.SendMessage(GlobalConstants.GeneralChatGroup, ""Used {cls}."", EnumChatType.Notification);
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterItemClass(""{regName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderCollectibleBehavior(string ns, string cls, string regName, bool autoRegister) =>
$@"using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace {ns}
{{
    public class {cls} : CollectibleBehavior
    {{
        string note = ""Enhanced"";

        public {cls}(CollectibleObject collObj) : base(collObj) {{ }}

        public override void Initialize(JsonObject properties)
        {{
            base.Initialize(properties);
            note = properties?[""note""]?.AsString(""Enhanced"") ?? ""Enhanced"";
        }}

        public override void GetHeldItemInfo(ItemSlot inSlot, StringBuilder dsc, IWorldAccessor world, bool withDebugInfo)
        {{
            base.GetHeldItemInfo(inSlot, dsc, world, withDebugInfo);
            dsc.AppendLine($""Trait: {{note}}"");
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterCollectibleBehaviorClass(""{regName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderEntityBehavior(string modId, string ns, string cls, string propName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;

namespace {ns}
{{
    public class {cls} : EntityBehavior
    {{
        float elapsed;

        public {cls}(Entity entity) : base(entity) {{ }}

        public override string PropertyName() => ""{propName}"";

        public override void Initialize(EntityProperties properties, JsonObject attributes)
        {{
            base.Initialize(properties, attributes);
        }}

        public override void OnGameTick(float deltaTime)
        {{
            base.OnGameTick(deltaTime);
            if (entity.Api?.Side != EnumAppSide.Server) return;
            elapsed += deltaTime;
            if (elapsed < 1.0f) return;
            elapsed = 0f;
            entity.WatchedAttributes.SetInt(""{modId}:ticks"", entity.WatchedAttributes.GetInt(""{modId}:ticks"", 0) + 1);
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api) => api.RegisterEntityBehaviorClass(""{propName}"", typeof({cls}));
    }}" : "")}
}}
";

        static string RenderAiTask(string ns, string cls, string regName, bool autoRegister) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace {ns}
{{
    public class {cls} : AiTaskBase
    {{
        float moveSpeed = 0.02f;

        public {cls}(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
            : base(entity, taskConfig, aiConfig)
        {{
            moveSpeed = taskConfig?[""movespeed""]?.AsFloat(0.02f) ?? 0.02f;
        }}

        public override bool ShouldExecute()
        {{
            return !IsOnCooldown() && PreconditionsSatisfied() && moveSpeed > 0f && false;
        }}
    }}
{(autoRegister ? $@"
    public class {cls}Registrar : ModSystem
    {{
        public override void Start(ICoreAPI api)
        {{
            if (api.Side == EnumAppSide.Server)
                AiTaskRegistry.Register<{cls}>(""{regName}"");
        }}
    }}" : "")}
}}
";

        static string RenderCommand(string modId, string ns, string cls, string cmdName) =>
$@"using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace {ns}
{{
    public class {cls} : ModSystem
    {{
        static string BuildReply() => ""[{modId}] {cmdName} command active v1"";

        public override void StartServerSide(ICoreServerAPI api)
        {{
            api.ChatCommands.Create(""{cmdName}"")
                .WithDescription(""Run {cls} status check."")
                .RequiresPrivilege(Privilege.chat)
                .HandleWith(_ => TextCommandResult.Success(BuildReply()));
        }}
    }}
}}
";

        static string RenderConfig(string modId, string ns, string cls, string slug) =>
$@"using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace {ns}
{{
    public enum {cls}Mode
    {{
        Balanced = 1,
        Fast = 2
    }}

    public class {cls}Data
    {{
        public {cls}Mode Mode {{ get; set; }} = {cls}Mode.Balanced;
        public int Count {{ get; set; }} = 1;
    }}

    public class {cls} : ModSystem
    {{
        const string ConfigFile = ""{modId}-{slug}.json"";
        {cls}Data data;

        public override void StartServerSide(ICoreServerAPI api)
        {{
            data = api.LoadModConfig<{cls}Data>(ConfigFile);
            if (data == null)
            {{
                data = new {cls}Data();
                api.StoreModConfig(data, ConfigFile);
            }}
        }}

        public override void StartClientSide(ICoreClientAPI api)
        {{
            api.Input.RegisterHotKey(""{modId}-{slug}-toggle"", ""{cls}: Trigger"", GlKeys.F8, HotkeyType.GUIOrOtherControls, ctrlPressed: true, altPressed: true);
            api.Input.SetHotKeyHandler(""{modId}-{slug}-toggle"", _ => true);
        }}
    }}
}}
";

        static string RenderNetwork(string modId, string ns, string cls, string slug) =>
$@"using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace {ns}
{{
    [ProtoContract]
    public class {cls}Packet
    {{
        [ProtoMember(1)] public string Payload {{ get; set; }} = ""ping"";
    }}

    public class {cls} : ModSystem
    {{
        const string ChannelName = ""{modId}:{slug}"";

        public override void Start(ICoreAPI api)
        {{
            api.Network.RegisterChannel(ChannelName).RegisterMessageType<{cls}Packet>();
        }}

        public override void StartServerSide(ICoreServerAPI api)
        {{
            api.Network.GetChannel(ChannelName).SetMessageHandler<{cls}Packet>((player, msg) =>
            {{
                api.Logger.Notification(""[{modId}] Received {{0}} from {{1}}"", msg.Payload, player?.PlayerName ?? ""unknown"");
            }});
        }}
    }}
}}
";

        static string RenderDialog(string modId, string ns, string cls, string slug) =>
$@"using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace {ns}
{{
    public sealed class {cls} : GuiDialog
    {{
        public const string HotkeyCode = ""{modId}-{slug}-dialog"";

        public override string ToggleKeyCombinationCode => HotkeyCode;

        public {cls}(ICoreClientAPI capi) : base(capi) {{ }}

        public override void OnBlockTexturesLoaded() {{ }}

        public override void OnGuiOpened()
        {{
            var dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            var bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bgBounds.BothSizing = ElementSizing.FitToChildren;
            var textBounds = ElementBounds.Fixed(0, 42, 280, 32);
            var closeBounds = ElementBounds.Fixed(190, 86, 90, 30);

            ClearComposers();
            SingleComposer = capi.Gui.CreateCompo(HotkeyCode, dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar(""{cls}"", () => TryClose())
                .BeginChildElements(bgBounds)
                .AddStaticText(""{cls} status ready."", CairoFont.WhiteSmallText(), textBounds)
                .AddSmallButton(""Close"", () => TryClose(), closeBounds)
                .EndChildElements()
                .Compose();
            base.OnGuiOpened();
        }}
    }}

    public class {cls}HostSystem : ModSystem
    {{
        {cls} dialog;

        public override void StartClientSide(ICoreClientAPI api)
        {{
            dialog = new {cls}(api);
            api.Input.RegisterHotKey({cls}.HotkeyCode, ""Open {cls}"", GlKeys.F9, HotkeyType.GUIOrOtherControls, ctrlPressed: true, altPressed: true);
            api.Input.SetHotKeyHandler({cls}.HotkeyCode, _ => {{ if (dialog.IsOpened()) dialog.TryClose(); else dialog.TryOpen(); return true; }});
        }}

        public override void Dispose()
        {{
            dialog?.TryClose();
            dialog?.Dispose();
            dialog = null;
            base.Dispose();
        }}
    }}
}}
";

        static string RenderHarmony(string modId, string ns, string cls) =>
$@"using HarmonyLib;
using Vintagestory.API.Common;

namespace {ns}
{{
    public class {cls} : ModSystem
    {{
        const string HarmonyId = ""{modId}.{cls.ToLowerInvariant()}"";
        Harmony harmony;

        public override void Start(ICoreAPI api)
        {{
            if (!Harmony.HasAnyPatches(HarmonyId))
            {{
                harmony = new Harmony(HarmonyId);
                harmony.PatchAll(typeof({cls}).Assembly);
            }}
        }}

        public override void Dispose()
        {{
            harmony?.UnpatchAll(HarmonyId);
            harmony = null;
            base.Dispose();
        }}
    }}

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.GetHeldItemName))]
    public static class {cls}Patch
    {{
        public static void Postfix(ItemStack itemStack, ref string __result)
        {{
            if (itemStack?.TempAttributes?.GetBool(""{modId}HarmonyProbe"") == true)
                __result += "" ({cls})"";
        }}
    }}
}}
";
    }
}
