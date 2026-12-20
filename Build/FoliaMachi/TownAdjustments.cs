using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FoliaMachiAssets;

internal static partial class TownAdjustments
{
    internal const string VacancyTexture = "spectrum:taxi-vacancy";
    private const string VehiclePaint = "Vehicle paint";
    private static readonly Dictionary<string, string> DonorRoles = new(StringComparer.Ordinal)
    {
        ["white"] = "shelf", ["steel"] = "metal", ["metal"] = "trim", ["yellow"] = "caution",
        ["rubber"] = "rubber", ["wood"] = "counter", ["black"] = "darkMetal", ["paper"] = "interiorWall",
        ["RC bicycle enamel"] = "bike", ["RC chain steel"] = "darkMetal", ["RC saddle leather"] = "rubber",
        ["RC vending backing"] = "darkMetal", ["glass"] = "glass", ["RC vending LED diffuser"] = "vendingGlow",
        ["cyan_light"] = "vendingGlow", ["warm_light"] = "lampHead",
    };

    private static readonly DonorOperation[] DonorOperations =
    [
        new("vending", @"^Vending[01]$"),
        new("fridgeRack", "^Fridge$", ["Rack"], Individual: true),
        new("fridgeHandle", "^Fridge$", ["Handle"], Individual: true),
        new("counter", "^Counter$"),
        new("ac", @"^(RoofAc|GroundAc)\d$", ["Body", "Feet", "Grille", "Pipe"]),
        new("bike", @"^Bicycle\d+$"),
        new("lamp", "^StreetLamp$"),
    ];

    internal static void Apply(TownScene scene, string donorPath, string modelsPath)
    {
        var models = new Models(modelsPath);
        if (scene.Id == "konbini")
            FitRainyCorner(scene, donorPath);
        if (scene.Id is "konbini" or "station")
        {
            FitTraffic(scene.Root, models);
            ShapeBanners(scene);
        }

        switch (scene.Id)
        {
            case "konbini":
                RemoveOriginalPoleHardware(scene);
                FitCornerArtistSign(scene);
                FitShopEntry(scene);
                // Move the sign to the upstream corner of the crossing. The old
                // position hides the shop fascia from across the intersection.
                TownNode stop = scene.Root.Require("StopSign");
                SetPosition(stop, stop.Local.Translation with { X = -.72f });
                break;
            case "station":
                FitStationVehicles(scene, models);
                FitForecourtEquipment(scene.Root);
                LowerForecourtLamp(scene.Root);
                TownNode canopy = scene.Root.Require("Canopy/sign0");
                SetScale(canopy, new(.93f, .93f, 1));
                SetPosition(canopy, canopy.Local.Translation - Vector3.UnitX * .44f);
                // The arrow, animated chaser bulbs and sign textures live on
                // separate nodes. Keep the complete sign outside the truck's
                // sightline at the shallow end of the camera track.
                foreach (string name in new[] { "MotelSign", "Motel/tall", "Motel/name", "Motel/vacancy", "Motel/bulbs", "Lights/motel" })
                {
                    var panel = scene.Root.Require(name);
                    SetPosition(panel, panel.Local.Translation + new Vector3(-.98f, 0, .16f));
                }
                foreach (TownNode original in scene.Root.Descendants().Where(node => node.Name is "Pump/hose" or "Pump/nozzle" or "Manhole" or "WheelStop" or "Tire").ToArray())
                    original.Remove();
                break;
            case "kowloon":
                FitAlleyLamp(scene.Root);
                FitScooters(scene.Root, models);
                FitWindowPlants(scene.Root, models);
                ReplaceMarketProps(scene.Root);
                // The low cross-street run cuts through the roof spectrum.
                // The Blender service drops now connect both crossarms to the roof.
                TownNode cables = scene.Root.Require("Cables");
                foreach (TownNode run in cables.Children.ToArray())
                {
                    if (run.Bounds().Max.X > 5)
                        run.Remove();
                }
                TownNode projection = scene.Root.Require("Hologram/panel");
                SetPosition(projection, projection.Local.Translation + new Vector3(-.98f, -.245f, 0));
                break;
            default:
                throw new InvalidDataException($"Unknown Machi town {scene.Id}.");
        }
        scene.Root.Add(models.Create(scene.Id));
    }

    private static void FitCornerArtistSign(TownScene scene)
    {
        // Both flags and the timber screen hide the original window poster.
        // Reuse its live UVs on the little lightbox above the store entrance.
        const string face = "spectrum:corner-artist";
        TownNode poster = scene.Root.Require("Poster0");
        scene.Textures.Add(face, new(new PixelAtlas(1, 2, [17, 28, 42, 255, 26, 52, 57, 255]),
            [1, 0, 0, 0, 1, 0, 0, 0, 1], 1001, 1001, true));
        poster.Material = Material(poster) with { Texture = face };
        poster.Local = Matrix4x4.CreateScale(2.20f / .56f, .34f / .80f, 1) *
            Matrix4x4.CreateTranslation(-2.24f, 3.536f, .70f);
    }

