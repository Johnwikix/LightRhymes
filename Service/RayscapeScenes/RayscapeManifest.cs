namespace WinExSpectrumTest.Service.RayscapeScenes;

// Published arrays are owned by the catalog. Never mutate them in a window or render worker.
internal sealed class RayscapeManifest
{
    public int FormatVersion { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string Version { get; init; } = "";
    public RayscapeCamera Camera { get; init; } = new();
    public RayscapeWeather Weather { get; init; } = new();
    public float BoardAspect { get; init; } = 2.5f;
    public float TranslationAspect { get; init; } = 10;
    public RayscapeActor[] Actors { get; init; } = [];
    public RayscapeParameter[] Parameters { get; init; } = [];
}

internal sealed class RayscapeCamera
{
    public float[] Eye { get; init; } = [];
    public float[] Target { get; init; } = [];
    public float Sweep { get; init; }
    public float Period { get; init; } = 32;
    public float Lens { get; init; } = 55;
}

internal sealed class RayscapeWeather
{
    public float Half { get; init; } = 18;
    public float GroundY { get; init; }
    public float WindYaw { get; init; } = 0.15f;
    public float WindSlant { get; init; } = 0.15f;
    public float[][] Roofs { get; init; } = [];
    public float[][] Steam { get; init; } = [];
}

internal sealed class RayscapeActor
{
    public string Name { get; init; } = "";
    public float Speed { get; init; }
    public float Amplitude { get; init; }
    public int Band { get; init; } = -1;
}

internal sealed class RayscapeParameter
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public required float Min { get; init; }
    public required float Max { get; init; }
    public required float Step { get; init; }
    public required float Default { get; init; }
}
