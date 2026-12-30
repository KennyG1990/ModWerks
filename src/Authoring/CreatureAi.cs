using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsLive.Checks;
using SysJsonNode = System.Text.Json.Nodes.JsonNode;

namespace VsLive.Authoring
{
    internal sealed record CreatureAiTaskEntry(
        int Index,
        string Code,
        double? Priority,
        double? MoveSpeed,
        string Animation,
        double? SeekingRange,
        double? Damage,
        double? WanderChance,
        string[] EntityCodes,
        string Summary,
        string RawJson);

    internal sealed record CreatureAiState(
        string Path,
        string CreatureCode,
        bool HasTaskAiBehavior,
        int BehaviorIndex,
        CreatureAiTaskEntry[] Tasks,
        string[] AvailableTaskTypes);

    /// <summary>
    /// Parses, validates, and mutates creature AI task lists while preserving comments and untouched properties.
    /// </summary>
    internal static class CreatureAiService
    {
        public static readonly string[] BuiltInTaskTypes =
        {
            "wander",
            "idle",
            "lookaround",
            "fleeentity",
            "seekentity",
            "meleeattack",
            "getoutofwater",
            "stayclosetoentity",
            "seekfoodandeat",
            "sleep"
        };

        public static JObject CreateTaskTemplate(string rawCode)
        {
            var code = (rawCode ?? "").Trim();
            if (string.IsNullOrEmpty(code))
                throw new ArgumentException("AI task code is required.");

            return code.ToLowerInvariant() switch
            {
                "wander" => new JObject
                {
                    ["code"] = "wander",
                    ["priority"] = 1.0,
                    ["movespeed"] = 0.012,
                    ["wanderChance"] = 0.02,
                    ["maxHeight"] = 7
                },
                "idle" => new JObject
                {
                    ["code"] = "idle",
                    ["priority"] = 1.2,
                    ["minduration"] = 2500,
                    ["maxduration"] = 5000,
                    ["mincooldown"] = 5000,
                    ["maxcooldown"] = 15000,
                    ["animation"] = "Idle"
                },
                "lookaround" => new JObject
                {
                    ["code"] = "lookaround",
                    ["priority"] = 0.5
                },
                "fleeentity" => new JObject
                {
                    ["code"] = "fleeentity",
                    ["priority"] = 1.8,
                    ["movespeed"] = 0.032,
                    ["seekingRange"] = 10,
                    ["entityCodes"] = new JArray("player")
                },
                "seekentity" => new JObject
                {
                    ["code"] = "seekentity",
                    ["priority"] = 1.5,
                    ["movespeed"] = 0.025,
                    ["seekingRange"] = 14,
                    ["entityCodes"] = new JArray("player")
                },
                "meleeattack" => new JObject
                {
                    ["code"] = "meleeattack",
                    ["priority"] = 2.0,
                    ["damage"] = 3.0,
                    ["damageTier"] = 1,
                    ["minDist"] = 1.5,
                    ["minVerDist"] = 1.0,
                    ["mincooldown"] = 1500,
                    ["maxcooldown"] = 2500,
                    ["entityCodes"] = new JArray("player")
                },
                "getoutofwater" => new JObject
                {
                    ["code"] = "getoutofwater",
                    ["priority"] = 1.4,
                    ["movespeed"] = 0.018
                },
                "stayclosetoentity" => new JObject
                {
                    ["code"] = "stayclosetoentity",
                    ["priority"] = 1.3,
                    ["movespeed"] = 0.02,
                    ["maxDistance"] = 12,
                    ["entityCodes"] = new JArray("player")
                },
                "seekfoodandeat" => new JObject
                {
                    ["code"] = "seekfoodandeat",
                    ["priority"] = 1.35,
                    ["movespeed"] = 0.016,
                    ["eatSound"] = "game:player/eat",
                    ["eatTime"] = 2.0
                },
                "sleep" => new JObject
                {
                    ["code"] = "sleep",
                    ["priority"] = 1.1,
                    ["duringDayTimeFrames"] = new JArray(
                        new JObject { ["fromHour"] = 22, ["toHour"] = 24 },
                        new JObject { ["fromHour"] = 0, ["toHour"] = 5 })
                },
                _ => new JObject
                {
                    ["code"] = code,
                    ["priority"] = 1.0
                }
            };
        }

