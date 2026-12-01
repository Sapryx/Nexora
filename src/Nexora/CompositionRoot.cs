using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Core.Input;
using Core.Integrations;
using Core.Library;
using Core.Logging;
using Core.Playback;
using Core.Playback.Loudness;
using Core.Playlists;
using Core.Storage;
using Core.Storage.Tags;
using Core.Tracks.Identification;
using DiscordRPC.IO;
using LibVLCSharp.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nexora.Animations;
using Nexora.Input;
using Nexora.Logging;
using Nexora.Media;
using Nexora.Render;
using Nexora.Theme.Resources;
using Nexora.Threading;
using Nexora.ViewModels;
using Nexora.Views;

namespace Nexora;

public static class CompositionRoot
{
    private static readonly string AppDataDirectory = Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        ),
        "Nexora"
    );

    private static readonly string CacheDirectory = Path.Combine(
        OsCacheDirectory.Choose(
            OperatingSystem.IsWindows(),
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify
            ),
            Environment.GetEnvironmentVariable("XDG_CACHE_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        ),
        "Nexora"
    );

    private static readonly string VolumeFilePath = Path.Combine(AppDataDirectory, "volume.txt");
    private static readonly TimeSpan SeekThrottleInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan CoverShowDelay = TimeSpan.FromMilliseconds(150);
    private const int MaxConcurrentCoverLoads = 4;
#if DEBUG
    private static readonly string? AnimationsFilePath = null;
#else
    private static readonly string? AnimationsFilePath = Path.Combine(AppDataDirectory, "animations.json");
#endif

    private static readonly bool IsWaylandSession =
        OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != null;

    public static void Run(string[] args)
    {
        using var loggerFactory = LoggingInitializer.Initialize(args);
        var crashLogger = new CrashLogger(loggerFactory);
        crashLogger.Register();

        var builder = new ServiceCollection();
        builder.AddSingleton(loggerFactory);
        builder.AddLogging();
        Configure(builder);
        var provider = builder.BuildServiceProvider();

        BuildAvaloniaApp(() => CreateApp(loggerFactory, () => Start(provider)))
            .AfterSetup(_ => crashLogger.RegisterUiThread(provider.GetRequiredService<IUiDispatcher>()))
            .StartWithClassicDesktopLifetime(args);
        provider.GetRequiredService<ThumbnailGenerator>().Dispose();
    }

    public static AppBuilder BuildDesignerApp()
    {
        return BuildAvaloniaApp(() => CreateApp(NullLoggerFactory.Instance, () => new MainWindow())).LogToTrace();
    }

    public static void LoadAnimationResources(ILoggerFactory loggerFactory)
    {
        var loader = new AnimationSettingsLoader(
            ReadDefaultAnimationSettings(),
            AnimationsFilePath,
            loggerFactory.CreateLogger<AnimationSettingsLoader>()
        );
        var factory = new AnimationResourceFactory(loggerFactory.CreateLogger<AnimationResourceFactory>());
        AnimationResources.Entries = factory.Create(loader.Load(), loader.LoadDefaults());
    }

    public static void Configure(ServiceCollection builder)
    {
        builder.AddSingleton(provider => new EnvironmentLogger(
            provider.GetRequiredService<ILogger<EnvironmentLogger>>(),
            IsWaylandSession
        ));
        builder.AddSingleton<LibVlcLogForwarder>();
        builder.AddSingleton(provider => CreateLibVlc(provider.GetRequiredService<LibVlcLogForwarder>()));
        builder.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        builder.AddSingleton(TimeProvider.System);
        builder.AddTransient(provider => new Throttler(
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IUiDispatcher>(),
            SeekThrottleInterval
        ));
        builder.AddSingleton<TrackControlVmRegistry>();
        builder.AddSingleton<ITrackLoader, FileTrackLoader>();
        builder.AddSingleton<
            IDegreeOfParallelismProvider<FileTrackLoader>,
            FileTrackLoaderDegreeOfParallelismProvider
        >();
        builder.AddSingleton<ISupportedAudioFormatsProvider, SupportedAudioFormatsProvider>();
        builder.AddSingleton<IMusicDirectoryProvider, MusicDirectoryProvider>();
        builder.AddSingleton<IMetadataLoader, TagLibMetadataLoader>();
        builder.AddSingleton<IMetadataSaver, TagLibMetadataSaver>();
        builder.AddSingleton<ILoudnessAnalyzer, VlcLoudnessAnalyzer>();
        builder.AddSingleton<LoudnessScanner>();
        builder.AddSingleton<
            IDegreeOfParallelismProvider<LoudnessScanner>,
            LoudnessScannerDegreeOfParallelismProvider
        >();
        builder.AddSingleton<TrackTagWriter>();
        builder.AddSingleton<ITrackCoverLoader, TagLibTrackCoverLoader>();
        builder.AddSingleton(_ => new HttpClient());
        builder.AddSingleton<IAudioFingerprintProvider, FpcalcAudioFingerprintProvider>();
        builder.AddSingleton<IMusicBrainzTrackLookup>(provider => new MusicBrainzTrackLookup(
            provider.GetRequiredService<ILogger<MusicBrainzTrackLookup>>(),
            provider.GetRequiredService<IAudioFingerprintProvider>(),
            provider.GetRequiredService<HttpClient>(),
            provider.GetRequiredService<TimeProvider>(),
            Environment.GetEnvironmentVariable("NEXORA_ACOUSTID_APP_KEY"),
            Environment.GetEnvironmentVariable("NEXORA_ACOUSTID_USER_KEY")
        ));
        builder.AddSingleton<INamedPipeClient, ManagedNamedPipeClient>();
        builder.AddSingleton<IDiscordClient, DiscordRpcClientAdapter>();
        builder.AddSingleton<IRichPresenceService, DiscordRichPresenceService>();
        builder.AddSingleton<IMediaEngine, VlcMediaEngine>();
        builder.AddSingleton<IAudioPlayer, AudioPlayer>();
        builder.AddSingleton<IVolumeStorage>(provider => new FileVolumeStorage(
            VolumeFilePath,
            provider.GetRequiredService<ILogger<FileVolumeStorage>>()
        ));
        builder.AddSingleton<RenderScaleProvider>();
        builder.AddSingleton<IRenderScaleProvider>(provider => provider.GetRequiredService<RenderScaleProvider>());
        builder.AddSingleton<IThumbnailStore>(provider => new ThumbnailStore(
            CacheDirectory,
            provider.GetRequiredService<ILogger<ThumbnailStore>>()
        ));
        builder.AddSingleton<ICoverCache, CoverCache>();
        builder.AddSingleton<CoverMemoryBudget>();
        builder.AddSingleton<ThumbnailGenerator>();
        builder.AddSingleton(provider => new CoverLoadQueue(
            provider.GetRequiredService<ICoverCache>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IUiDispatcher>(),
            CoverShowDelay,
            MaxConcurrentCoverLoads
        ));
        builder.AddSingleton<MusicLibrary>();
        builder.AddSingleton<PlaybackQueue>();
        builder.AddSingleton<KeyboardLayoutTranslator>();

        if(OperatingSystem.IsWindows())
        {
            builder.AddSingleton<IKeyboardLayoutProvider, WindowsKeyboardLayoutProvider>();
        }
        else if(IsWaylandSession)
        {
            builder.AddSingleton<IKeyboardLayoutProvider, WaylandKeyboardLayoutProvider>();
        }
        else
        {
            builder.AddSingleton<IKeyboardLayoutProvider, UnsupportedKeyboardLayoutProvider>();
        }

        builder.AddSingleton<MainWindowVm>();
        builder.AddSingleton<SearchBarVm>();
        builder.AddSingleton<PlaybackVm>();
        builder.AddSingleton<QueueVm>();
        builder.AddSingleton<TrackEditorVm>();
        builder.AddSingleton<CoverViewerVm>();
    }

    private static App CreateApp(ILoggerFactory loggerFactory, Func<Window> start)
    {
        return new App()
        {
            LoadResources = () => LoadAnimationResources(loggerFactory),
            Start = start
        };
    }

    private static AppBuilder BuildAvaloniaApp(Func<App> createApp)
    {
        var builder = AppBuilder.Configure(createApp).UsePlatformDetect();

        if(IsWaylandSession)
        {
            builder = builder.UseWayland();
        }

        return builder
#if DEBUG
            .WithDeveloperTools()
#endif
            .With(new SkiaOptions() { UseOpacitySaveLayer = true })
            .WithInterFont();
    }

    private static string ReadDefaultAnimationSettings()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Nexora/Assets/animations.json"));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static Window Start(ServiceProvider provider)
    {
        provider.GetRequiredService<EnvironmentLogger>().Log();

        var mainWindowVm = provider.GetRequiredService<MainWindowVm>();
        mainWindowVm.Initialize();

        bool showWindowControls = !OperatingSystem.IsLinux()
            || !TilingWindowManager.IsPresent(Environment.GetEnvironmentVariable);
        var mainWindow = new MainWindow(showWindowControls)
        {
            DataContext = mainWindowVm
        };
        provider.GetRequiredService<RenderScaleProvider>().Track(mainWindow);
        provider.GetRequiredService<ThumbnailGenerator>().Start();
        _ = provider.GetRequiredService<MusicLibrary>().LoadAsync();
        provider.GetRequiredService<IRichPresenceService>().Initialize();
        LibVLCSharp.Shared.Core.Initialize();

        return mainWindow;
    }

    private static LibVLC CreateLibVlc(LibVlcLogForwarder logForwarder)
    {
        var vlc = new LibVLC("--no-video");
        vlc.Log += (_, e) => logForwarder.Forward(e.Level, e.Module, e.Message);

        return vlc;
    }
}
