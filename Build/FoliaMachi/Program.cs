using System.Buffers.Binary;
using FoliaMachiAssets;

try
{
    switch (args)
    {
        case ["pack-cyberpunk", string source, .. var destination] when destination.Length <= 1:
            string packed = destination.Length == 1 ? destination[0] :
                Path.Combine(FindRepository(), "External", "Folia", "Machi", "cyberpunk.machi.br");
            byte[] scene = File.ReadAllBytes(source);
            var layout = MachiFile.Layout.Parse(scene);
            if (layout.Width != 1 || layout.Height != 1)
                throw new InvalidDataException("Expected the Blender export with its placeholder texture.");
            // Reuse the towns' filtered aggregate, tile and masonry surfaces.
            var atlas = new PixelAtlas(2048, SurfaceAtlas.Rows);
            SurfaceAtlas.Bake(atlas);
            Array.Resize(ref scene, layout.AtlasOffset + atlas.Pixels.Length);
            BinaryPrimitives.WriteInt32LittleEndian(scene.AsSpan(12), atlas.Width);
            BinaryPrimitives.WriteInt32LittleEndian(scene.AsSpan(16), atlas.Height);
            atlas.Pixels.CopyTo(scene, layout.AtlasOffset);
            MachiFile.Write(packed, scene);
            Console.WriteLine($"Packed Night Shift to {packed} ({new FileInfo(packed).Length:N0} bytes).");
            return 0;
        case ["pack-cruise", .. var paths] when paths.Length <= 2:
            string input = paths.Length > 0 ? paths[0] : Path.Combine(FindRepository(), ".tools", "cruise-build", "cruise-raw");
            string output = paths.Length > 1 ? paths[1] : Path.Combine(FindRepository(), "External", "Folia", "Machi", "cruise.machi.br");
            CruisePacker.Pack(input, output);
            return 0;
        case ["sync-towns", string upstream, string donor, string models, .. var options]:
            bool preserve = false;
            string? chromium = null;
            string? root = null;
            for (int i = 0; i < options.Length; i++)
            {
                switch (options[i])
                {
                    case "--preserve-sign-atlas":
                        preserve = true;
                        break;
                    case "--output" when i + 1 < options.Length:
                        root = options[++i];
                        break;
                    case string browser when i == 0 && !browser.StartsWith('-'):
                        chromium = browser;
                        break;
                    default:
                        throw new ArgumentException($"Unknown town export option {options[i]}.");
                }
            }
            TownSync.Run(upstream, donor, models, chromium ?? FindChromium(upstream), root ?? FindRepository(), preserve);
            return 0;
        default:
            Console.Error.WriteLine("Usage: FoliaMachiAssets pack-cruise [Blender raw directory] [output.machi.br]");
            Console.Error.WriteLine("       FoliaMachiAssets pack-cyberpunk <Blender export.machi> [output.machi.br]");
            Console.Error.WriteLine("       FoliaMachiAssets sync-towns <folia-major checkout> <RainyCorner json> <Blender models> [Chromium executable] [--preserve-sign-atlas] [--output <directory>]");
            return 2;
    }
}
catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
    System.Text.Json.JsonException or ArgumentException or System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

static string FindRepository()
{
    foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "WinExSpectrumTest.csproj")))
                return directory.FullName;
    }
    throw new DirectoryNotFoundException("Run from the Spectrum checkout or specify the output path explicitly.");
}

static string FindChromium(string upstream)
{
    string? browsers = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
    if (browsers == "0")
        browsers = Path.Combine(upstream, "node_modules", "playwright-core", ".local-browsers");
    if (string.IsNullOrWhiteSpace(browsers))
    {
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        browsers = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright") :
            OperatingSystem.IsMacOS() ? Path.Combine(user, "Library", "Caches", "ms-playwright") : Path.Combine(user, ".cache", "ms-playwright");
    }
    if (Directory.Exists(browsers))
    {
        foreach (string folder in Directory.EnumerateDirectories(browsers, "chromium-*").OrderByDescending(path => path, StringComparer.Ordinal))
        foreach (string executable in Directory.EnumerateFiles(folder, OperatingSystem.IsWindows() ? "chrome.exe" : "chrome", SearchOption.AllDirectories))
            return executable;
    }
    if (!OperatingSystem.IsWindows())
        return "chromium";
    foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.LocalApplicationData })
    {
        string root = Environment.GetFolderPath(folder);
        foreach (string relative in new[] { "Microsoft/Edge/Application/msedge.exe", "Google/Chrome/Application/chrome.exe" })
        {
            string candidate = Path.Combine(root, relative);
            if (File.Exists(candidate))
                return candidate;
        }
    }
    throw new FileNotFoundException("Chromium was not found. Pass the path to its executable after the Blender model directory.");
}
