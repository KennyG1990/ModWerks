using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VsLive.Authoring
{
    /// <summary>
    /// Finds where a block's file says which boxes the block has, as the game reads it, and changes one of them.
    /// The game takes the first of these that is there: collisionSelectionBoxes, collisionSelectionBox, then for each kind the
    /// list and the single box. Each can also be given by variant, and so can each edge of a box.
    /// </summary>
    internal static class BlockBoxes
    {
        static readonly string[] edges = { "x1", "y1", "z1", "x2", "y2", "z2" };
        static readonly string[] settings = { "collisionSelectionBoxes", "collisionSelectionBox", "collisionBoxes", "collisionBox", "selectionBoxes", "selectionBox" };
        static readonly string[] turns = { "rotateX", "rotateY", "rotateZ" };

        /// <summary>
        /// One box and where it is written. General is the box for all variants, which fills in what the one for this variant
        /// leaves out. Whole says that what both leave out is that edge of a full block, and not 0.
        /// </summary>
        sealed record Place(string Path, JObject Box, JObject General = null, bool Whole = false);

        /// <summary>
        /// What to write so that this box becomes the other one, and which other variants have the same box, or null. A kind of
        /// box that this one is not has a number below 0; the numbers count from 0 in the order of the file.
        /// </summary>
        internal static (List<KeyValuePair<string, JToken>> Changes, string Shared) Change(JObject block, string code, int collision, int selection, double[] was, double[] now)
        {
            var variant = code[(code.IndexOf(':') + 1)..];
            var places = new List<Place>();
            if (Find(block, variant, "collisionSelection", Math.Max(collision, selection)) is { } both) places.Add(both);
            else
            {
                var hits = collision < 0 ? null : Find(block, variant, "collision", collision);
                var picks = selection < 0 ? null : Find(block, variant, "selection", selection);
                if (collision >= 0 && selection >= 0 && hits == null && picks == null) places.Add(new("collisionSelectionBox", null));
                else
                {
                    if (collision >= 0) places.Add(hits ?? new("collisionBox", null));
                    if (selection >= 0) places.Add(picks ?? new("selectionBox", null));
                }
            }
            // Where other variants have boxes of their own, a new box for all could go over those. So it is for this one alone.
            bool byVariant = settings.Any(s => Property(block, s + "ByType") != null);

            var changes = new List<KeyValuePair<string, JToken>>();
            foreach (var place in places)
            {
                var angles = turns.Select(t => place.Box == null ? 0 : Number(place, t, variant, 0).Value).ToArray();
                if (angles.Any(a => a % 90 != 0))
                    throw new InvalidOperationException($"{place.Path} is turned in the file, and not by right angles ({string.Join(", ", angles)}). Change the numbers there.");
                var written = edges.Select((e, i) => Number(place, e, variant, place.Box == null || place.Whole ? i / 3 : 0)).ToArray();
                for (int i = 0; i < 3; i++)   // written the wrong way round, which the game puts right without a word
                    if (written[i].Value > written[i + 3].Value) (written[i], written[i + 3]) = (written[i + 3], written[i]);
                // The file has the box as it is before the game turns it. All the variants that share it turn the change along.
                var origin = new[] { "x", "y", "z" }.Select(a => place.Box != null && (Property(place.Box, "origin") ?? (place.General == null ? null : Property(place.General, "origin")))?.Value is JObject o && Property(o, a) is { } n ? n.Value.Value<double>() : 0.5).ToArray();
                var before = Back(was, angles, origin);
                var after = Back(now, angles, origin);
                if (Enumerable.Range(0, 6).Any(i => Math.Abs(written[i].Value - before[i]) > 0.002))
                    throw new InvalidOperationException($"{place.Path} in the file is not the box that the block has in the game. Something else sets it: its C# class, a patch, or a change that is not in the world yet.");
                if (place.Box == null)
                {
                    var box = new JObject(edges.Select((e, i) => new JProperty(e, Written(after[i]))));
                    if (!byVariant) changes.Add(new(place.Path, box));
                    else if (Property(block, place.Path + "ByType") is not { Value: JObject } types) changes.Add(new(place.Path + "ByType", new JObject(new JProperty(variant, box))));
                    else if (variant.Contains('.')) throw new InvalidOperationException($"{variant} has a dot in it, so it cannot be added to {types.Name}. Add it in the file.");
                    else changes.Add(new($"{types.Name}.{variant}", box));
                }
                else
                    changes.AddRange(from i in Enumerable.Range(0, 6) where Math.Abs(after[i] - before[i]) > 1e-6 select new KeyValuePair<string, JToken>(written[i].Path, Written(after[i])));
            }
            bool several = Property(block, "variantgroups")?.Value is JArray { Count: > 0 };
            var shared = changes.Select(c => OthersWith(c, variant, several)).Where(s => s != null).Distinct().ToList();
            return (changes, shared.Count == 0 ? null : string.Join(" and ", shared));
        }

        /// <summary>The other variants that this change is for as well: those of its pattern, or all.</summary>
        static string OthersWith(KeyValuePair<string, JToken> change, string variant, bool several)
        {
            var parts = change.Key.Split('.');
            int type = Array.FindLastIndex(parts, p => p.EndsWith("ByType", StringComparison.OrdinalIgnoreCase));
            if (type < 0) return several ? "all variants that have no box of their own" : null;
            return type == parts.Length - 1 || parts[type + 1].Equals(variant, StringComparison.OrdinalIgnoreCase) ? null : $"all variants that fit {parts[type + 1]}";
        }

        /// <summary>The box before the game turned it by these right angles: first around z, then y, then x (Cuboidf.RotatedCopy).</summary>
        static double[] Back(double[] box, double[] angles, double[] origin)
        {
            var turned = (double[])box.Clone();
            for (int corner = 0; corner < 6; corner += 3)
                foreach (var (angle, a, b) in new[] { (angles[0], 1, 2), (angles[1], 2, 0), (angles[2], 0, 1) })
                {
                    int quarters = (int)(((angle / 90 % 4) + 4) % 4), sin = quarters % 2 * (2 - quarters), cos = (1 - quarters % 2) * (1 - quarters);
                    double p = turned[corner + a] - origin[a], q = turned[corner + b] - origin[b];
                    (turned[corner + a], turned[corner + b]) = (origin[a] + p * cos + q * sin, origin[b] - p * sin + q * cos);
                }
            for (int i = 0; i < 3; i++)
                if (turned[i] > turned[i + 3]) (turned[i], turned[i + 3]) = (turned[i + 3], turned[i]);
            return turned;
        }

        static Place Find(JObject block, string variant, string kind, int index)
        {
            foreach (var (name, list) in new[] { (kind + "Boxes", true), (kind + "Box", false) })
            {
                var general = Property(block, name);
                var (path, value) = OfVariant(block, variant, name);
                // The game puts the variant's box over the general one. Anything that is no box leaves the general one as it is.
                if (path == null || general?.Value is JObject && value is not JObject) (path, value) = (general?.Name, general?.Value);
                if (value is not { Type: not JTokenType.Null }) continue;
                if (!list && value is JObject box && index == 0)
                    return new(path, box, general?.Value as JObject, Whole: kind != "collisionSelection");
                if (list && value is JArray boxes && index < boxes.Count && boxes[index] is JObject one) return new($"{path}.{index}", one);
                throw new InvalidOperationException($"{path} in the file has no box number {index + 1}.");
            }
            return null;
        }

        static (string Path, double Value) Number(Place place, string name, string variant, double without)
        {
            foreach (var box in new[] { place.Box, place.General })
            {
                if (box == null) continue;
                var (path, value) = OfVariant(box, variant, name);
                value ??= Property(box, name)?.Value;
                if (value is not JValue { Type: JTokenType.Integer or JTokenType.Float } number) continue;
                // Where only the general box says it, this variant gets a number of its own.
                return (place.Path + "." + (box == place.Box && path != null ? path : name), number.Value<double>());
            }
            return (place.Path + "." + name, without);
        }

        static (string Path, JToken Value) OfVariant(JObject of, string variant, string name)
        {
            if (Property(of, name + "ByType") is { Value: JObject patterns } types)
                foreach (var entry in patterns.Properties())
                    if (Matches(entry.Name, variant))
                        return entry.Name.Contains('.') ? throw new InvalidOperationException($"{types.Name} has a pattern with a dot in it ({entry.Name}). Change the numbers in the file.")
                            : ($"{types.Name}.{entry.Name}", entry.Value);
            return default;
        }

        static JProperty Property(JObject of, string name) => of.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        // After an @ the game puts ^ and $ around it and nothing else, so @a|b fits all that begins with a or ends with b.
        static bool Matches(string pattern, string variant) =>
            pattern.StartsWith('@') ? Regex.IsMatch(variant, "^" + pattern[1..] + "$", RegexOptions.CultureInvariant)
                : Regex.IsMatch(variant, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase);

        static JValue Written(double number)
        {
            number = Math.Round(number, 4);
            return number == Math.Floor(number) ? new JValue((long)number) : new JValue(number);
        }
    }
}