    private static void FitTraffic(TownNode root, Models models)
    {
        TownNode traffic = root.Require("Traffic");
        TownNode car = traffic.Children.FirstOrDefault(child => child.Type == "Group")
            ?? throw new InvalidDataException("Traffic actor has no car.");
        TownNode model = ReplaceVehicle(models, "traffic", (VehiclePaint, Material(car.RequireChild("Body")).Color));
        model.Local = Matrix4x4.CreateRotationY(MathF.PI / 2);
        car.Keep("Shadow", "HeadlightPool", "TaxiLamp");
        car.Add(model);
    }

    private static void FitForecourtEquipment(TownNode root)
    {
        // The source places six different cans at three coincident positions.
        // Stagger the back row and leave both rows on the flat area of the rack.
        TownNode rack = root.Require("OilRack");
        TownNode[] cans = rack.Parent!.Children.Where(node => node.Name == "OilCan").ToArray();
        if (cans.Length != 6)
            throw new InvalidDataException("Unexpected service station oil rack layout.");
        for (int i = 0; i < cans.Length; i++)
        {
            Vector3 position = cans[i].Local.Translation;
            bool rear = i >= 3;
            SetPosition(cans[i], position with
            {
                X = position.X + (rear ? .06f : 0),
                Z = rack.Local.Translation.Z + (rear ? -.07f : .07f),
            });
        }

        // The pylon and both live price surfaces have independent transforms.
        // The enamel trim and 24-hour plate in roadside.fuel_pavilion share this pose.
        TownNode pylon = root.Require("Pylon");
        Vector3 offset = new Vector3(6.60f, 0, 1.12f) - pylon.Local.Translation;
        SetPosition(pylon, pylon.Local.Translation + offset);
        foreach (string name in new[] { "Pylon/face0", "Pylon/face1" })
        {
            TownNode face = root.Require(name);
            SetPosition(face, face.Local.Translation + offset);
        }

        // Keep the air hose clear of the saloon's rear bumper.
        foreach (string name in new[] { "AirPump", "AirPump/hose" })
        {
            TownNode part = root.Require(name);
            SetPosition(part, part.Local.Translation - .09f * Vector3.UnitX);
        }
    }

