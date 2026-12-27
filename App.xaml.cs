using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Windows.System.UserProfile;
using WinExSpectrumTest.Audio;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinExSpectrumTest
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        internal static bool IsChineseLanguage { get; private set; }
        internal static string? PreferredLanguage { get; private set; }
        internal static string UiLanguage { get; private set; } = "en-US";
        public static MediaInfoService MediaInfoService { get; private set; } = new();
        private static VisualizerWindowManager? _windows;
        internal static Rendering.GpuShaderWarmup ShaderWarmup { get; } = new();
        private static SpectrumAnalyzer? _analyzer;

        // Keep service initialization after Program installs diagnostics.
        static App() { }

        /// <summary>
        /// Initializes XAML after Program has established diagnostics and single-instance ownership.
        /// </summary>
        public App()
        {
            StartupTiming.MarkAppCtorStart();
            UnhandledException += OnXamlUnhandledException;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Rendering.ShaderCompiler.ConfigureCacheDirectory(Rendering.GpuPipelineCache.ResolveCacheDirectory("ShaderCache"));
            try
            {
                // Replace the persisted en/zh override before XAML resolves any resources.
                var languages = GlobalizationPreferences.Languages;
                string language = SelectLanguage(languages);
                UiLanguage = language;
                PreferredLanguage = languages.Count > 0 ? languages[0] : null;
                IsChineseLanguage = languages.Count > 0 && languages[0].StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                if (Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride != language)
                    Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
            }
            catch (Exception error)
            {
                AppLog.Caught(error);
            }

            InitializeComponent();
            // Keep the UI dispatcher alive through asynchronous shutdown after the last HWND closes.
            DispatcherShutdownMode = Microsoft.UI.Xaml.DispatcherShutdownMode.OnExplicitShutdown;
            StartupTiming.MarkAppCtorEnd();
        }

        private static string SelectLanguage(System.Collections.Generic.IReadOnlyList<string> preferences)
        {
            foreach (string tag in preferences)
            {
                string? language = tag.Split('-', 2)[0].ToLowerInvariant() switch
                {
                    "zh" => "zh-CN",
                    "en" => "en-US",
                    "es" => "es-ES",
                    "fr" => "fr-FR",
                    "de" => "de-DE",
                    "ru" => "ru-RU",
                    "pt" => "pt-BR",
                    "ja" => "ja-JP",
                    _ => null
                };
                if (language != null) return language;
            }
            return "en-US";
        }

        private static void OnXamlUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            AppLog.Fatal("XAML unhandled exception", e.Exception, e.Message);
        }

        internal static void WriteCrashLog(string source, string message, Exception? exception,
            [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            if (exception != null) AppLog.Caught(exception, message == exception.Message ? source : $"{source}: {message}", member, file, line);
            else AppLog.Info($"{source}: {message}");
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected async override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupTask = completed.Task;
            try
            {
                await StartAsync();
            }
            catch (Exception error)
            {
                AppLog.Fatal("Application startup failed", error);
                Current_Exit(1);
            }
            finally { completed.SetResult(); }
        }

        private static Task? _startupTask;
        private static async Task ObserveInitialScanAsync(Task scan, string failure)
        {
            try { await scan.ConfigureAwait(false); }
            catch (Exception error) { AppLog.Caught(error, failure); }
        }

        private static async Task StartAsync()
        {
            StartupTiming.MarkStartAsyncBegin();
            AppLog.Info("Loading visualizer window settings.");
            var loadingStartup = DataJsonService.LoadStartupSnapshotAsync();
            var initializingPlugins = ObserveInitialScanAsync(Service.FoliaPlugins.FoliaModePluginService.Shared.InitializeAsync(),
                "Folia plugin initial scan failed.");
            var initializingScenes = ObserveInitialScanAsync(Service.RayscapeScenes.RayscapeSceneService.Shared.InitializeAsync(),
                "Rayscape initial scan failed.");
            // The window manager also resolves the selection when discovery completes.
            _ = ObserveInitialScanAsync(Service.SonicModes.SonicModeService.Shared.InitializeAsync(),
                "Sonic initial scan failed.");
            bool preview = FoliaPlaybackService.PreviewEnabled;
            // Media initialization runs on the worker pool. Starting it alongside
            // settings I/O lets the first effect replay the snapshot on activation.
            if (!preview) _ = MediaInfoService.InitializeAsync();
            _analyzer = new SpectrumAnalyzer(captureAudio: false);
            var snapshot = await loadingStartup;
            StartupTiming.MarkSettingsLoaded();
            if (IsExiting) return;
            var settings = snapshot.Windows;
            if (preview)
            {
                foreach (var profile in settings)
                {
                    profile.VisualEffect = "folia";
                    profile.WallpaperEnabled = false;
                }
            }

            bool needsCommunityPlugin = false;
            bool needsCommunityScene = false;
            bool hasGpuProfile = false;
            bool hasFoliaProfile = false;
            Model.AppSettings? rayscapeProfile = null;
            foreach (var profile in settings)
            {
                var descriptor = Effects.EffectRegistry.Resolve(profile.VisualEffect);
                if (descriptor.Host == Effects.EffectHost.Gpu || Effects.EffectRegistry.IsWallpaperScene(profile))
                {
                    hasGpuProfile = true;
                    if (descriptor.Id == Effects.Folia.FoliaGpuEffect.EffectId)
                        hasFoliaProfile = true;
                    if (rayscapeProfile is null && descriptor.Id == Effects.Rayscape.RayscapeGpuEffect.EffectId)
                        rayscapeProfile = profile;
                    if (descriptor.Id == Effects.Rayscape.RayscapeGpuEffect.EffectId)
                        needsCommunityScene |= Model.FoliaSettings.IsValidCommunityId(profile.FoliaMachiScene);
                }
                if (descriptor.Id == Effects.Folia.FoliaGpuEffect.EffectId
                    && Model.FoliaSettings.IsValidCommunityId(profile.RequestedFoliaLyricMode))
                {
                    needsCommunityPlugin = true;
                }
            }

            uint startupCapabilityMask = 0;
            bool autoMachiSr = false;
            foreach (var profile in settings)
            {
                var descriptor = Effects.EffectRegistry.Resolve(profile.VisualEffect);
                if (descriptor.Id == Effects.Rayscape.RayscapeGpuEffect.EffectId)
                {
                    var machiQuality = profile.EffectiveFoliaMachiGpuQuality;
                    if (machiQuality.AntiAliasing == Model.GpuQualitySettings.AutoSuperResolution)
                        autoMachiSr = true;
                    else if (machiQuality.IsTemporal)
                        startupCapabilityMask |= Rendering.TemporalReconstruction.CapabilityBit(
                            Rendering.GpuSceneOptions.FromQuality(machiQuality, 0).Mode);
                }
                else if (descriptor.Id == Effects.Sonic.SonicTopographyEffect.EffectId)
                {
                    var sonicOptions = Rendering.GpuSceneOptions.FromQuality(profile.GpuQuality, 0);
                    startupCapabilityMask |= Rendering.TemporalReconstruction.CapabilityBit(sonicOptions.Mode);
                }
            }

            Func<Vortice.Direct3D12.ID3D12Device, System.Threading.CancellationToken, Task>? foliaWarmup = hasFoliaProfile
                ? static (device, token) => Effects.Folia.FoliaGpuEffect.BeginStartupWarmup(device, token)
                : null;

            if (rayscapeProfile is not null)
            {
                var track = MediaInfoService.CurrentTrack;
                // External geometry is validated under the activation probe on the preparation worker.
                bool community = Model.FoliaSettings.IsValidCommunityId(rayscapeProfile.FoliaMachiScene);
                string sceneId = community ? rayscapeProfile.FoliaMachiScene :
                    Effects.Folia.FoliaMachi.ResolveSceneId(rayscapeProfile.FoliaMachiScene, track.Title, track.Artist);
                if (!community) Effects.Folia.FoliaMachi.Preload(sceneId);
                var hint = new Rendering.MachiStartupHint(
                    sceneId,
                    rayscapeProfile.FoliaMachiDenoiser,
                    rayscapeProfile.FoliaMachiSamplesPerPixel,
                    rayscapeProfile.EffectiveFoliaMachiGpuQuality.IsTemporal,
                    rayscapeProfile.FoliaMachiBloom);
                _ = ShaderWarmup.Start(Effects.EffectHost.Gpu, hint,
                    static (device, startupHint, token) => Effects.Folia.MachiDxrBackend.BeginStartupWarmup(device, startupHint, token),
                    capabilityProbeMask: startupCapabilityMask,
                    autoMachiSr: autoMachiSr,
                    foliaWarmup: foliaWarmup);
            }
            else if (hasGpuProfile)
            {
                _ = ShaderWarmup.Start(Effects.EffectHost.Gpu,
                    capabilityProbeMask: startupCapabilityMask,
                    autoMachiSr: autoMachiSr,
                    foliaWarmup: foliaWarmup);
            }

            if (needsCommunityPlugin || needsCommunityScene)
            {
                StartupTiming.MarkPluginWaitStart();
                using var delayCts = new System.Threading.CancellationTokenSource();
                Task delay = Task.Delay(2000, delayCts.Token);
                Task scans = needsCommunityPlugin && needsCommunityScene
                    ? Task.WhenAll(initializingPlugins, initializingScenes)
                    : needsCommunityPlugin ? initializingPlugins : initializingScenes;
                Task winner = await Task.WhenAny(scans, delay);
                bool timedOut = ReferenceEquals(winner, delay);
                if (!timedOut) delayCts.Cancel();
                StartupTiming.MarkPluginWaitEnd(waited: true, timedOut: timedOut);
            }
            else
            {
                StartupTiming.MarkPluginWaitEnd(waited: false, timedOut: false);
            }
            if (IsExiting) return;

            var pluginCatalog = Service.FoliaPlugins.FoliaModePluginService.Shared.Current;
            foreach (var profile in settings)
            {
                profile.ResolveFoliaSelection(pluginCatalog);
                profile.ResolveRayscapeSelection(Service.RayscapeScenes.RayscapeSceneService.Shared.Current);
                profile.ResolveSonicSelection(Service.SonicModes.SonicModeService.Shared.Current);
            }

            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var windows = new VisualizerWindowManager(dispatcher, _analyzer);
            _windows = windows;
            await windows.RestoreAsync(settings, snapshot.Shortcuts);
            if (IsExiting) return;
            if (!hasGpuProfile)
                ShaderWarmup.ScheduleDelayedSweep(TimeSpan.FromSeconds(4));

            DispatcherQueueHandler showExisting = windows.ShowFromActivation;
            Program.Instance?.Listen(() =>
            {
                if (!dispatcher.TryEnqueue(showExisting))
                    AppLog.Info("Activation was rejected because the UI dispatcher is stopping.");
            });
            AppLog.Info($"Restored {windows.OpenWindows.Count} visualizer window(s).");
        }

        private static Task? _exitTask;
        private static bool _isExiting;
        internal static bool IsExiting => _isExiting;
        public static void Current_Exit() => Current_Exit(0);
        private static void Current_Exit(int exitCode)
        {
            if (_isExiting) return;
            _isExiting = true;
            Rendering.GpuPipelineCache.BeginProcessExit();
            _exitTask = ExitAsync(exitCode);
        }

        private static async Task ExitAsync(int exitCode)
        {
            long exitStarted = Stopwatch.GetTimestamp();
            var (pipelineTicksBefore, pipelineCountBefore) = Rendering.GpuPipelineCache.ReleaseStats;
            double windowsMs = 0;
            double audioMs = 0;
            double shaderCacheWaitMs = 0;
            double warmupWaitMs = 0;
            double mediaMs = 0;
            AppLog.Info($"Application shutdown requested; exitCode={exitCode}.");
            try { Program.Instance?.BeginShutdown(); }
            catch (Exception error) { AppLog.Caught(error, "Single-instance handover"); }
            Task hideTray = _windows?.BeginShutdownAsync() ?? Task.CompletedTask;
            // Startup may still be restoring settings or windows.
            if (_startupTask != null) await _startupTask;
            await hideTray;
            Task warmupShutdown = CleanupAsync("Shader warmup shutdown", ShaderWarmup.StopAsync);
            Task shaderMaintenance = CleanupAsync("Shader cache shutdown", Rendering.ShaderCacheMaintenance.StopAsync);
            if (_windows is { } windows)
            {
                long stageStart = Stopwatch.GetTimestamp();
                await CleanupAsync("Window shutdown", windows.StopAsync);
                windowsMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
            }
            // Window disposal requests cancellation. Drain interpreter jobs and
            // private AppContainer profiles before Environment.Exit ends their threads.
            await CleanupAsync("SceneScript shutdown", WallpaperScriptSession.StopAsync);
            // Drain the scene worker before handing over the shared probe files to a waiting launch.
            try { await Service.RayscapeScenes.RayscapeSceneService.Shared.DisposeAsync(); }
            catch (Exception error) { AppLog.Caught(error, "Rayscape scene service shutdown failed."); }
            try { await Service.SonicModes.SonicModeService.Shared.DisposeAsync(); }
            catch (Exception error) { AppLog.Caught(error, "Sonic mode service shutdown failed."); }
            try { Program.Instance?.Dispose(); }
            catch (Exception error) { AppLog.Caught(error, "Single-instance shutdown"); }
            if (_analyzer is { } analyzer)
            {
                long stageStart = Stopwatch.GetTimestamp();
                await CleanupAsync("Audio shutdown", analyzer.StopAsync);
                try { analyzer.Dispose(); }
                catch (Exception error) { AppLog.Caught(error, "Audio disposal"); }
                audioMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
            }
            {
                long stageStart = Stopwatch.GetTimestamp();
                await shaderMaintenance;
                shaderCacheWaitMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
            }
            {
                long stageStart = Stopwatch.GetTimestamp();
                await warmupShutdown;
                warmupWaitMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
            }
            {
                long stageStart = Stopwatch.GetTimestamp();
                try { await MediaInfoService.StopAsync(); }
                catch (Exception ex) { WriteCrashLog("Media shutdown", ex.Message, ex); }
                mediaMs = Stopwatch.GetElapsedTime(stageStart).TotalMilliseconds;
            }
            try { await Service.FoliaPlugins.FoliaModePluginService.Shared.DisposeAsync(); }
            catch (Exception error) { AppLog.Caught(error, "Folia mode plugin service shutdown failed."); }
            try { Effects.Folia.FoliaPlanCache.Clear(); }
            catch (Exception error) { AppLog.Caught(error, "Folia plan cache cleanup failed."); }
            try { Effects.Folia.FoliaPendoloMesh.Clear(); }
            catch (Exception error) { AppLog.Caught(error, "Folia mesh cache cleanup failed."); }
            try { Effects.Folia.FoliaGlyphCache.ClearMemory(); }
            catch (Exception error) { AppLog.Caught(error, "Folia glyph cache cleanup failed."); }
            try { Effects.Folia.FoliaMachi.ClearPreload(); }
            catch (Exception error) { AppLog.Caught(error, "Folia Machi preload cleanup failed."); }
            var (pipelineTicksAfter, pipelineCountAfter) = Rendering.GpuPipelineCache.ReleaseStats;
            double pipelineReleaseMs = Stopwatch.GetElapsedTime(0, Math.Max(0, pipelineTicksAfter - pipelineTicksBefore)).TotalMilliseconds;
            long pipelineReleaseCount = Math.Max(0, pipelineCountAfter - pipelineCountBefore);
            double totalMs = Stopwatch.GetElapsedTime(exitStarted).TotalMilliseconds;
            AppLog.Info(FormattableString.Invariant(
                $"Application shutdown completed: total={totalMs:F1}ms, windows={windowsMs:F1}ms, pipelineRelease={pipelineReleaseMs:F1}ms ({pipelineReleaseCount} PSOs), audio={audioMs:F1}ms, shaderCacheWait={shaderCacheWaitMs:F1}ms, warmupWait={warmupWaitMs:F1}ms, media={mediaMs:F1}ms."));
            StartupTiming.FlushIfPending();
            await Task.Run(AppLog.Shutdown);
            Environment.Exit(exitCode);
        }

        private static async Task CleanupAsync(string source, Func<Task> cleanup)
        {
            try { await cleanup(); }
            catch (Exception error) { AppLog.Caught(error, source); }
        }
    }
}
