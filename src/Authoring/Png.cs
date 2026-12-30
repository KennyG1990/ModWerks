using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace VsLive.Authoring
{
    /// <summary>Writes a small PNG and checks that one is whole, with no picture library.</summary>
    internal static class Png
    {
        static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

        /// <param name="bgra">Four bytes a pixel, blue first, row by row from the top.</param>
        public static byte[] Write(int width, int height, byte[] bgra)
        {
            var rows = new byte[height * (1 + width * 4)];
            for (int y = 0, to = 0, from = 0; y < height; y++)
            {
                to++;   // each row starts with its filter: none
                for (int x = 0; x < width; x++, from += 4, to += 4)
                    (rows[to], rows[to + 1], rows[to + 2], rows[to + 3]) = (bgra[from + 2], bgra[from + 1], bgra[from], bgra[from + 3]);
            }
            using var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(rows);

            var header = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            (header[8], header[9]) = (8, 6);   // 8 bits each of red, green, blue and alpha
            using var png = new MemoryStream();
            png.Write(Signature);
            Chunk(png, "IHDR", header);
            Chunk(png, "IDAT", packed.ToArray());
            Chunk(png, "IEND", Array.Empty<byte>());
            return png.ToArray();
        }

        static void Chunk(Stream to, string name, byte[] data)
        {
            var word = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
            to.Write(word);
            var body = Encoding.ASCII.GetBytes(name).Concat(data).ToArray();
            to.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(word, Crc(body));
            to.Write(word);
        }

        static uint Crc(ReadOnlySpan<byte> data)
        {
            uint crc = uint.MaxValue;
            foreach (var b in data)
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
            return ~crc;
        }

        /// <summary>The size of a PNG whose parts are all there and whose pixels unpack to that size. Throws otherwise.</summary>
        public static (int Width, int Height) Check(byte[] png)
        {
            static Exception Bad(string why) => new ArgumentException("Not a whole PNG: " + why + ".");
            if (!png.AsSpan().StartsWith(Signature)) throw Bad("it does not start as one");
            int width = 0, height = 0, bits = 0, colour = 0, interlaced = 0;
            bool ended = false;
            using var packed = new MemoryStream();
            for (int at = 8; !ended;)
            {
                if (at + 12 > png.Length) throw Bad("it ends early");
                int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
                if (length < 0 || at + 12L + length > png.Length) throw Bad("it ends early");
                var body = png.AsSpan(at + 4, 4 + length);
                if (Crc(body) != BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length))) throw Bad("a part is damaged");
                var data = body[4..];
                switch (Encoding.ASCII.GetString(body[..4]))
                {
                    case "IHDR" when length == 13:
                        width = BinaryPrimitives.ReadInt32BigEndian(data);
                        height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                        (bits, colour, interlaced) = (data[8], data[9], data[12]);
                        break;
                    case "IDAT": packed.Write(data); break;
                    case "IEND": ended = true; break;
                }
                at += 12 + length;
            }
            int samples = colour switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw Bad("its colours are of an unknown kind") };
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384) throw Bad("its size is wrong");

            long Rows(long w, long h) => w == 0 || h == 0 ? 0 : h * (1 + (w * samples * bits + 7) / 8);
            long expected = 0;
            if (interlaced == 0) expected = Rows(width, height);
            else
                foreach (var (x, y, dx, dy) in new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) })
                    expected += Rows((width - x + dx - 1) / dx, (height - y + dy - 1) / dy);
            packed.Position = 0;
            long found = 0;
            try
            {
                using var z = new ZLibStream(packed, CompressionMode.Decompress);
                var buffer = new byte[81920];
                for (int n; (n = z.Read(buffer)) > 0;) found += n;
            }
            catch (InvalidDataException) { throw Bad("its pixels are damaged"); }
            if (found != expected) throw Bad("some pixels are missing");
            return (width, height);
        }
    }
}