    private static void LowerForecourtLamp(TownNode root)
    {
        // The original five-metre pole crosses the truck screen. Shorten the
        // tapered shaft but translate the outreach, hood and emitting lens intact.
        TownNode lamp = root.Require("Lens");
        while (lamp.Bounds().Min.Y > .01f)
            lamp = lamp.Parent ?? throw new InvalidDataException("Station lamp has no footing.");
        var bounds = lamp.Bounds();
        if (bounds.Max.X - bounds.Min.X > 2 || bounds.Max.Z - bounds.Min.Z > 1)
            throw new InvalidDataException("Cannot isolate the forecourt lamp.");

        const float height = 3.40f;
        // Swing the arm into the aisle to leave the taxi roof display visible.
        var swivel = Matrix4x4.CreateRotationY(-MathF.PI * .73f, new(.90f, 0, 1.85f));
        // Record world poses before adjusting a possible parent of the head.
        var parts = lamp.Descendants().Where(node => node.Geometry is not null)
            .Select(node => (Node: node, node.World)).ToArray();
        foreach (var (part, world) in parts)
        {
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            foreach (Vector3 point in part.Geometry!.Positions)
            {
                float y = Vector3.Transform(point, world).Y;
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
            var adjustment = maxY < 1 ? Matrix4x4.Identity // Cast shoe.
                : minY < 1 ? Matrix4x4.CreateScale(1, height / 5, 1)
                : Matrix4x4.CreateTranslation(0, height - 5, 0) * swivel;
            if (!Matrix4x4.Invert(part.Parent!.World, out var inverse))
                throw new InvalidDataException("Cannot position the forecourt lamp.");
            part.Local = world * adjustment * Matrix4x4.CreateTranslation(.77f, 0, -.14f) * inverse;
        }
    }

    private static void FitAlleyLamp(TownNode root)
    {
        // Swing the arm clear of the blade sign and of the portrait orbit.
        // The shaft, transformer and overhead wires retain their fixings.
        var swivel = Matrix4x4.CreateRotationY(.39f, new(5.55f, 0, -1.15f));
        foreach (string name in new[] { "LampArm", "LampHead", "LampLens", "Lights/lamp" })
        {
            TownNode part = root.Require(name);
            part.Local *= swivel;
        }
    }

    private static void FitStationVehicles(TownScene scene, Models models)
    {
        TownNode root = scene.Root;
        var faces = root.Descendants().Where(node => TaxiFace().IsMatch(node.Name)).ToList();
        TownNode[] parked = root.Descendants().Where(node => node.Type == "Group" && ParkedCar().IsMatch(node.Name)).ToArray();
        if (faces.Count > 0)
            scene.Textures.Add(VacancyTexture, ReadVacancyTexture());

        int taxiNumber = 0;
        foreach (TownNode car in parked)
        {
            // The longitudinal engine and boot need the remaining clearance from the rear air service pedestal.
            if (car.Name == "PumpCar")
                SetPosition(car, car.Local.Translation with { X = 3.82f });

            TownNode? andon = car.Children.FirstOrDefault(node => node.Name == "Taxi/andon");
            bool fleet = andon is not null && taxiNumber != 0;
            string modelName = car.Name == "KeiTruck" ? "kei" : andon is null ? "sedan" : fleet ? "taxi-fleet" : "taxi";
            TownMaterial body = Material(car.RequireChild(modelName == "kei" ? "Kei/chassis" : "Car/body"));
            TownNode model = ReplaceVehicle(models, modelName,
                (VehiclePaint, fleet ? TownColors.LinearRgb(0x12615d) : body.Color),
                ("Taxi livery", fleet ? TownColors.LinearRgb(0xeee2c1) : andon?.Material?.Color),
                ("Woven upholstery", fleet ? TownColors.LinearRgb(0x34474a) : null));
            if (andon is not null)
            {
                Vector3 center = andon.World.Translation;
                TownNode face = faces.FirstOrDefault(node => Vector3.DistanceSquared(center, node.World.Translation) < 0.35f * 0.35f)
                    ?? throw new InvalidDataException($"Taxi roof lamp {car.Name} has no matching LED face.");
                faces.Remove(face);
                face.Remove();
                TownNode vacant = car.RequireChild("Taxi/vacant");
                vacant.Material = new("", Vector3.One, VacancyTexture, null, null, null, false, true, false, null, 0, 0);
                SetScale(vacant, new(0.77f, 0.75f, 1));
                FitTaxiDetails(car, model, taxiNumber++);
            }
            car.Keep("Shadow", "Taxi/vacant");
            car.Add(model);
        }
        if (faces.Count != 0)
            throw new InvalidDataException("Station retains an unmatched taxi LED face.");

        TownNode truck = root.Require("Truck");
        TownNode box = truck.RequireChild("Truck/box");
        TownNode cab = truck.RequireChild("Truck/cab");
        var bounds = BoxBounds([box]);
        TownNode replacement = ReplaceVehicle(models, "ad-truck", (VehiclePaint, Material(cab).Color),
            ("Truck cargo enamel", Material(box).Color));
        replacement.Local = Matrix4x4.CreateRotationY(MathF.PI / 2) *
            Matrix4x4.CreateTranslation(bounds.Min.X + 3.475f, 0, bounds.Center.Z);
        // Raise the screen above both taxi roof translations. Move its
        // bezel and running lights with the taller body in vehicles.py.
        const float lift = .61f;
        TownNode screen = root.Descendants().Single(node => node.Material?.Name == "machi:lyricScreen");
        SetPosition(screen, screen.Local.Translation + Vector3.UnitY * lift);
        truck.Keep("Truck/bezel", "Marker", "Truck/shadow");
        foreach (TownNode part in truck.Children)
        {
            if (part.Name == "Truck/bezel" || (part.Name == "Marker" && part.Local.Translation.Y > 2))
                SetPosition(part, part.Local.Translation + Vector3.UnitY * lift);
        }
        truck.Add(replacement);
    }

    private static void FitTaxiDetails(TownNode car, TownNode model, int number)
    {
        // The dynamic LED must be outside the front wall of the roof box.
        TownNode face = model.Children.Single(part => part.Material?.Kind == 6);
        var bounds = face.Bounds();
        float front = model.Children.Where(part => part != face && part.Geometry is not null)
            .SelectMany(part => Geometry(part).Positions)
            .Where(point => point.Y >= bounds.Min.Y).Max(point => point.Z);
        if (bounds.Min.Z <= front)
            throw new InvalidDataException("Taxi LED is inside its roof housing.");

        // Pose the whole vehicle after resolving its original world-space
        // translation face. This keeps the decals, glass, lamps and LED aligned.
        bool fleet = number != 0;
        Vector3 translation = car.Local.Translation + (fleet
            ? new Vector3(-.067f, 0, .159f)
            : new Vector3(.026f, 0, -.11f));
        car.Local = Matrix4x4.CreateRotationY(fleet ? -.044f : .13f) * car.Local;
        SetPosition(car, translation);
    }

    private static void FitScooters(TownNode root, Models models)
    {
        TownNode[] scooters = root.Descendants().Where(node => node.Type == "Group" && node.Name == "Scooter").ToArray();
        (float X, float Z, double Yaw)[] bays = [(-2.11f, 4.36f, Math.PI / 2 - .371), (-1.925f, 5.522f, Math.PI / 2 + .279)];
        if (scooters.Length != bays.Length)
            throw new InvalidDataException($"Expected two Kowloon scooters, found {scooters.Length}.");

        for (int i = 0; i < scooters.Length; i++)
        {
            TownNode scooter = scooters[i];
            var (x, z, yaw) = bays[i];
            TownNode model = ReplaceVehicle(models, "scooter", (VehiclePaint, Material(scooter.RequireChild("Body")).Color));
            Vector3 scale = Decompose(scooter).Scale;
            scooter.Local = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationY((float)yaw) *
                Matrix4x4.CreateTranslation(x, scooter.Local.Translation.Y, z);
            scooter.Keep();
            scooter.Add(model);
        }
        var (firstMin, firstMax) = scooters[0].Bounds();
        var (secondMin, secondMax) = scooters[1].Bounds();
        if (firstMax.X >= secondMin.X && secondMax.X >= firstMin.X &&
            firstMax.Y >= secondMin.Y && secondMax.Y >= firstMin.Y &&
            firstMax.Z >= secondMin.Z && secondMax.Z >= firstMin.Z)
            throw new InvalidDataException("The parked Kowloon scooter meshes overlap.");
    }

    private static TownNode ReplaceVehicle(Models models, string name, params (string Name, Vector3? Color)[] colors)
    {
        TownNode model = models.Create(name);
        model.Name = $"Blender/{name}";
        foreach (TownNode part in model.Children)
        {
            TownMaterial material = Material(part);
            foreach (var (role, color) in colors)
                if (color is { } paint && role == material.Name)
                    part.Material = material with { Color = paint };
        }
        return model;
    }

    private static void FitRainyCorner(TownScene scene, string donorPath)
    {
        using var input = File.OpenRead(donorPath);
        using JsonDocument donor = JsonDocument.Parse(input);
        JsonElement groups = donor.RootElement.GetProperty("groups");
        foreach (DonorOperation operation in DonorOperations)
        {
            var targets = new List<(TownNode Parent, TownNode[] Originals)>();
            foreach (TownNode target in scene.Root.Descendants().Where(node => node.Type == "Group" &&
                Regex.IsMatch(node.Name, operation.Target, RegexOptions.CultureInvariant)))
            {
                TownNode[] original = target.Children.Where(child => operation.Parts is null || operation.Parts.Contains(child.Name)).ToArray();
                if (operation.Individual)
                    targets.AddRange(original.Select(child => (target, new[] { child })));
                else
                    targets.Add((target, original));
            }
            if (targets.Count == 0 || !groups.TryGetProperty(operation.Category, out JsonElement source))
                throw new InvalidDataException($"RainyCorner {operation.Category} is missing.");
            TownNode template = ReadDonor(scene, operation.Category, source);
            Box sourceBounds = BoxBounds([template]);
            foreach (var (target, original) in targets)
            {
                Box destination = BoxBounds(original);
                Vector3 scale = destination.Size / sourceBounds.Size;
                if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || !float.IsFinite(scale.Z))
                    throw new InvalidDataException($"Degenerate donor bounds for {target.Name}.");
                TownNode replacement = Clone(template);
                replacement.Local = Matrix4x4.CreateScale(scale) *
                    Matrix4x4.CreateTranslation(destination.Min - sourceBounds.Min * scale);

                if (operation.Category == "ac")
                    FitAcFan(scene, target, replacement);
                if (operation.Category == "vending" && target.Name == "Vending1")
                {
                    TownNode shell = replacement.RequireChild("RainyCorner/vending/red");
                    shell.Material = Material(shell) with { Color = scene.NamedMaterials["brand2"].Color };
                }
                foreach (TownNode child in original)
                    child.Remove();
                target.Add(replacement);
                if (operation.Category == "lamp")
                {
                    // Turn the outreach down the side street. The original
                    // angle hid the shop's translated line on the high orbit.
                    var post = new Vector3(5.595f, 0, -1.20f);
                    if (!Matrix4x4.Invert(target.World, out var inverse))
                        throw new InvalidDataException("Cannot position the corner street lamp.");
                    replacement.Local = replacement.World * Matrix4x4.CreateRotationY(-1.09f, post) * inverse;
                }
            }
        }
        scene.Root.Descendants().FirstOrDefault(node => node.Name == "SampleCans")?.Remove();
    }

