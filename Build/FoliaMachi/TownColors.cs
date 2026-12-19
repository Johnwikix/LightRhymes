using System.Numerics;

namespace FoliaMachiAssets;

internal sealed record TownColors(double Saturation, Dictionary<string, int> Paint,
    Dictionary<string, (int Hex, double Gain)> Glow)
{
    internal static TownColors For(string scene) => scene switch
    {
        "konbini" => new(1.13, new() { ["brand0"] = 0xf74470, ["brand2"] = 0x08c3b3, ["trim"] = 0x3b7e91,
            ["frame"] = 0x1f4350, ["vendingBody"] = 0xdd3c62, ["bike"] = 0x29adbf, ["umbrella"] = 0xf29331 },
            new() { ["neonRim"] = (0xff387d, 3.05), ["fridgeGlow"] = (0x56ddff, 1.18), ["snackCase"] = (0xffbc65, 1.65) }),
        "station" => new(1.20, new() { ["brand0"] = 0xf65a2b, ["brand2"] = 0x00aabb, ["canopyColumn"] = 0xafdbe0,
            ["pumpBody"] = 0xc5e3df, ["motelBack"] = 0x442c64, ["marker"] = 0xffb523, ["truckCab"] = 0x247eba },
            new() { ["motelNeon"] = (0xff497b, 2.5), ["pumpScreen"] = (0x61ffee, 1.35) }),
        "kowloon" => new(1.22, new() { ["wallA"] = 0x535374, ["wallB"] = 0x786350, ["wallC"] = 0x376674,
            ["wallD"] = 0x806971, ["wallE"] = 0x725884, ["barWall"] = 0x482458, ["shutter"] = 0x448582,
            ["shutterDark"] = 0x345b60, ["stool"] = 0xc33770, ["stallGreen"] = 0x148f75, ["tarpRed"] = 0xd83053,
            ["stoolBlue"] = 0x326fd0, ["crateBlue"] = 0x247aba }, new() { ["barBacklight"] = (0xed638c, .67),
            ["barStrip"] = (0x36dfff, 2.5), ["stripPink"] = (0xff399b, 2.2), ["stripCyan"] = (0x40e1ff, 2.2),
            ["pharmacy"] = (0x91ffd1, 0.82), ["cafe"] = (0xffbf73, 0.90) }),
        _ => throw new ArgumentException($"Unknown Machi town: {scene}"),
    };

    internal static Vector3 LinearRgb(int hex)
    {
        static float ToLinear(int channel)
        {
            double value = (channel & 255) / 255.0;
            return (float)(value < 0.04045 ? value * 0.0773993808 : Math.Pow(value * 0.9478672986 + 0.0521327014, 2.4));
        }
        return new(ToLinear(hex >> 16), ToLinear(hex >> 8), ToLinear(hex));
    }

    internal static double Luminance(Vector3 color) => 0.2126 * color.X + 0.7152 * color.Y + 0.0722 * color.Z;

    internal static Vector3 Tint(Vector3 source, (int Hex, double Gain) tint)
    {
        Vector3 color = LinearRgb(tint.Hex);
        return color * (float)(Luminance(source) * tint.Gain / Luminance(color));
    }
}
