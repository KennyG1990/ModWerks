using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace VsLive.Authoring
{
    /// <summary>
    /// Turns a textured OBJ into the one layout the game reads: triangles only, and a position, a texture
    /// coordinate and a normal of its own for each corner, in the same order. Positions are in blocks around the middle
    /// of the block, and texture coordinates run downwards.
    /// </summary>
    internal static class ObjModel
    {
        internal sealed record Source(string Obj, byte[] Picture, string Note = null);
        readonly record struct Corner(int Position, int Texture, int Normal);

        /// <summary>The most triangles the editor takes. Even a detailed model in the game has a few thousand.</summary>
        internal const int Most = 200_000;
        static readonly string[] PictureTypes = { ".png", ".jpg", ".jpeg" };

        /// <summary>What a Mac adds to every ZIP and folder looks like files of the model, and is none.</summary>
        internal static bool IsJunk(string path) =>
            path.Replace('\\', '/').Split('/') is var part && (part.Contains("__MACOSX") || part[^1].StartsWith("._"));

        internal static ZipArchive Open(string path)
        {
            try { return ZipFile.OpenRead(path); }
            catch (InvalidDataException e) { throw new InvalidOperationException($"{Path.GetFileName(path)} is damaged, or no ZIP. Download or export it once more.", e); }
        }

        internal static Source Read(string path)
        {
            if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = Open(path);
                var files = zip.Entries.Where(e => e.Name.Length > 0 && !IsJunk(e.FullName)).ToList();
                return Pick(files.Select(e => e.FullName.Replace('\\', '/')).ToList(), i =>
                {
                    using var from = files[i].Open();
                    using var to = new MemoryStream();
                    from.CopyTo(to);
                    return to.ToArray();
                }, null);
            }
            var home = Path.GetDirectoryName(path)!;
            // Beside the model, and one folder down, where some programs put the textures.
            var beside = Directory.GetFiles(home).Concat(Directory.GetDirectories(home, "*texture*").SelectMany(d => Directory.GetFiles(d))).Where(f => !IsJunk(f)).ToList();
            return Pick(beside.Select(f => Path.GetRelativePath(home, f).Replace('\\', '/')).ToList(), i => File.ReadAllBytes(beside[i]), Path.GetFileName(path));
        }

        static Source Pick(List<string> names, Func<int, byte[]> read, string obj)
        {
            bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            int at = names.FindIndex(n => obj != null ? Same(n, obj) : n.EndsWith(".obj", StringComparison.OrdinalIgnoreCase));
            if (at < 0) throw new InvalidOperationException("There is no .obj file in it.");
            var home = names[at].Contains('/') ? names[at][..(names[at].LastIndexOf('/') + 1)] : "";
            var text = Encoding.UTF8.GetString(read(at));

            // A file as another one names it: from the model's folder, then by its name there, then by its name anywhere.
            int Named(string value)
            {
                value = value.Trim('"').Replace('\\', '/');
                foreach (Predicate<string> fits in new Predicate<string>[] { n => Same(n, home + value), n => Same(n, home + FileName(value)), n => Same(FileName(n), FileName(value)) })
                    if (names.FindIndex(fits) is >= 0 and var found) return found;
                return -1;
            }

            int mtl = Values(text, "mtllib").Select(Named).FirstOrDefault(n => n >= 0, -1);
            var sheets = names.Where(n => n.EndsWith(".mtl", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mtl < 0 && sheets.Count == 1) mtl = names.IndexOf(sheets[0]);

            // The picture of each material, and only of those that something is made of.
            var used = Values(text, "usemtl").ToHashSet();
            var coloured = new HashSet<string>();
            var colours = new List<int>();
            var material = "";
            foreach (var line in mtl < 0 ? Array.Empty<string>() : Encoding.UTF8.GetString(read(mtl)).Split('\n').Select(l => l.Trim()))
            {
                if (line.StartsWith("newmtl ", StringComparison.OrdinalIgnoreCase)) material = line[7..].Trim();
                if (!line.StartsWith("map_Kd ", StringComparison.OrdinalIgnoreCase) || used.Count > 0 && !used.Contains(material)) continue;
                var value = line[7..].Trim();
                // A name may hold spaces, and options may stand before it.
                var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var picture = Enumerable.Range(0, words.Length).Select(i => Named(string.Join(' ', words.Skip(i)))).FirstOrDefault(n => n >= 0, -1);
                if (picture < 0) continue;
                coloured.Add(material);
                if (!colours.Contains(picture)) colours.Add(picture);
            }
            string FileNames(IEnumerable<int> some) => string.Join(", ", some.Take(6).Select(i => FileName(names[i])));
            if (colours.Count > 1)
                throw new InvalidOperationException($"The model has {colours.Count} pictures ({FileNames(colours)}), and a model in the game has one. "
                    + "Join them into one in Blender (bake), or choose the format \"native\": then it is made of boxes, with the colours of all of them.");
            var others = names.Where((n, i) => i != at && obj == null && n.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)).Select(FileName).ToList();
            var plain = colours.Count == 0 ? new List<string>() : used.Where(m => !coloured.Contains(m)).ToList();
            var note = string.Join(" ", new[]
            {
                others.Count == 0 ? null : $"It was made from {FileName(names[at])}; {string.Join(", ", others.Take(4))} {(others.Count == 1 ? "was" : "were")} left out.",
                plain.Count == 0 ? null : $"The parts made of {string.Join(", ", plain.Take(4))} have no picture in the file. They take their colours from {FileName(names[colours[0]])}, so have a look at them.",
            }.Where(n => n != null));
            if (note == "") note = null;
            if (colours.Count == 1) return new Source(text, read(colours[0]), note);

            var pictures = Enumerable.Range(0, names.Count).Where(i => PictureTypes.Contains(Path.GetExtension(names[i]).ToLowerInvariant())).ToList();
            return pictures.Count switch
            {
                1 => new Source(text, read(pictures[0]), note),
                0 => throw new InvalidOperationException("The model has no picture for its surface. Export it with its texture, as one .zip."),
                _ => throw new InvalidOperationException($"The model does not say which picture is its colour: {FileNames(pictures)}. Export it with its .mtl file, as one .zip."),
            };
        }

        static IEnumerable<string> Values(string text, string key) =>
            text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase)).Select(l => l[(key.Length + 1)..].Trim());

        static string FileName(string path) => path.Split('/')[^1];

        /// <summary>The model in the game's layout, with its longest side as long as asked, and turned by 0, 90, 180 or 270
        /// degrees against the clock, seen from above.</summary>
        internal static (string Text, int Triangles) Convert(string obj, double size, bool floor, int turn = 0)
        {
            var points = new List<double[]>();
            var textures = new List<double[]>();
            var normals = new List<double[]>();
            var triangles = new List<Corner[]>();
            // Notes go first: a long line goes on in the next one after a backslash, but a note that ends in one does not.
            foreach (var line in Regex.Replace(Regex.Replace(obj, @"#[^\n]*", ""), @"\\[ \t]*\r?\n", " ").Split('\n'))
            {
                var part = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (part.Length == 0) continue;
                switch (part[0])
                {
                    case "v": points.Add(Numbers(part, 3)); break;
                    case "vt": textures.Add(Numbers(part, 2, strict: false)); break;
                    case "vn": normals.Add(Numbers(part, 3, strict: false)); break;
                    case "f":
                        var corners = part.Skip(1).Select(c => ReadCorner(c, points.Count, textures.Count, normals.Count)).ToArray();
                        for (int i = 1; i + 1 < corners.Length; i++) triangles.Add(new[] { corners[0], corners[i], corners[i + 1] });
                        break;
                }
            }
            for (int quarter = 0; quarter < turn / 90; quarter++)
                foreach (var p in points.Concat(normals)) (p[0], p[2]) = (p[2], -p[0]);
            if (triangles.Count > Most)
                throw new InvalidOperationException($"The model has {triangles.Count:N0} triangles, and the editor takes up to {Most:N0}. The game draws them all, for each one that is placed. "
                    + "Make it simpler first, best to some thousands: in Blender with the modifier Decimate, in Tripo with a lower face limit.");
            if (triangles.Count == 0) throw new InvalidOperationException("The .obj file has no surfaces in it.");

            var low = new double[3];
            var high = new double[3];
            for (int i = 0; i < 3; i++) (low[i], high[i]) = (points.Min(p => p[i]), points.Max(p => p[i]));
            var longest = Enumerable.Range(0, 3).Max(i => high[i] - low[i]);
            if (!(longest > 0)) throw new InvalidOperationException("The model has no size: all its points lie in one place.");
            var scale = size / longest;
            var middle = Enumerable.Range(0, 3).Select(i => (low[i] + high[i]) / 2).ToArray();
            if (floor) middle[1] = low[1] + 0.5 / scale;

            var text = new StringBuilder("# made by ModWerks: each corner has its own v, vt and vn\n");
            foreach (var corner in triangles.SelectMany(t => t))
            {
                var p = points[corner.Position];
                var t = corner.Texture >= 0 ? textures[corner.Texture] : new double[2];
                var n = corner.Normal >= 0 ? normals[corner.Normal] : new double[] { 0, 1, 0 };
                text.Append(CultureInfo.InvariantCulture, $"v {(p[0] - middle[0]) * scale:0.00000} {(p[1] - middle[1]) * scale:0.00000} {(p[2] - middle[2]) * scale:0.00000}\n")
                    .Append(CultureInfo.InvariantCulture, $"vt {t[0]:0.00000} {1 - t[1]:0.00000}\n")
                    .Append(CultureInfo.InvariantCulture, $"vn {n[0]:0.0000} {n[1]:0.0000} {n[2]:0.0000}\n");
            }
            for (int i = 1; i < 3 * triangles.Count; i += 3)
                text.Append(CultureInfo.InvariantCulture, $"f {i}/{i}/{i} {i + 1}/{i + 1}/{i + 1} {i + 2}/{i + 2}/{i + 2}\n");
            return (text.ToString(), triangles.Count);
        }

        // A corner without a place is a broken file. Without a direction for the light it only looks a little flat.
        static double[] Numbers(string[] part, int count, bool strict = true)
        {
            var numbers = new double[count];
            for (int i = 0; i < count; i++)
                if (part.Length <= i + 1 || !double.TryParse(part[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !double.IsFinite(numbers[i]))
                    if (!strict) return count == 3 ? new double[] { 0, 1, 0 } : new double[2];
                    else throw new InvalidOperationException($"The .obj file has a line that cannot be read: {string.Join(' ', part.Take(6))}");
            return numbers;
        }

        // "position/texture/normal", counted from one, or backwards from the last one so far when it is negative.
        static Corner ReadCorner(string text, int points, int textures, int normals)
        {
            var part = text.Split('/');
            int At(int i, int count)
            {
                if (part.Length <= i || part[i].Length == 0) return -1;
                var ok = int.TryParse(part[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n);
                var at = n < 0 ? count + n : n - 1;
                return ok && at >= 0 && at < count ? at : throw new InvalidOperationException($"The .obj file has a surface that points nowhere: {text}");
            }
            return At(0, points) is >= 0 and var p ? new Corner(p, At(1, textures), At(2, normals))
                : throw new InvalidOperationException($"The .obj file has a surface that points nowhere: {text}");
        }
    }
}