        public static string[] MergeAvailableTaskTypes(EngineSchemaSnapshot schema)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var code in BuiltInTaskTypes)
                if (seen.Add(code)) list.Add(code);
            if (schema?.AiTasks != null)
                foreach (var code in schema.AiTasks)
                    if (!string.IsNullOrWhiteSpace(code) && seen.Add(code.Trim()))
                        list.Add(code.Trim());
            return list.ToArray();
        }

        public static CreatureAiState Load(string modDir, string relPath, EngineSchemaSnapshot schema = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Creature asset not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            var rawText = CommentPreservingJson.StripUtf8Bom(File.ReadAllText(fullPath, Encoding.UTF8));
            var root = JToken.Parse(rawText, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException($"Creature asset '{normRel}' must be a JSON object.");

            string creatureCode = (string)AssetModel.GetIgnoreCase(root, "code") ?? Path.GetFileNameWithoutExtension(normRel);
            if (!creatureCode.Contains(':'))
                creatureCode = $"{info.ModId}:{creatureCode}";

            var (behIndex, tasksArr) = FindTaskAiBehavior(root);
            var entries = ParseTaskEntries(tasksArr);
            return new CreatureAiState(normRel, creatureCode, behIndex >= 0, behIndex, entries, MergeAvailableTaskTypes(schema));
        }

        public static CreatureAiState Mutate(
            string modDir,
            string relPath,
            string action,
            int? index,
            int? toIndex,
            string taskCode,
            JObject taskProps,
            AssetUndoHistory history,
            EngineSchemaSnapshot schema = null)
        {
            var info = AssetModel.ReadProjectInfo(modDir)
                ?? throw new InvalidOperationException("modinfo.json was not found in the active mod.");
            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Creature asset not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            if (!string.Equals(AssetModel.ClassifyAsset(normRel), "creature", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset '{normRel}' is not a creature entity definition.");

            var oldBytes = File.ReadAllBytes(fullPath);
            var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            var root = JToken.Parse(oldText, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException($"Creature asset '{normRel}' must be a JSON object.");

            var normAction = (action ?? "").Trim().ToLowerInvariant();
            var serverObj = AssetModel.GetIgnoreCase(root, "server") as JObject;
            var behaviorsArr = (serverObj != null ? AssetModel.GetIgnoreCase(serverObj, "behaviors") as JArray : null);
            var (behIdx, existingTasks) = FindTaskAiBehavior(root);

            if (normAction == "reorder")
            {
                if (!index.HasValue || index.Value < 0 || existingTasks == null || index.Value >= existingTasks.Count ||
                    !toIndex.HasValue || toIndex.Value < 0 || toIndex.Value >= existingTasks.Count)
                    throw new ArgumentException($"Invalid reorder indices ({index} -> {toIndex}) for {existingTasks?.Count ?? 0} AI task(s).");
                if (index.Value == toIndex.Value)
                    return Load(modDir, normRel, schema);
            }

            if (normAction == "update" && behIdx >= 0)
            {
                if (existingTasks == null || !index.HasValue || index.Value < 0 || index.Value >= existingTasks.Count)
                    throw new ArgumentException($"AI task index {index?.ToString() ?? "null"} is out of range (0..{Math.Max(0, (existingTasks?.Count ?? 0) - 1)}).");
                if (existingTasks[index.Value] is not JObject targetObj)
                    throw new InvalidDataException($"AI task [{index.Value}] is not a JSON object.");

                var updates = CollectTaskFieldUpdates(behIdx, index.Value, targetObj, taskCode, taskProps,
                    allowCodeOverride: string.IsNullOrWhiteSpace(taskCode));
                if (updates.Count > 0)
                {
                    var updatedText = CommentPreservingJson.ApplyUpdates(oldText, updates);
                    var updatedBytes = new UTF8Encoding(false).GetBytes(updatedText);
                    if (!oldBytes.AsSpan().SequenceEqual(updatedBytes))
                    {
                        history?.RecordEdit(fullPath, oldBytes, updatedBytes);
                        AssetUndoHistory.WriteAtomic(fullPath, updatedBytes);
                    }
                }
                return Load(modDir, normRel, schema);
            }

            JArray workingTasks = existingTasks != null
                ? (JArray)existingTasks.DeepClone()
                : new JArray();

            switch (normAction)
            {
                case "add":
                {
                    var code = !string.IsNullOrWhiteSpace(taskCode)
                        ? taskCode.Trim()
                        : ((string)AssetModel.GetIgnoreCase(taskProps, "code"))?.Trim();
                    var created = CreateTaskTemplate(code);
                    if (taskProps != null)
                        MergeTaskProps(created, taskProps, allowCodeOverride: false);
                    int insertAt = index.HasValue ? Math.Clamp(index.Value, 0, workingTasks.Count) : workingTasks.Count;
                    workingTasks.Insert(insertAt, created);
                    break;
                }
                case "update":
                {
                    if (!index.HasValue || index.Value < 0 || index.Value >= workingTasks.Count)
                        throw new ArgumentException($"AI task index {index?.ToString() ?? "null"} is out of range (0..{Math.Max(0, workingTasks.Count - 1)}).");
                    if (workingTasks[index.Value] is not JObject targetObj)
                        throw new InvalidDataException($"AI task [{index.Value}] is not a JSON object.");
                    if (!string.IsNullOrWhiteSpace(taskCode))
                        targetObj["code"] = taskCode.Trim();
                    if (taskProps != null)
                        MergeTaskProps(targetObj, taskProps, allowCodeOverride: string.IsNullOrWhiteSpace(taskCode));
                    break;
                }
                case "remove":
                {
                    if (!index.HasValue || index.Value < 0 || index.Value >= workingTasks.Count)
                        throw new ArgumentException($"AI task index {index?.ToString() ?? "null"} is out of range (0..{Math.Max(0, workingTasks.Count - 1)}).");
                    workingTasks.RemoveAt(index.Value);
                    break;
                }
                case "move_up":
                {
                    if (!index.HasValue || index.Value <= 0 || index.Value >= workingTasks.Count)
                        throw new ArgumentException($"Cannot move AI task [{index?.ToString() ?? "null"}] up.");
                    var item = workingTasks[index.Value];
                    workingTasks.RemoveAt(index.Value);
                    workingTasks.Insert(index.Value - 1, item);
                    break;
                }
                case "move_down":
                {
                    if (!index.HasValue || index.Value < 0 || index.Value >= workingTasks.Count - 1)
                        throw new ArgumentException($"Cannot move AI task [{index?.ToString() ?? "null"}] down.");
                    var item = workingTasks[index.Value];
                    workingTasks.RemoveAt(index.Value);
                    workingTasks.Insert(index.Value + 1, item);
                    break;
                }
                case "reorder":
                {
                    if (!index.HasValue || index.Value < 0 || index.Value >= workingTasks.Count ||
                        !toIndex.HasValue || toIndex.Value < 0 || toIndex.Value >= workingTasks.Count)
                        throw new ArgumentException($"Invalid reorder indices ({index} -> {toIndex}) for {workingTasks.Count} AI task(s).");
                    if (index.Value != toIndex.Value)
                    {
                        var item = workingTasks[index.Value];
                        workingTasks.RemoveAt(index.Value);
                        workingTasks.Insert(toIndex.Value, item);
                    }
                    break;
                }
                default:
                    throw new ArgumentException($"Unsupported AI task action '{action}'. Use add, update, remove, move_up, move_down, or reorder.");
            }

            string nextText;
            if (behIdx >= 0)
            {
                nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                {
                    new KeyValuePair<string, JToken>($"server.behaviors.{behIdx}.aitasks", workingTasks)
                });
            }
            else
            {
                var updatedBehaviors = behaviorsArr != null ? (JArray)behaviorsArr.DeepClone() : new JArray();
                updatedBehaviors.Add(new JObject
                {
                    ["code"] = "taskai",
                    ["aitasks"] = workingTasks
                });
                nextText = CommentPreservingJson.ApplyUpdates(oldText, new[]
                {
                    new KeyValuePair<string, JToken>("server.behaviors", updatedBehaviors)
                });
            }

            var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
            if (!oldBytes.AsSpan().SequenceEqual(nextBytes))
            {
                history?.RecordEdit(fullPath, oldBytes, nextBytes);
                AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
            }

            return Load(modDir, normRel, schema);
        }

        public static CreatureAiState UpdateMany(
            string modDir,
            string relPath,
            IReadOnlyList<(int Index, JObject Props)> patches,
            AssetUndoHistory history,
            EngineSchemaSnapshot schema = null)
        {
            if (patches == null || patches.Count == 0)
                return Load(modDir, relPath, schema);

            var fullPath = AssetModel.SafeResolveInside(modDir, relPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Creature asset not found: {relPath}", fullPath);

            var normRel = AssetModel.ForwardRel(modDir, fullPath);
            if (!string.Equals(AssetModel.ClassifyAsset(normRel), "creature", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Asset '{normRel}' is not a creature entity definition.");

            var oldBytes = File.ReadAllBytes(fullPath);
            var oldText = CommentPreservingJson.StripUtf8Bom(Encoding.UTF8.GetString(oldBytes));
            var root = JToken.Parse(oldText, AssetModel.RelaxedJson) as JObject
                ?? throw new InvalidDataException($"Creature asset '{normRel}' must be a JSON object.");

            var (behIdx, existingTasks) = FindTaskAiBehavior(root);
            if (behIdx < 0 || existingTasks == null)
                throw new InvalidDataException($"Creature '{normRel}' has no 'taskai' behavior.");

            var allUpdates = new List<KeyValuePair<string, JToken>>();
            foreach (var (idx, props) in patches)
            {
                if (idx < 0 || idx >= existingTasks.Count)
                    throw new ArgumentException($"AI task index {idx} is out of range (0..{Math.Max(0, existingTasks.Count - 1)}).");
                if (existingTasks[idx] is not JObject targetObj)
                    throw new InvalidDataException($"AI task [{idx}] is not a JSON object.");
                allUpdates.AddRange(CollectTaskFieldUpdates(behIdx, idx, targetObj, null, props, allowCodeOverride: true));
            }

            if (allUpdates.Count > 0)
            {
                var nextText = CommentPreservingJson.ApplyUpdates(oldText, allUpdates);
                var nextBytes = new UTF8Encoding(false).GetBytes(nextText);
                if (!oldBytes.AsSpan().SequenceEqual(nextBytes))
                {
                    history?.RecordEdit(fullPath, oldBytes, nextBytes);
                    AssetUndoHistory.WriteAtomic(fullPath, nextBytes);
                }
            }

            return Load(modDir, normRel, schema);
        }

        static List<KeyValuePair<string, JToken>> CollectTaskFieldUpdates(
            int behIdx,
            int taskIdx,
            JObject existingTask,
            string taskCode,
            JObject props,
            bool allowCodeOverride)
        {
            var updates = new List<KeyValuePair<string, JToken>>();
            var pfx = $"server.behaviors.{behIdx}.aitasks.{taskIdx}.";
            if (!string.IsNullOrWhiteSpace(taskCode))
                updates.Add(new KeyValuePair<string, JToken>(pfx + "code", new JValue(taskCode.Trim())));

            if (props != null)
            {
                foreach (var p in props.Properties())
                {
                    if (!allowCodeOverride && p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (p.Value == null || p.Value.Type == JTokenType.Null)
                    {
                        if (AssetModel.GetIgnoreCase(existingTask, p.Name) != null)
                            updates.Add(new KeyValuePair<string, JToken>(pfx + p.Name, CommentPreservingJson.RemovePropertySentinel));
                        continue;
                    }
                    if (p.Value is JValue jv && jv.Value is double d && !double.IsFinite(d))
                        throw new ArgumentException($"AI task property '{p.Name}' must be finite.");
                    updates.Add(new KeyValuePair<string, JToken>(pfx + p.Name, p.Value.DeepClone()));
                }
            }
            return updates;
        }

        static void MergeTaskProps(JObject target, JObject props, bool allowCodeOverride)
        {
            foreach (var p in props.Properties())
            {
                if (!allowCodeOverride && p.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (p.Value == null || p.Value.Type == JTokenType.Null)
                {
                    target.Remove(p.Name);
                    continue;
                }
                if (p.Value is JValue jv && jv.Value is double d && !double.IsFinite(d))
                    throw new ArgumentException($"AI task property '{p.Name}' must be finite.");
                target[p.Name] = p.Value.DeepClone();
            }
        }

        static (int BehaviorIndex, JArray Tasks) FindTaskAiBehavior(JObject root)
        {
            if (AssetModel.GetPath(root, "server.behaviors") is not JArray behaviors)
                return (-1, null);
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is not JObject bo) continue;
                var code = ((string)AssetModel.GetIgnoreCase(bo, "code") ?? "").Trim();
                if (string.Equals(code, "taskai", StringComparison.OrdinalIgnoreCase))
                    return (i, AssetModel.GetIgnoreCase(bo, "aitasks") as JArray);
            }
            return (-1, null);
        }

        static CreatureAiTaskEntry[] ParseTaskEntries(JArray arr)
        {
            if (arr == null || arr.Count == 0)
                return Array.Empty<CreatureAiTaskEntry>();

            var list = new List<CreatureAiTaskEntry>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JObject obj) continue;
                string code = ((string)AssetModel.GetIgnoreCase(obj, "code") ?? "?").Trim();
                double? priority = TryDbl(AssetModel.GetIgnoreCase(obj, "priority"));
                double? moveSpeed = TryDbl(AssetModel.GetIgnoreCase(obj, "movespeed"));
                string animation = (string)AssetModel.GetIgnoreCase(obj, "animation");
                double? seekingRange = TryDbl(AssetModel.GetIgnoreCase(obj, "seekingRange"));
                double? damage = TryDbl(AssetModel.GetIgnoreCase(obj, "damage"));
                double? wanderChance = TryDbl(AssetModel.GetIgnoreCase(obj, "wanderChance"));
                string[] entityCodes = (AssetModel.GetIgnoreCase(obj, "entityCodes") as JArray)?
                    .Select(x => x?.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? Array.Empty<string>();

                var parts = new List<string>();
                if (priority.HasValue) parts.Add($"prio {priority.Value:0.###}");
                if (moveSpeed.HasValue) parts.Add($"spd {moveSpeed.Value:0.####}");
                if (seekingRange.HasValue) parts.Add($"range {seekingRange.Value:0.##}");
                if (damage.HasValue) parts.Add($"dmg {damage.Value:0.##}");
                if (!string.IsNullOrEmpty(animation)) parts.Add($"anim {animation}");
                if (entityCodes.Length > 0) parts.Add("targets " + string.Join(",", entityCodes));

                list.Add(new CreatureAiTaskEntry(
                    i,
                    code,
                    priority,
                    moveSpeed,
                    animation,
                    seekingRange,
                    damage,
                    wanderChance,
                    entityCodes,
                    string.Join(" · ", parts),
                    obj.ToString(Formatting.None)));
            }
            return list.ToArray();
        }

        static double? TryDbl(JToken tok)
        {
            if (tok == null || tok.Type == JTokenType.Null) return null;
            if (tok is JValue jv && double.TryParse(Convert.ToString(jv.Value, CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
                return d;
            return null;
        }
    }
}
