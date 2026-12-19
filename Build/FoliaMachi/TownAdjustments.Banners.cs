using System.Numerics;

namespace FoliaMachiAssets;

internal static partial class TownAdjustments
{
    private static void ShapeBanners(TownScene scene)
    {
        int ordinal = 0;
        foreach (TownNode banner in scene.Root.Require("Nobori").Children)
        {
            TownNode panel = banner.Children.Single(part => part.Material?.Texture is not null);
            if (scene.Id == "konbini" && ordinal == 0)
                PrintCoffeeFlag(scene, panel);
            TownGeometry flat = Geometry(panel);
            float width = flat.Positions.Max(point => point.X);
            float height = flat.Positions.Max(point => point.Y);
            panel.Geometry = FoldedCloth(width, height, ordinal++ * 1.83f);

            // Stay under the existing pivot. Each sleeve, cap and tie moves
            // with its flag and the original song/brand texture coordinates.
            TownNode post = banner.Children[1];
            TownNode rail = banner.Children[2];
            TownNode stand = banner.Children[3];
            float mast = height + panel.Local.M42 + .12f;
            post.Geometry = TownPrimitives.Cylinder(.018, .022, mast, 28);
            SetPosition(post, new(0, mast / 2, 0));
            rail.Geometry = TownPrimitives.Cylinder(.012, .012, width + .04, 24);
            rail.Local = Matrix4x4.CreateRotationZ(MathF.PI / 2)
                         * Matrix4x4.CreateTranslation(width / 2, rail.Local.M42, 0);
            SetPosition(stand, new(0, .06f, 0));
            stand.Geometry = TownPrimitives.Cylinder(.14, .16, .12, 44);
            AddCollar("Foot pad", .159, .164, .024, 0);
            AddCollar("Pole socket", .043, .072, .059, .116);
            AddCollar("Tension nut", .039, .039, .028, .174);
            AddCollar("Mast cap", .021, .026, .04, mast - .025);
            for (int strap = 0; strap < 5; strap++)
                AddCollar("Sleeve", .024, .024, .035, panel.Local.M42 + (height - .036) * strap / 4);

            void AddCollar(string name, double top, double bottom, double length, double y)
            {
                banner.Add(new(name, "Mesh")
                {
                    Material = Material(stand),
                    Geometry = TownPrimitives.Cylinder(top, bottom, length, 24),
                    Local = Matrix4x4.CreateTranslation(0, (float)(y + length / 2), 0),
                });
            }
        }
    }

    private static void PrintCoffeeFlag(TownScene scene, TownNode panel)
    {
        // The offline song title is a space. Give its flag a two-colour print
        // without modifying the source canvas shared with the fascia.
        TownMaterial material = Material(panel);
        TownTexture original = scene.Textures[material.Texture!];
        PixelAtlas image = original.Image with { Pixels = (byte[])original.Image.Pixels.Clone() };
        const string id = "spectrum:konbini-coffee";
        scene.Textures.Add(id, original with { Image = image });
        panel.Material = material with { Texture = id };
        for (int j = 0; j < image.Height; j++)
        for (int i = 0; i < image.Width; i++)
        {
            double x = (i + .5) * 128 / image.Width - 64;
            double y = (j + .5) * 416 / image.Height;
            double u = Math.Abs(x);
            double handle = double.Hypot((x - 26) * .91, y - 91);
            double ring = double.Hypot(x * 1.14, y - 249);
            double steam = Math.Abs(x + 5 + 3 * Math.Sin(y * .17));
            bool ink = (y is > 36 and < 66 && (steam < 3 || Math.Abs(steam - 18) < 3))
                || (y is > 74 and < 116 && Math.Abs(x + 6) < 33 - .008 * (y - 74) * (y - 74))
                || (handle is > 10 and < 16 && x > 23) || (y is > 120 and < 126 && u < 40)
                || (y is > 145 and < 212 && (u is > 14 and < 30 || (u <= 14 && Math.Abs(y - 178) < 7)))
                || ring is > 19 and < 34
                || (y is > 292 and < 358 && (u < 8 || (y < 306 && u < 34)))
                || (y is > 376 and < 381 && u < 37);
            if (ink)
            {
                Span<byte> rgba = image.Pixel(i, j);
                rgba[0] = 247;
                rgba[1] = 218;
                rgba[2] = 172;
            }
        }
    }

    private static TownGeometry FoldedCloth(float width, float height, float phase)
    {
        const int across = 34, down = 48;
        int count = (across + 1) * (down + 1);
        var positions = new Vector3[count];
        var normals = new Vector3[count];
        var uv = new Vector2[count];
        var indices = new int[across * down * 6];
        int index = 0;
        for (int j = 0; j <= down; j++)
        for (int i = 0; i <= across; i++)
        {
            int a = i + j * (across + 1);
            float u = i / (float)across, v = j / (float)down;
            positions[a] = Point(u, v);
            uv[a] = new(u, v);
            Vector3 du = Point(u + .002f, v) - Point(u - .002f, v);
            Vector3 dv = Point(u, v + .002f) - Point(u, v - .002f);
            normals[a] = Vector3.Normalize(Vector3.Cross(du, dv));
            if (i == across || j == down)
                continue;

            int b = a + across + 1;
            indices[index++] = a;
            indices[index++] = a + 1;
            indices[index++] = b;
            indices[index++] = b;
            indices[index++] = a + 1;
            indices[index++] = b + 1;
        }
        return new(positions, normals, uv, null, indices, null, null);

        Vector3 Point(float u, float v)
        {
            // Pin both hems to the staff and crossbar. Shorten the projected
            // length of each corrugation as the fabric billows outward.
            float free = u * (1 - v * v);
            float ripple = MathF.Sin(8.5f * u + 4.6f * v + phase);
            float fall = .014f * MathF.Sin(MathF.PI * u) + .019f * u * u;
            float z = .064f * ripple + .017f * MathF.Sin(19 * u - 6 * v + phase);
            return new(width * u - free * (.018f + .011f * ripple * ripple),
                height * v - (1 - v) * fall, free * z);
        }
    }
}
