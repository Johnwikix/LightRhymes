using System.Numerics;

namespace FoliaMachiAssets;

internal sealed partial class TownPacker
{
    private static readonly FixtureGroup[] KonbiniFixtures =
    [
        new("CeilingLights", null, "ceilingLight", 9, true, 0.68, ["Lights/interior0", "Lights/interior1"], (0xffbd89, 1.04)),
        new("Lens", "RainyCorner/lamp/warm_light", "lampHead", 1, true, 0.62, ["Lights/street"], null),
    ];

    private static readonly FixtureGroup[] StationFixtures =
    [
        new("Canopy/light", null, "canopyLight", 6, true, 0.68, ["Lights/canopy0", "Lights/canopy1"], (0xb4edff, 1.24)),
        new("Lens", null, "lampHead", 1, true, 0.62, ["Lights/lotLamp"], null),
    ];

    private static readonly FixtureGroup[] KowloonFixtures =
    [
        // Frosted globe under a rolled metal shade. The warm work light
        // above the counter carries the rest of the task illumination.
        new("Bulb", null, "stallBulb", 1, false, 0.62, ["Lights/stall"], (0xffbe82, .19)),
        new("LampLens", null, "lampHead", 1, true, 0.62, ["Lights/lamp"], (0x8dcbff, 1.04)),
    ];

    // Place each shaped beam ON the diffuser, in metres. At load time the
    // renderer binds this point to its emitting faces and samples their area.
    // The original screen and neon fill lights are redundant in a path tracer.
    private void AddStreetLights(List<SceneLight> lights)
    {
        switch (scene.Id)
        {
            case "konbini":
                Spot("Entrance", new(-.34f, 2.456f, .73f), new(.24f, .12f, 2.81f), 0xffb56e, 14, 5);
                Spot("Banners", new(-3.45f, 2.456f, .73f), new(-2.89f, .10f, 1.84f), 0xffdbc2, 6, 4.4f);
                Spot("Corner", new(1.11f, 2.462f, -1.43f), new(2.24f, .35f, .57f), 0x94e2ff, 10, 4.8f);
                Spot("Marquee", new(-1.99f, 2.4225f, .938f), new(-1.38f, .18f, 2.40f), 0xff5788, 8, 5.2f);
                Spot("Vend fascia", new(1.338f, 2.4225f, -2.085f), new(2.54f, .23f, -.61f), 0x67efff, 8, 5.2f);
                Spot("Curb", new(-5.55f, 3.491f, 2.30f), new(-2.63f, .16f, 4.10f), 0xffbc78, 23, 8.3f);
                Spot("Cooler", new(1.11f, 2.462f, -3.39f), new(2.78f, .10f, -1.52f), 0x68deff, 9, 5);
                Spot("Grill", new(-5.02f, 1.79f, .435f), new(-4.17f, .12f, 2.17f), 0xff873e, 6, 4);
                Spot("Crossing", new(5.17f, 3.641f, -3.08f), new(2.51f, .44f, 1.63f), 0xffc176, 34, 10.5f);
                Spot("Opposite curb", new(14, 3.811f, 7.35f), new(7.47f, .38f, 6.50f), 0xffbf81, 41, 11.5f);
                break;
            case "station":
                // Three front panels share the throw over the forecourt.
                // The rear row already gets its full flux from TransferFixtures.
                foreach (float x in new[] { 2.25f, 3.65f, 5.05f })
                    Spot($"Island {x}", new(x, 3.845f, -2.6f), new(x, .10f, .23f), 0xade5ff, 11, 7);
                Spot("Marquee", new(-5.51f, 3.761f, 1.74f), new(-4.66f, .11f, .73f), 0xff9267, 13, 6);
                Spot("Curb", new(2.867f, 3.355f, .987f), new(3.98f, .30f, .43f), 0xffdeab, 7, 5.8f);
                Spot("Service lane", new(7.38f, 3.61f, -1.71f), new(6.19f, 0, 2.58f), 0xffbe66, 25, 8);
                Spot("Lodge", new(-1.7407f, 4.571f, -6.80f), new(-.38f, 2.44f, -4.95f), 0xff8742, 11, 6);
                break;
            case "kowloon":
                Spot("Fruit", new(-2.325f, 3.825f, 2.334f), new(-2.47f, .36f, 3.98f), 0xff9e4b, 12, 5);
                Spot("Stall", new(4.97f, 2.025f, 2.67f), new(3.89f, .02f, 3.70f), 0xffa462, 12, 4);
                Spot("Counter", new(4.73f, 2.163f, 1.71f), new(4.43f, .82f, 2.57f), 0xffc885, 2.4f, 3.5f);
                Spot("Steps", new(-2.116f, 4.75f, -1.525f), new(-.04f, .01f, .25f), 0x53cbff, 31, 7);
                Spot("Inn", new(-5.37f, 3.241f, 5.48f), new(-2.91f, .42f, 4.03f), 0x57e3b8, 13, 6);
                Spot("Alley", new(5.99f, 2.941f, 2.75f), new(5.81f, .17f, 1.75f), 0xffc995, 7, 4);
                break;
        }

        void Spot(string name, Vector3 source, Vector3 target, int color, float intensity, float range) =>
            lights.Add(new(name, source, Vector3.Normalize(target - source), TownColors.LinearRgb(color),
                intensity, range, .91f, .59f));
    }

