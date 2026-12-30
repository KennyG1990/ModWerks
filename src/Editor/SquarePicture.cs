using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VsLive.Editor
{
    /// <summary>Makes the square texture a model needs from the picture that came with it (PNG or JPEG).</summary>
    internal static class SquarePicture
    {
        internal static byte[] ToPng(byte[] picture, int size)
        {
            BitmapSource from;
            try
            {
                from = BitmapDecoder.Create(new MemoryStream(picture), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException)
            {
                throw new InvalidOperationException("The model's picture cannot be read. Export it with a PNG or a JPEG.", ex);
            }
            int wide = from.PixelWidth, high = from.PixelHeight;
            var pixels = new byte[wide * high * 4];
            new FormatConvertedBitmap(from, PixelFormats.Pbgra32, null, 0).CopyPixels(pixels, wide * 4, 0);

            // Every new pixel is the mean of the old ones it covers, so fine detail does not turn into speckles.
            var small = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int x0 = (int)((long)x * wide / size), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * wide / size));
                    int y0 = (int)((long)y * high / size), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * high / size));
                    for (int part = 0; part < 4; part++)
                    {
                        long sum = 0;
                        for (int v = y0; v < y1; v++)
                            for (int u = x0; u < x1; u++) sum += pixels[(v * wide + u) * 4 + part];
                        long count = (long)(x1 - x0) * (y1 - y0);
                        small[(y * size + x) * 4 + part] = (byte)((sum + count / 2) / count);
                    }
                }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, small, size * 4), PixelFormats.Bgra32, null, 0)));
            using var to = new MemoryStream();
            png.Save(to);
            return to.ToArray();
        }
    }
}
