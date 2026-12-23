using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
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
            bool preview = FoliaPlaybackService.PreviewEnabled;
            // Media initialization runs on the worker pool. Starting it alongside
            // settings I/O lets the first effect replay the snapshot on activation.
            if (!preview) _ = MediaInfoService.InitializeAsync();
            _analyzer = new SpectrumAnalyzer(captureAudio: false);
            var settings = await loadingSettings;
            if (IsExiting) return;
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
            _exitTask = ExitAsync(exitCode);
        }

        private static async Task ExitAsync(int exitCode)
        {
            AppLog.Info($"Application shutdown requested; exitCode={exitCode}.");
            // Release single-instance ownership on the owning STA thread before async teardown so a
            // relaunch during shutdown is not swallowed and dropped by the exiting instance.
            try { Program.Instance?.Dispose(); }
            catch (Exception error) { AppLog.Caught(error, "Single-instance shutdown"); }
            // Startup may still be restoring settings or windows.
            if (_startupTask != null) await _startupTask;
            Task warmupShutdown = CleanupAsync("Shader warmup shutdown", ShaderWarmup.StopAsync);
            Task shaderMaintenance = CleanupAsync("Shader cache shutdown", Rendering.ShaderCacheMaintenance.StopAsync);
            if (_windows is { } windows) await CleanupAsync("Window shutdown", windows.StopAsync);
            if (_analyzer is { } analyzer)
            {
                await CleanupAsync("Audio shutdown", analyzer.StopAsync);
                try { analyzer.Dispose(); }
                catch (Exception error) { AppLog.Caught(error, "Audio disposal"); }
            }
            await shaderMaintenance;
            await warmupShutdown;
            try { await MediaInfoService.StopAsync(); }
            catch (Exception ex) { WriteCrashLog("Media shutdown", ex.Message, ex); }
            try { Effects.Folia.FoliaPlanCache.Clear(); }
            catch (Exception error) { AppLog.Caught(error, "Folia plan cache cleanup failed."); }
            try { Effects.Folia.FoliaPendoloMesh.Clear(); }
            catch (Exception error) { AppLog.Caught(error, "Folia mesh cache cleanup failed."); }
            try { Effects.Folia.FoliaGlyphCache.ClearMemory(); }
            catch (Exception error) { AppLog.Caught(error, "Folia glyph cache cleanup failed."); }
            try { Effects.Folia.FoliaMachi.ClearPreload(); }
            catch (Exception error) { AppLog.Caught(error, "Folia Machi preload cleanup failed."); }
            AppLog.Info("Application shutdown completed.");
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