    private static void FitShopEntry(TownScene scene)
    {
        // The Blender shelves and stock share the source glass doors, floor and
        // cooler racks. Their retail packaging replaces the flat colour proxies.
        foreach (string name in new[] { "Magazines", "Shelf0", "Shelf1", "Products", "Bottles", "UmbrellaStand" })
            scene.Root.Require(name).Remove();
        scene.Root.Descendants().FirstOrDefault(node => node.Name == "OpenUmbrella")?.Remove();
        foreach ((string side, int sign) in new[] { ("left", -1), ("right", 1) })
        {
            TownNode jamb = scene.Root.Require("Jamb/" + side);
            SetScale(jamb, new(1, 1, .54f));
            SetPosition(jamb, jamb.Local.Translation with { Z = .347f });
            TownNode door = scene.Root.Require("Door/" + side);
            TownMaterial rubber = Material(door.RequireChild("Pull"));
            TownMaterial frame = Material(door.Children.First(child => child.Name == "Stile"));
            // Leave room at the meeting stile for the paired compression seals.
            SetPosition(door, door.Local.Translation with { X = -.4f + sign * .462f });
            door.Add(Mesh("Compression seal", TownPrimitives.Box(.006, 2.018, .035), rubber, new(-sign * .459f, 1.01f, 0)));
            door.Add(Mesh("Sweep", TownPrimitives.Box(.914, .008, .039), rubber, new(0, -.002f, 0)));
            door.Add(Mesh("Lower trim", TownPrimitives.Box(.869, .042, .006), rubber, new(0, .036f, .024f)));
            for (int s = -1; s <= 1; s += 2)
            {
                door.Add(Mesh("Glazing bead", TownPrimitives.Box(.013, 1.884, .024), rubber, new(s * .408f, 1.03f, 0)));
                door.Add(Mesh("Glazing bead", TownPrimitives.Box(.818, .012, .026), rubber, new(0, 1.03f + s * .938f, 0)));
                door.Add(Mesh("Roller shoe", TownPrimitives.Box(.097, .026, .022), frame, new(s * .324f, 2.018f, 0)));
                door.Add(Mesh("Lower rail lock", TownPrimitives.Cylinder(.009, .009, .007, 8, turn: true), frame,
                    new(s * .389f, .036f, .03f)));
            }
        }
    }

