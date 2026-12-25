using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using ApplicationData = Windows.Storage.ApplicationData;

namespace WinExSpectrumTest.Service;

/// <summary>Centralizes persistent per-user directories under Documents\LightRhymes and one-time legacy migration.</summary>
internal static class UserDataPaths
{
    internal const string AppFolderName = "LightRhymes";
    private const string MigrationStateFileName = ".storage-migration";
    private const string SettingsScope = "settings";
    private const string PresetsScope = "presets";
    private const string MyLyricsScope = "mylyrics";
    private const string LogsScope = "logs";

    private static readonly Lock MigrationGate = new();
    private static readonly HashSet<string> CompletedScopes = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsPreviewMode => Environment.GetEnvironmentVariable("SPECTRUM_FOLIA_PREVIEW") == "1";

    internal static string RootDirectory => ResolveRootDirectory();
    internal static string SettingsDirectory => Path.Combine(RootDirectory, "Settings");
    internal static string PresetsDirectory => Path.Combine(RootDirectory, "Presets");
    internal static string MyLyricsDirectory => Path.Combine(RootDirectory, "MyLyrics");
    internal static string PluginsDirectory => Path.Combine(RootDirectory, "Plugins");
    internal static string FoliaModesDirectory => Path.Combine(PluginsDirectory, "FoliaModes");
    internal static string RayscapeScenesDirectory => Path.Combine(PluginsDirectory, "RayscapeScenes");
    internal static string SonicModesDirectory => Path.Combine(PluginsDirectory, "SonicModes");
    internal static string LogsDirectory => Path.Combine(RootDirectory, "Logs");

    internal static void EnsurePluginDirectory(string directory)
    {
        // Check the shared parent before creating anything through a possible junction.
        string parent = Directory.GetParent(directory)?.FullName
            ?? throw new IOException("Expected a plugin category under Plugins.");
        EnsurePlainDirectory(parent);
        EnsurePlainDirectory(directory);

        static void EnsurePlainDirectory(string path)
        {
            var info = Directory.CreateDirectory(path);
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException($"Expected a plugin directory without links or junctions at {path}.");
        }
    }

