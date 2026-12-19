namespace FoliaMachiAssets;

internal readonly record struct PixelAtlas(int Width, int Height, byte[] Pixels)
{
    internal PixelAtlas(int width, int height) : this(width, height, new byte[checked(width * height * 4)]) { }

    internal Span<byte> Pixel(int x, int y) => Pixels.AsSpan((y * Width + x) * 4, 4);
}

internal static class SurfaceAtlas
{
    internal static byte SrgbByte(double value)
    {
        double linear = Clamp(value);
        return (byte)Round(255 * (linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055));
    }

    internal static int Round(double value) => (int)Math.Floor(value + 0.5);

    internal static double Clamp(double value) => Math.Clamp(value, 0, 1);
}