    private static TownNode ReadDonor(TownScene scene, string category, JsonElement source)
    {
        var template = new TownNode($"RainyCorner/{category}", "Group");
        string[] requiredEmitters = category switch
        {
            "vending" => ["RC vending LED diffuser", "cyan_light"],
            "lamp" => ["warm_light"],
            _ => [],
        };
        foreach (JsonProperty item in source.EnumerateObject())
        {
            string name = item.Name;
            JsonElement data = item.Value;
            if (category == "vending" && name is "blue" or "green" or "orange")
                continue;
            TownMaterial material = DonorMaterial(scene, category, name);
            bool requiresEmission = requiredEmitters.Contains(name);
            if (data.TryGetProperty("surface", out JsonElement surface))
            {
                material = material with { Roughness = surface.Number("roughness"), Metalness = surface.Number("metalness") };
                if (surface.TryGetProperty("emission", out JsonElement emitted))
                {
                    Vector3 emission = ReadRgb(emitted, name);
                    Vector3 color = ReadRgb(surface.GetProperty("baseColor"), name);
                    if (requiresEmission && emission == Vector3.Zero)
                        throw new InvalidDataException($"RainyCorner {category}/{name} has zero emission.");
                    material = material with { Color = color, Kind = 11, Emission = emission };
                }
            }
            if (requiresEmission && material.Emission is null)
                throw new InvalidDataException($"RainyCorner {category}/{name} lacks physical light data.");
            var geometry = new TownGeometry(ReadVectors(data.GetProperty("positions")), ReadVectors(data.GetProperty("normals")),
                null, null, data.GetProperty("indices").EnumerateArray().Select(index => index.GetInt32()).ToArray(), null, null);
            if (category == "vending" && name == "red")
            {
                // The pinned donor shares one material between the housing and
                // the first column of sample cans. The housing ends at -1.175 m
                // and all four samples sit in front of -1.163 m.
                int[] shell = geometry.Indices.Where(i => geometry.Positions[i].Z < -1.17f).ToArray();
                if (shell.Length == 0 || shell.Length == geometry.Indices.Length || shell.Length % 3 != 0)
                    throw new InvalidDataException("Unexpected RainyCorner sample-can geometry.");
                geometry = geometry with { Indices = shell };
            }
            template.Add(Mesh($"{template.Name}/{name}", geometry, material, Vector3.Zero));
        }
        foreach (string required in requiredEmitters)
            if (!source.TryGetProperty(required, out _))
                throw new InvalidDataException($"RainyCorner {category}/{required} is missing.");
        return template;
    }