    internal static string UnpackagedFallbackLogsDirectory
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "SpectrumVisualization", "Logs")
                : Path.Combine(AppContext.BaseDirectory, "Logs");
        }
    }

    internal static string? TryGetLocalFolder()
    {
        try
        {
            string path = ApplicationData.Current.LocalFolder.Path;
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            return null;
        }
    }

    private static string ResolveRootDirectory()
    {
        if (IsPreviewMode)
            return Path.Combine(AppContext.BaseDirectory, "FoliaPreviewData");

        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents) && Path.IsPathFullyQualified(documents))
            return Path.Combine(documents, AppFolderName);

        if (TryGetLocalFolder() is { } localFolder)
            return localFolder;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData) && Path.IsPathFullyQualified(localAppData))
            return Path.Combine(localAppData, AppFolderName);

        return AppContext.BaseDirectory;
    }

    private static string? GetLegacyLocalAppDataSubfolder(string folderName)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? null
            : Path.Combine(localAppData, AppFolderName, folderName);
    }

    internal static string ResolveSettingsDirectory()
    {
        if (IsPreviewMode)
            return AppContext.BaseDirectory;

        string target = SettingsDirectory;
        string? legacy = TryGetLocalFolder();
        if (legacy is null || PathsEqual(target, legacy))
            return target;

        string stateFile = Path.Combine(target, MigrationStateFileName);
        lock (MigrationGate)
        {
            if (CompletedScopes.Contains(SettingsScope))
                return target;

            // Existing Documents settings win outright (for example after uninstall and reinstall).
            if (HasSessionFile(Path.Combine(target, "Windows")))
            {
                CompletedScopes.Add(SettingsScope);
                return target;
            }

            if (!HasLegacySettings(legacy))
            {
                CompletedScopes.Add(SettingsScope);
                return target;
            }

            if (IsScopeMarkedComplete(stateFile, SettingsScope))
            {
                CompletedScopes.Add(SettingsScope);
                return target;
            }

            MigrationResult result = MigrateSettingsFiles(legacy, target);
            if (result.DestinationUnavailable)
            {
                // Keep reading and writing the existing package directory when Documents is blocked.
                return legacy;
            }

            if (result.Succeeded)
            {
                CompletedScopes.Add(SettingsScope);
                MarkScopeComplete(stateFile, SettingsScope);
                return target;
            }

            // Keep using the legacy directory if migration was incomplete, unless Documents already holds a session.
            return HasSessionFile(Path.Combine(target, "Windows")) ? target : legacy;
        }
    }

    internal static void EnsurePresetsMigrated()
    {
        if (IsPreviewMode) return;
        string? legacy = GetLegacyLocalAppDataSubfolder("Presets");
        if (legacy is null) return;
        EnsureDirectoryMigrated(PresetsScope, legacy, PresetsDirectory, recursive: false);
    }

    internal static void EnsureMyLyricsMigrated()
    {
        if (IsPreviewMode) return;
        string? legacy = GetLegacyLocalAppDataSubfolder("MyLyrics");
        if (legacy is null) return;
        EnsureDirectoryMigrated(MyLyricsScope, legacy, MyLyricsDirectory, recursive: true);
    }

    internal static void EnsureLogsMigrated()
    {
        if (IsPreviewMode) return;
        string destination = LogsDirectory;
        string? localFolder = TryGetLocalFolder();
        string[] sources = localFolder is not null
            ? [Path.Combine(localFolder, "Logs"), UnpackagedFallbackLogsDirectory]
            : [UnpackagedFallbackLogsDirectory];

        string stateFile = Path.Combine(SettingsDirectory, MigrationStateFileName);
        lock (MigrationGate)
        {
            if (CompletedScopes.Contains(LogsScope)) return;

            bool anySourceHasFiles = false;
            foreach (string source in sources)
            {
                if (!PathsEqual(source, destination) && HasMigratableFiles(source, recursive: false))
                {
                    anySourceHasFiles = true;
                    break;
                }
            }

            if (!anySourceHasFiles || IsScopeMarkedComplete(stateFile, LogsScope))
            {
                CompletedScopes.Add(LogsScope);
                return;
            }

            bool allSucceeded = true;
            foreach (string source in sources)
            {
                if (PathsEqual(source, destination) || !HasMigratableFiles(source, recursive: false))
                    continue;
                MigrationResult result = MigrateDirectory(source, destination, recursive: false, deferSessionFiles: false);
                if (!result.Succeeded)
                    allSucceeded = false;
                if (result.DestinationUnavailable)
                    return;
            }

            if (allSucceeded)
            {
                CompletedScopes.Add(LogsScope);
                MarkScopeComplete(stateFile, LogsScope);
            }
        }
    }

    private static void EnsureDirectoryMigrated(string scope, string source, string destination, bool recursive)
    {
        if (PathsEqual(source, destination)) return;
        string stateFile = Path.Combine(SettingsDirectory, MigrationStateFileName);

        lock (MigrationGate)
        {
            if (CompletedScopes.Contains(scope)) return;
            if (!HasMigratableFiles(source, recursive) || IsScopeMarkedComplete(stateFile, scope))
            {
                CompletedScopes.Add(scope);
                return;
            }

            MigrationResult result = MigrateDirectory(source, destination, recursive, deferSessionFiles: false);
            if (result.Succeeded)
            {
                CompletedScopes.Add(scope);
                MarkScopeComplete(stateFile, scope);
            }
        }
    }

    internal static MigrationResult MigrateSettingsFiles(string legacyRoot, string targetSettingsRoot)
    {
        bool anyError = false;
        bool destinationUnavailable = false;
        int copied = 0;

        foreach (string fileName in new[] { "appsettings.json", "appsettings.json.bak" })
        {
            string sourceFile = Path.Combine(legacyRoot, fileName);
            if (!File.Exists(sourceFile)) continue;
            var outcome = CopyFileIfMissing(sourceFile, Path.Combine(targetSettingsRoot, fileName));
            if (outcome == CopyOutcome.Copied) copied++;
            else if (outcome == CopyOutcome.DestinationUnavailable) return new(false, true, copied);
            else if (outcome == CopyOutcome.Failed) anyError = true;
        }

        string legacyWindows = Path.Combine(legacyRoot, "Windows");
        if (Directory.Exists(legacyWindows))
        {
            MigrationResult windowsResult = MigrateDirectory(
                legacyWindows,
                Path.Combine(targetSettingsRoot, "Windows"),
                recursive: true,
                deferSessionFiles: true);
            copied += windowsResult.CopiedFiles;
            if (windowsResult.DestinationUnavailable) destinationUnavailable = true;
            if (!windowsResult.Succeeded) anyError = true;
        }

        return new(!anyError && !destinationUnavailable, destinationUnavailable, copied);
    }

    internal static MigrationResult MigrateDirectory(string sourceRoot, string destinationRoot, bool recursive, bool deferSessionFiles)
    {
        if (!Directory.Exists(sourceRoot))
            return new(true, false, 0);

        List<string> files;
        try
        {
            SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            files = Directory.EnumerateFiles(sourceRoot, "*", option)
                .Where(path => !IsTemporaryFile(path))
                .ToList();
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Enumerating legacy directory '{sourceRoot}' failed.");
            return new(false, false, 0);
        }

        if (files.Count == 0)
            return new(true, false, 0);

        if (deferSessionFiles)
        {
            // Publish session.json only after profile files have been copied so an interrupted migration retries cleanly.
            files.Sort(static (left, right) =>
            {
                bool leftSession = IsSessionFile(left);
                bool rightSession = IsSessionFile(right);
                if (leftSession == rightSession) return StringComparer.OrdinalIgnoreCase.Compare(left, right);
                return leftSession ? 1 : -1;
            });
        }

        try
        {
            Directory.CreateDirectory(destinationRoot);
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Creating user data directory '{destinationRoot}' failed.");
            return new(false, true, 0);
        }

        bool anyError = false;
        int copied = 0;
        foreach (string sourceFile in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, sourceFile);
            string destinationFile = Path.Combine(destinationRoot, relative);
            CopyOutcome outcome = CopyFileIfMissing(sourceFile, destinationFile);
            switch (outcome)
            {
                case CopyOutcome.Copied:
                    copied++;
                    break;
                case CopyOutcome.DestinationUnavailable:
                    return new(false, true, copied);
                case CopyOutcome.Failed:
                    anyError = true;
                    break;
            }
        }

        return new(!anyError, false, copied);
    }

    private static CopyOutcome CopyFileIfMissing(string sourceFile, string destinationFile)
    {
        if (File.Exists(destinationFile))
            return CopyOutcome.Skipped;

        string? destinationFolder = Path.GetDirectoryName(destinationFile);
        if (string.IsNullOrEmpty(destinationFolder))
            return CopyOutcome.Failed;

        try
        {
            Directory.CreateDirectory(destinationFolder);
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Creating directory '{destinationFolder}' failed.");
            return CopyOutcome.DestinationUnavailable;
        }

        string tempFile = $"{destinationFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourceFile);
            using (var source = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                try
                {
                    using var dest = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    source.CopyTo(dest);
                }
                catch (Exception ex) when (IsIoOrAccessError(ex))
                {
                    AppLog.Caught(ex, $"Writing temporary migrated file '{tempFile}' failed.");
                    return ex is UnauthorizedAccessException or SecurityException
                        ? CopyOutcome.DestinationUnavailable
                        : CopyOutcome.Failed;
                }
            }
            try { File.SetLastWriteTimeUtc(tempFile, lastWriteUtc); }
            catch (Exception ex) when (IsIoOrAccessError(ex)) { AppLog.Caught(ex); }
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Reading legacy file '{sourceFile}' failed.");
            TryDeleteTemp(tempFile);
            return CopyOutcome.Failed;
        }

        try
        {
            if (File.Exists(destinationFile))
                return CopyOutcome.Skipped;
            File.Move(tempFile, destinationFile, overwrite: false);
            return CopyOutcome.Copied;
        }
        catch (IOException) when (File.Exists(destinationFile))
        {
            return CopyOutcome.Skipped;
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Finalizing migrated file '{destinationFile}' failed.");
            return ex is UnauthorizedAccessException or SecurityException
                ? CopyOutcome.DestinationUnavailable
                : CopyOutcome.Failed;
        }
        finally
        {
            TryDeleteTemp(tempFile);
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex);
        }
    }

    private static bool HasSessionFile(string windowsDirectory) =>
        File.Exists(Path.Combine(windowsDirectory, "session.json"))
        || File.Exists(Path.Combine(windowsDirectory, "session.json.bak"));

    private static bool HasLegacySettings(string legacyRoot) =>
        File.Exists(Path.Combine(legacyRoot, "appsettings.json"))
        || File.Exists(Path.Combine(legacyRoot, "appsettings.json.bak"))
        || HasMigratableFiles(Path.Combine(legacyRoot, "Windows"), recursive: true);

    private static bool HasMigratableFiles(string directory, bool recursive)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return Directory.EnumerateFiles(directory, "*", option).Any(static path => !IsTemporaryFile(path));
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            return false;
        }
    }

    private static bool IsScopeMarkedComplete(string stateFile, string scope)
    {
        try
        {
            if (!File.Exists(stateFile)) return false;
            foreach (string line in File.ReadLines(stateFile, Encoding.UTF8))
                if (string.Equals(line.Trim(), scope, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            return false;
        }
    }

    private static void MarkScopeComplete(string stateFile, string scope)
    {
        try
        {
            string? folder = Path.GetDirectoryName(stateFile);
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(stateFile))
            {
                foreach (string line in File.ReadLines(stateFile, Encoding.UTF8))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0) existing.Add(trimmed);
                }
            }
            if (!existing.Add(scope)) return;
            string tempFile = $"{stateFile}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(tempFile, existing.Order(StringComparer.OrdinalIgnoreCase), new UTF8Encoding(false));
                File.Move(tempFile, stateFile, overwrite: true);
            }
            finally
            {
                TryDeleteTemp(tempFile);
            }
        }
        catch (Exception ex) when (IsIoOrAccessError(ex))
        {
            AppLog.Caught(ex, $"Recording migration completion for '{scope}' failed.");
        }
    }

    private static bool IsSessionFile(string path)
    {
        string name = Path.GetFileName(path);
        return string.Equals(name, "session.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "session.json.bak", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTemporaryFile(string path) =>
        path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsIoOrAccessError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException;

    private enum CopyOutcome
    {
        Skipped,
        Copied,
        Failed,
        DestinationUnavailable
    }

    internal readonly record struct MigrationResult(bool Succeeded, bool DestinationUnavailable, int CopiedFiles);
}
