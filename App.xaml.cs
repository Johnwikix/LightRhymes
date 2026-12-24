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
            UnhandledException += OnXamlUnhandledException;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Rendering.ShaderCompiler.ConfigureCacheDirectory(Rendering.GpuPipelineCache.ResolveCacheDirectory("ShaderCache"));
            try
            {
                // Replace the persisted en/zh override before XAML resolves any resources.
                var languages = GlobalizationPreferences.Languages;
                string language = SelectLanguage(languages);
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
        private static async Task StartAsync()
        {
            AppLog.Info("Loading visualizer window settings.");
            var loadingSettings = DataJsonService.LoadWindowSettingsAsync();
            var initializingPlugins = Service.FoliaPlugins.FoliaModePluginService.Shared.InitializeAsync();
            bool preview = FoliaPlaybackService.PreviewEnabled;
            // Media initialization runs on the worker pool. Starting it alongside
            // settings I/O lets the first effect replay the snapshot on activation.
            if (!preview) _ = MediaInfoService.InitializeAsync();
            _analyzer = new SpectrumAnalyzer(captureAudio: false);
            var settings = await loadingSettings;
            await Task.WhenAny(initializingPlugins, Task.Delay(2000));
            if (IsExiting) return;
            var pluginCatalog = Service.FoliaPlugins.FoliaModePluginService.Shared.Current;
            foreach (var profile in settings)
                profile.ResolveFoliaSelection(pluginCatalog);
            if (preview)
            {
                foreach (var profile in settings)
                {
                    profile.VisualEffect = "folia";
                    profile.WallpaperEnabled = false;
                }
            }
            if (settings.Count > 0)
            {
                var descriptor = Effects.EffectRegistry.Resolve(settings[0].VisualEffect);
                if (descriptor.Id == Effects.Rayscape.RayscapeGpuEffect.EffectId)
                {
                    string sceneId = Effects.Folia.FoliaMachi.ResolveSceneId(settings[0].FoliaMachiScene, Effects.Folia.FoliaSong.Empty);
                    Effects.Folia.FoliaMachi.Preload(sceneId);
                    var hint = new Rendering.MachiStartupHint(
                        sceneId,
                        settings[0].FoliaMachiDenoiser,
                        settings[0].FoliaMachiSamplesPerPixel,
                        settings[0].EffectiveFoliaMachiGpuQuality.IsTemporal,
                        settings[0].FoliaMachiBloom);
                    _ = ShaderWarmup.Start(descriptor.Host, hint,
                        static (device, startupHint) => Effects.Folia.MachiDxrBackend.BeginStartupWarmup(device, startupHint));
                }
                else
                {
                    _ = ShaderWarmup.Start(descriptor.Host);
                }
            }

            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var windows = new VisualizerWindowManager(dispatcher, _analyzer);
            _windows = windows;
            await windows.RestoreAsync(settings);
            if (IsExiting) return;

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
            // The owning STA has now flushed the window profiles and detached
            // wallpaper hosts and shortcuts. A waiting launch can safely restore.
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
