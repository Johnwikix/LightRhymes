using System;
using System.Numerics;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    // Standard simplex gradients, with the conventional Perlin lattice permutation.
    private static class ParticleNoise
    {
        private static ReadOnlySpan<byte> Permutation =>
        [
            151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,
            140,36,103,30,69,142,8,99,37,240,21,10,23,190,6,148,
            247,120,234,75,0,26,197,62,94,252,219,203,117,35,11,32,
            57,177,33,88,237,149,56,87,174,20,125,136,171,168,68,175,
            74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,
            60,211,133,230,220,105,92,41,55,46,245,40,244,102,143,54,
            65,25,63,161,1,216,80,73,209,76,132,187,208,89,18,169,
            200,196,135,130,116,188,159,86,164,100,109,198,173,186,3,64,
            52,217,226,250,124,123,5,202,38,147,118,126,255,82,85,212,
            207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,
            119,248,152,2,44,154,163,70,221,153,101,155,167,43,172,9,
            129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,
            218,246,97,228,251,34,242,193,238,210,144,12,191,179,162,241,
            81,51,145,235,249,14,239,107,49,192,214,31,181,199,106,157,
            184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,93,
            222,114,67,29,24,72,243,141,128,195,78,66,215,61,156,180
        ];

        private static int Hash(int i) => Permutation[i & 255];

        internal static float Line(float x)
        {
            int origin = (int)MathF.Floor(x);
            float u = x - origin;
            return .395f * (Endpoint(Hash(origin), u) + Endpoint(Hash(origin + 1), u - 1));
        }

        private static float Endpoint(int hash, float x)
        {
            float falloff = 1 - x * x;
            falloff *= falloff;
            int gradient = (hash & 7) + 1;
            return falloff * falloff * x * ((hash & 8) == 0 ? gradient : -gradient);
        }

        internal static Vector3 Field(Vector3 p, Vector3 mask) => new(
            mask.X == 0 ? 0 : mask.X * Volume(p),
            mask.Y == 0 ? 0 : mask.Y * Volume(new(p.Z, p.X, p.Y)),
            mask.Z == 0 ? 0 : mask.Z * Volume(new(p.Y, p.Z, p.X)));

        private static float Volume(Vector3 p)
        {
            float skew = (p.X + p.Y + p.Z) / 3;
            Vector3 lattice = new(MathF.Floor(p.X + skew), MathF.Floor(p.Y + skew), MathF.Floor(p.Z + skew));
            Vector3 local = p - lattice + new Vector3((lattice.X + lattice.Y + lattice.Z) / 6);
            var first = local.X >= local.Y && local.X >= local.Z ? Vector3.UnitX :
                local.Y >= local.Z ? Vector3.UnitY : Vector3.UnitZ;
            var last = local.Z <= local.Y && local.Z <= local.X ? Vector3.UnitZ :
                local.Y <= local.X ? Vector3.UnitY : Vector3.UnitX;
            return 32 * (Corner(lattice, local) +
                Corner(lattice + first, local - first + new Vector3(1f / 6)) +
                Corner(lattice + Vector3.One - last, local + last - new Vector3(2f / 3)) +
                Corner(lattice + Vector3.One, local - new Vector3(.5f)));
        }

        private static float Corner(Vector3 cell, Vector3 delta)
        {
            float weight = .6f - delta.LengthSquared();
            if (weight <= 0) return 0;
            int hash = Hash((int)cell.X + Hash((int)cell.Y + Hash((int)cell.Z))) % 12;
            float a = hash < 8 ? delta.X : delta.Y;
            float b = hash < 4 ? delta.Y : delta.Z;
            weight *= weight;
            return weight * weight * (((hash & 1) == 0 ? a : -a) + ((hash & 2) == 0 ? b : -b));
        }
    }
}