    private static TownMaterial DonorMaterial(TownScene scene, string category, string key)
    {
        string? role = (category, key) switch
        {
            ("vending", "red") => "vendingBody",
            ("counter", "white") => "counter",
            ("ac", "white") => "acUnit",
            _ => DonorRoles.GetValueOrDefault(key),
        };
        if (role is not null)
            return scene.NamedMaterials[role];
        return new($"donor:{key}", scene.Products[key == "orange" ? 2 : 0], null, null, null, null, false, false, false, null, 0, 0);
    }

    private static void FitAcFan(TownScene scene, TownNode target, TownNode replacement)
    {
        TownNode fan = target.RequireChild("Fan");
        TownNode casing = replacement.RequireChild("RainyCorner/ac/white");
        TownNode guard = replacement.RequireChild("RainyCorner/ac/steel");
        Matrix4x4 placement = replacement.Local;
        Box casingBounds = BoxBounds([casing], placement);
        Box guardBounds = BoxBounds([guard], placement);
        Vector3 center = guardBounds.Center;
        float back = casingBounds.Max.Z;
        double radius = Math.Min(guardBounds.Size.X, guardBounds.Size.Y) * 0.5;
        double depth = (double)guardBounds.Max.Z - back;
        if (depth <= 0 || radius <= 0)
            throw new InvalidDataException($"No air conditioner outlet clearance for {target.Name}.");
        guard.Remove();

        TownMaterial dark = scene.NamedMaterials["darkMetal"];
        TownMaterial rotor = scene.NamedMaterials["trim"];
        target.Add(Mesh("", TownPrimitives.Ring(radius, radius * 0.88, depth + 0.001), Material(casing),
            new(center.X, center.Y, back - 0.001f)));
        target.Add(Mesh("", TownPrimitives.Cylinder(radius * 0.89, radius * 0.89, depth * 0.13, 32, turn: true), dark,
            new(center.X, center.Y, (float)(back + depth * 0.04))));
        for (int i = -4; i <= 4; i++)
        {
            double x = i * 0.192 * radius;
            double half = Math.Sqrt(Math.Pow(radius * 0.91, 2) - x * x);
            target.Add(Mesh("", TownPrimitives.Box(radius * 0.027, half * 2, depth * 0.18), Material(guard),
                new((float)(center.X + x), center.Y, (float)(back + depth * 0.84))));
        }

        fan.Keep();
        SetPosition(fan, new(center.X, center.Y, (float)(back + depth * 0.49)));
        TownGeometry blade = TownPrimitives.FanBlade(radius * 0.85, depth);
        for (int i = 0; i < 5; i++)
        {
            TownNode part = Mesh("", blade, rotor, Vector3.Zero);
            part.Local = Matrix4x4.CreateRotationZ((float)(i * Math.Tau / 5));
            fan.Add(part);
        }
        double hub = radius * 0.20;
        fan.Add(Mesh("", TownPrimitives.Cylinder(hub * 0.9, hub, depth * 0.32, 16, turn: true), dark, Vector3.Zero));
    }

    private static void FitWindowPlants(TownNode root, Models models)
    {
        TownNode[] placeholders = root.Descendants().Where(node => node.Geometry is not null && node.Name == "Plant").ToArray();
        for (int i = 0; i < placeholders.Length; i++)
        {
            TownNode placeholder = placeholders[i];
            TownNode plant = models.Create("window-plant");
            plant.Name = "Window plant";
            Vector3 position = placeholder.Local.Translation;
            position.Y += VertexBounds(Geometry(placeholder).Positions).Min.Y + 0.001f;
            plant.Local = Matrix4x4.CreateRotationY((float)(i * 2.39996)) * Matrix4x4.CreateTranslation(position);
            placeholder.Parent!.Add(plant);
            placeholder.Remove();
        }
    }

    private static void ReplaceMarketProps(TownNode root)
    {
        // Retain the animated sign and light pivots. The new fabric, ironware,
        // furniture and bottle stock share the counter and shelf datums.
        TownNode props = root.Require("Props");
        foreach (TownNode node in props.Children.Where(node => node.Name is "Cart" or "Crate").ToArray())
            node.Remove();
        TownNode stall = root.Require("Stall");
        foreach (TownNode node in stall.Children.Where(node => node.Name is "Stool" or "TableLeg" or "Table"
                     or "Wok" or "Burner" or "Pot" or "Tarp" or "Pole").ToArray())
            node.Remove();
        root.Require("Manhole").Remove();
        root.Require("Bar/bottles").Remove();
        root.Require("Backlight").Remove();
    }