    private void TransferFixtures(List<SceneLight> lights)
    {
        FixtureGroup[] groups = scene.Id switch
        {
            "konbini" => KonbiniFixtures,
            "station" => StationFixtures,
            _ => KowloonFixtures,
        };
        foreach (FixtureGroup group in groups)
        {
            List<(List<TownDraw> Owner, int Index, TownDraw Draw)> fixtures = [];
            AddFixtures(_static);
            foreach (TownActor actor in _actors)
                AddFixtures(actor.Draws);
            SceneLight[] sources = lights.Where(light => group.Lights.Contains(light.Name, StringComparer.Ordinal)).ToArray();
            if (fixtures.Count != group.Count || sources.Length != group.Lights.Length)
                throw new InvalidDataException($"Unexpected Machi fixture mapping {scene.Id}/{group.Mesh}: {fixtures.Count} meshes and {sources.Length} lights.");
            var parts = fixtures.Select(fixture => SplitFixture(fixture.Draw, group.Downward)).ToArray();
            double area = parts.Sum(part => part.Area);
            if (parts.Any(part => part.Area <= 0))
                throw new InvalidDataException($"No emitting surface for {scene.Id}/{group.Mesh}.");

            Vector3 flux = Vector3.Zero;
            foreach (SceneLight light in sources)
            {
                double solidAngle = light.Outer == -1 ? 4 * Math.PI : Math.Tau * (1 - (light.Inner + light.Outer) / 2);
                flux += light.Color * (float)(light.Intensity * solidAngle);
            }
            if (group.Tint is { } tint)
                flux = TownColors.Tint(flux, tint);
            else if (group.Donor is not null && fixtures[0].Draw.Emission is { } donor && TownColors.Luminance(donor) > 0)
                flux = donor * (float)(TownColors.Luminance(flux) / TownColors.Luminance(donor));
            Vector3 emission = flux / (float)(Math.PI * area);
            for (int i = fixtures.Count - 1; i >= 0; i--)
            {
                (List<TownDraw> owner, int index, TownDraw draw) = fixtures[i];
                (double _, int[] active, int[] inactive) = parts[i];
                Vector3 color = draw.Emission is null ? new((float)group.Base) : draw.Color;
                owner[index] = draw with { Geometry = draw.Geometry with { Indices = active }, Kind = 11, Gain = 1, Color = color, Emission = emission };
                if (inactive.Length != 0)
                    owner.Insert(index + 1, draw with { Geometry = draw.Geometry with { Indices = inactive }, Kind = 0, Gain = 1, Color = color, Emission = null });
            }

            void AddFixtures(List<TownDraw> draws)
            {
                string material = "machi:glow:" + group.Role;
                for (int i = 0; i < draws.Count; i++)
                {
                    TownDraw draw = draws[i];
                    if ((draw.Name == group.Mesh || draw.Name == group.Donor) && draw.MaterialName == material)
                        fixtures.Add((draws, i, draw));
                }
            }
        }
        lights.Clear();
    }

    private static (double Area, int[] Active, int[] Inactive) SplitFixture(TownDraw draw, bool downward)
    {
        TownGeometry mesh = draw.Geometry;
        var active = new List<int>();
        var inactive = new List<int>();
        double area = 0;
        int handedness = Math.Sign(draw.Transform.GetDeterminant());
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            int first = mesh.Indices[i];
            int second = mesh.Indices[i + 1];
            int third = mesh.Indices[i + 2];
            Vector3 a = Vector3.Transform(mesh.Positions[first], draw.Transform);
            Vector3 b = Vector3.Transform(mesh.Positions[second], draw.Transform);
            Vector3 c = Vector3.Transform(mesh.Positions[third], draw.Transform);
            Vector3 cross = Vector3.Cross(b - a, c - a);
            double twiceArea = cross.Length();
            if (twiceArea <= 1e-10 || (downward && cross.Y * handedness >= -twiceArea * 1e-6))
            {
                inactive.AddRange([first, second, third]);
            }
            else
            {
                area += twiceArea / 2;
                active.AddRange([first, second, third]);
            }
        }
        return (area, active.ToArray(), inactive.ToArray());
    }

    private sealed record FixtureGroup(string Mesh, string? Donor, string Role, int Count, bool Downward, double Base,
        string[] Lights, (int Hex, double Gain)? Tint);
}
