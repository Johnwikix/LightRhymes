using System;
using WinExSpectrumTest.Model;

namespace WinExSpectrumTest.Service.FoliaPlugins;

/// <summary>Resolved effective state for a window's requested Folia lyric mode.</summary>
internal sealed record FoliaPluginSelection(
    string RequestedId,
    string EffectiveId,
    FoliaModeId ModeId,
    FoliaPluginSelectionStatus Status,
    FoliaPluginDefinition? Plugin,
    long ActivationId,
    string? Diagnostic = null)
{
    internal static FoliaPluginSelection Resolve(string? requestedId, FoliaPluginCatalog catalog, long activationId)
    {
        string normalized = FoliaSettings.NormalizeLyricMode(requestedId);
        if (FoliaSettings.TryGetBuiltIn(normalized, out var builtIn))
        {
            return new FoliaPluginSelection(normalized, normalized, builtIn.ModeId,
                FoliaPluginSelectionStatus.BuiltIn, null, activationId);
        }

        if (!FoliaSettings.IsValidCommunityId(normalized))
        {
            return new FoliaPluginSelection(FoliaSettings.DefaultLyricMode, FoliaSettings.DefaultLyricMode,
                FoliaModeId.Wenflash, FoliaPluginSelectionStatus.BuiltIn, null, activationId);
        }

        if (!catalog.InitialScanCompleted)
        {
            return new FoliaPluginSelection(normalized, FoliaSettings.DefaultLyricMode,
                FoliaModeId.Wenflash, FoliaPluginSelectionStatus.Discovering, null, activationId);
        }

        if (!catalog.TryGet(normalized, out var plugin) || plugin is null)
        {
            return new FoliaPluginSelection(normalized, FoliaSettings.DefaultLyricMode,
                FoliaModeId.Wenflash, FoliaPluginSelectionStatus.Missing, null, activationId);
        }

        return plugin.Status switch
        {
            FoliaPluginStatus.Ready => new FoliaPluginSelection(
                normalized, normalized, FoliaModeId.Community,
                FoliaPluginSelectionStatus.Active, plugin, activationId),

            FoliaPluginStatus.Quarantined => new FoliaPluginSelection(
                normalized, FoliaSettings.DefaultLyricMode, FoliaModeId.Wenflash,
                FoliaPluginSelectionStatus.Quarantined, plugin, activationId, FirstDiag(plugin)),

            FoliaPluginStatus.Incompatible => new FoliaPluginSelection(
                normalized, FoliaSettings.DefaultLyricMode, FoliaModeId.Wenflash,
                FoliaPluginSelectionStatus.Incompatible, plugin, activationId, FirstDiag(plugin)),

            _ => new FoliaPluginSelection(
                normalized, FoliaSettings.DefaultLyricMode, FoliaModeId.Wenflash,
                FoliaPluginSelectionStatus.Invalid, plugin, activationId, FirstDiag(plugin))
        };
    }

    private static string? FirstDiag(FoliaPluginDefinition plugin)
    {
        if (plugin.Diagnostics.Count == 0) return null;
        var d = plugin.Diagnostics[0];
        return d.Line > 0 ? $"{d.File}({d.Line},{d.Column}): {d.Message}" : $"{d.File}: {d.Message}";
    }
}