    private static void RemoveOriginalPoleHardware(TownScene scene)
    {
        TownNode pole = scene.Root.Require("UtilityPole");
        TownMaterial wire = scene.NamedMaterials["wire"];
        TownNode[] originals = pole.Children.Where(node => ReferenceEquals(node.Material, wire) || node.Name == "Insulator").ToArray();
        if (originals.Length != 16)
            throw new InvalidDataException("Unexpected geometry on the upstream Konbini utility pole.");
        foreach (TownNode original in originals)
            original.Remove();
    }

    private static TownNode Mesh(string name, TownGeometry geometry, TownMaterial material, Vector3 position) =>
        new(name, "Mesh") { Geometry = geometry, Material = material, Local = Matrix4x4.CreateTranslation(position) };

    private static TownNode Clone(TownNode source)
    {
        var copy = new TownNode(source.Name, source.Type)
        {
            Local = source.Local, Geometry = source.Geometry, Material = source.Material, RollingAxle = source.RollingAxle,
            Visible = source.Visible, Instances = source.Instances, InstanceColors = source.InstanceColors, InstanceCount = source.InstanceCount,
        };
        foreach (TownNode child in source.Children)
            copy.Add(Clone(child));
        return copy;
    }

    private static TownMaterial Material(TownNode node) => node.Material
        ?? throw new InvalidDataException($"Missing material on {node.Name}.");

    private static TownGeometry Geometry(TownNode node) => node.Geometry
        ?? throw new InvalidDataException($"Missing geometry on {node.Name}.");

    private static void SetPosition(TownNode node, Vector3 position)
    {
        Matrix4x4 matrix = node.Local;
        matrix.Translation = position;
        node.Local = matrix;
    }

    private static void SetScale(TownNode node, Vector3 scale)
    {
        var (_, rotation, translation) = Decompose(node);
        node.Local = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
    }

    private static (Vector3 Scale, Quaternion Rotation, Vector3 Translation) Decompose(TownNode node)
    {
        if (!Matrix4x4.Decompose(node.Local, out Vector3 scale, out Quaternion rotation, out Vector3 position))
            throw new InvalidDataException($"Cannot decompose {node.Name} transform.");
        return (scale, rotation, position);
    }

