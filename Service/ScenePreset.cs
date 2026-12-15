using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service;

internal sealed record ScenePreset(int LightRhymesVersion, SaveSetting Scene, string? Name = null);