    private static Box BoxBounds(IEnumerable<TownNode> nodes, Matrix4x4? parent = null)
    {
        Box bounds = Box.Empty;
        foreach (TownNode node in nodes)
            Visit(node, parent ?? Matrix4x4.Identity);
        if (!float.IsFinite(bounds.Min.X))
            throw new InvalidDataException("No bounds for the fitted mesh.");
        return bounds;

        void Visit(TownNode node, Matrix4x4 transform)
        {
            transform = node.Local * transform;
            if (node.Geometry is { } geometry)
            {
                Box local = VertexBounds(geometry.Positions);
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? local.Min.X : local.Max.X,
                        (i & 2) == 0 ? local.Min.Y : local.Max.Y, (i & 4) == 0 ? local.Min.Z : local.Max.Z);
                    bounds = bounds.Include(Vector3.Transform(corner, transform));
                }
            }
            foreach (TownNode child in node.Children)
                Visit(child, transform);
        }
    }

    private static Box VertexBounds(Vector3[] positions)
    {
        Box bounds = Box.Empty;
        foreach (Vector3 position in positions)
            bounds = bounds.Include(position);
        return bounds;
    }

    private static Vector3 ReadRgb(JsonElement data, string name)
    {
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 3)
            throw new InvalidDataException($"Invalid RGB data on {name}.");
        Vector3 value = data.Vector();
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) ||
            value.X < 0 || value.Y < 0 || value.Z < 0)
            throw new InvalidDataException($"Invalid RGB data on {name}.");
        return value;
    }

    private static Vector3[] ReadVectors(JsonElement data)
    {
        if (data.GetArrayLength() % 3 != 0)
            throw new InvalidDataException("Malformed mesh coordinate array.");
        var result = new Vector3[data.GetArrayLength() / 3];
        var values = data.EnumerateArray();
        for (int i = 0; i < result.Length; i++)
        {
            values.MoveNext();
            float x = values.Current.GetSingle();
            values.MoveNext();
            float y = values.Current.GetSingle();
            values.MoveNext();
            result[i] = new(x, y, values.Current.GetSingle());
        }
        return result;
    }

    private static TownTexture ReadVacancyTexture()
    {
        const int Width = 128, Height = 48;
        var atlas = new PixelAtlas(Width, Height);
        // The original fixed "空車" artwork at (1799, 1216) in the station
        // atlas at Spectrum commit 912905d. These Brotli RGBA8 bytes already
        // include the station sign saturation and are copied after that pass.
        using Stream bytes = typeof(TownAdjustments).Assembly.GetManifestResourceStream("FoliaMachiAssets.TaxiVacancy.rgba.br")
            ?? throw new InvalidDataException("The station taxi vacancy texture is missing.");
        using var compressed = new BrotliStream(bytes, CompressionMode.Decompress);
        compressed.ReadExactly(atlas.Pixels);
        return new(atlas, [1, 0, 0, 0, 1, 0, 0, 0, 1], 1001, 1001, true);
    }

    [GeneratedRegex(@"^Taxi\d+/andon$", RegexOptions.CultureInvariant)]
    private static partial Regex TaxiFace();

    [GeneratedRegex(@"^(Stall[0-2]|PumpCar|KeiTruck)$", RegexOptions.CultureInvariant)]
    private static partial Regex ParkedCar();

    private readonly record struct DonorOperation(string Category, string Target, string[]? Parts = null, bool Individual = false);

    private readonly record struct Box(Vector3 Min, Vector3 Max)
    {
        internal static Box Empty => new(new(float.PositiveInfinity), new(float.NegativeInfinity));
        internal Vector3 Size => Max - Min;
        internal Vector3 Center => (Min + Max) * 0.5f;
        internal Box Include(Vector3 point) => new(Vector3.Min(Min, point), Vector3.Max(Max, point));
    }

    private sealed class Models(string directory)
    {
        private readonly Dictionary<string, TownNode> _templates = new(StringComparer.Ordinal);

        internal TownNode Create(string name)
        {
            if (!_templates.TryGetValue(name, out TownNode? template))
            {
                template = new TownNode("", "Group");
                using var source = File.OpenRead(Path.Combine(directory, name + ".json"));
                using JsonDocument batches = JsonDocument.Parse(source);
                foreach (JsonElement batch in batches.RootElement.EnumerateArray())
                    template.Add(ReadBatch(name, batch));
                _templates.Add(name, template);
            }
            return Clone(template);
        }

        private static TownNode ReadBatch(string name, JsonElement batch)
        {
            JsonElement material = batch.GetProperty("material");
            string label = material.GetProperty("name").GetString()!;
            int stride = batch.GetProperty("hasUv").GetBoolean() ? 8 : 6;
            float[] vertices = batch.GetProperty("vertices").Buffer<float>()!;
            if (vertices.Length == 0 || vertices.Length % stride != 0)
                throw new InvalidDataException($"Malformed Blender batch {name}/{label}.");
            int count = vertices.Length / stride;
            var positions = new Vector3[count];
            var normals = new Vector3[count];
            Vector2[]? uvs = stride == 8 ? new Vector2[count] : null;
            for (int i = 0, offset = 0; i < count; i++, offset += stride)
            {
                positions[i] = new(vertices[offset], vertices[offset + 1], vertices[offset + 2]);
                normals[i] = new(vertices[offset + 3], vertices[offset + 4], vertices[offset + 5]);
                if (uvs is not null)
                    uvs[i] = new(vertices[offset + 6], vertices[offset + 7]);
            }
            int[] indices = batch.GetProperty("indices").Buffer<int>()!;
            if (indices.Length == 0 || indices.Length % 3 != 0 || indices.Any(index => (uint)index >= positions.Length))
                throw new InvalidDataException($"Invalid indices in Blender batch {name}/{label}.");
            var geometry = new TownGeometry(positions, normals, uvs, null, indices, null, null);
            var kind = material.GetProperty("kind").GetByte();
            Vector2? cells = null;
            if (kind == 6)
            {
                Vector3 size = VertexBounds(positions).Size;
                if (size.Y <= 0)
                    throw new InvalidDataException($"Degenerate LED face in Blender batch {name}/{label}.");
                cells = new(SurfaceAtlas.Round(16d * size.X / size.Y), 16);
            }
            Vector3 color = ReadRgb(material.GetProperty("color"), label);
            Vector3? emission = material.TryGetProperty("emission", out JsonElement emitted) && emitted.ValueKind != JsonValueKind.Null
                ? ReadRgb(emitted, label) : null;
            var surface = new TownMaterial(label, color, null, null, material.Number("roughness"), material.Number("metalness"),
                false, false, false, cells, 0, 0, kind, emission);
            if (!batch.TryGetProperty("rollingAxle", out JsonElement axle))
                return Mesh($"{name}/{label}", geometry, surface, Vector3.Zero);

            Vector3 center = axle.Vector();
            if (name != "traffic" || center.X != 0 || !(center.Y is > .05f and < 2f) || !float.IsFinite(center.Z))
                throw new InvalidDataException($"Invalid rolling axle in {name}/{label}.");
            return new TownNode($"{name}/{label}", "Mesh") { Geometry = geometry, Material = surface, RollingAxle = center };
        }
    }
}
