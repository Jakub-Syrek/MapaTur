using MapaTur.App.Services;
using MapaTur.App.ViewModels;
using MapaTur.App.Views;
using MapaTur.Application.Climbing;
using MapaTur.Application.Location;
using MapaTur.Application.Maps;
using MapaTur.Application.Packaging;
using MapaTur.Application.Pois;
using MapaTur.Application.Roads;
using MapaTur.Application.Routing;
using MapaTur.Application.Terrain;
using MapaTur.Application.Tracks;
using MapaTur.Application.Trails;
using MapaTur.Infrastructure.Climbing;
using MapaTur.Infrastructure.Maps.MBTiles;
using MapaTur.Infrastructure.Packaging;
using MapaTur.Infrastructure.Pois;
using MapaTur.Infrastructure.Roads;
using MapaTur.Infrastructure.Routing;
using MapaTur.Infrastructure.Terrain;
using MapaTur.Infrastructure.Tracks;
using MapaTur.Infrastructure.Trails;
using MapaTur.Infrastructure.Trails.Overpass;

using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;

using Serilog;
using Serilog.Events;

using SkiaSharp.Views.Maui.Controls.Hosting;

namespace MapaTur.App;

/// <summary>
/// MAUI application bootstrap. Configures hosting, fonts, logging and the
/// dependency injection container.
/// </summary>
public static class MauiProgram
{
    /// <summary>
    /// Creates the configured <see cref="MauiApp"/> for the platform host.
    /// </summary>
    /// <returns>Configured MAUI app.</returns>
    public static MauiApp CreateMauiApp()
    {
        ConfigureSerilog();
        InitializeNativeSqlite();
        InstallUnhandledExceptionLogging();

        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseSkiaSharp()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if WINDOWS
        // Test-harness: MAPATUR_MAXIMIZE=1 startuje okno zmaksymalizowane, żeby sesja testowa
        // nie wymagała żadnego dotykania okna (por. HarnessDiag / MAPATUR_UI_SCRIPT).
        // Task #7: MAPATUR_RECORD_FRAME="4:5"|"9:16"|"WxH" — okno przycięte do kadru publikacji
        // (GameBar nagrywa dokładnie ten prostokąt, mniej pikseli = płynniej). Wygrywa z MAXIMIZE.
        string? recordFrame = Environment.GetEnvironmentVariable("MAPATUR_RECORD_FRAME");
        if (!string.IsNullOrWhiteSpace(recordFrame) || Environment.GetEnvironmentVariable("MAPATUR_MAXIMIZE") == "1")
        {
            builder.ConfigureLifecycleEvents(events => events.AddWindows(windows => windows.OnWindowCreated(native =>
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(native);
                Microsoft.UI.WindowId windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                // Optional harness placement, before activation. Never fall back to the primary
                // display when a specific test monitor was requested and has disappeared.
                if (Environment.GetEnvironmentVariable("MAPATUR_TEST_DISPLAY") is { Length: > 0 } bounds)
                {
                    string[] parts = bounds.Split(',');
                    var target = parts.Length == 4 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y)
                        ? Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
                            new Windows.Graphics.PointInt32(x + 1, y + 1), Microsoft.UI.Windowing.DisplayAreaFallback.None)
                        : null;
                    var r = target?.OuterBounds ?? default;
                    if (target is null || target.IsPrimary || $"{r.X},{r.Y},{r.Width},{r.Height}" != bounds)
                    {
                        Log.Warning("[Harness] Test display {Bounds} unavailable", bounds);
                        native.Close();
                        return;
                    }

                    appWindow.MoveAndResize(target.WorkArea);
                    Log.Information("[Harness] Test display {Bounds}", bounds);
                }

                if (!string.IsNullOrWhiteSpace(recordFrame)
                    && TryApplyRecordFrame(appWindow, windowId, recordFrame))
                {
                    return;
                }

                (appWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Maximize();
            })));
        }
#endif

        RegisterServices(builder.Services);

        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(dispose: true);

#if DEBUG
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }

    /// <summary>
    /// Runtime-adjustable Serilog level. Default Information; the Ustawienia "Szczegółowe logi" toggle
    /// flips it to Verbose for in-field diagnostics without a rebuild.
    /// </summary>
    public static readonly Serilog.Core.LoggingLevelSwitch LogLevelSwitch = new(LogEventLevel.Information);

#if WINDOWS
    /// <summary>
    /// Task #7: ustawia okno w kadr nagrywania (klient dokładnie wg RecordFramePlanner, wyśrodkowane
    /// w obszarze roboczym monitora). Wspólne dla env MAPATUR_RECORD_FRAME (start) i F11 (cykl w locie).
    /// Wymiary fizyczne px — AppWindow i GameBar mówią tym samym układem, DPI bez znaczenia.
    /// </summary>
    public static bool TryApplyRecordFrame(
        Microsoft.UI.Windowing.AppWindow appWindow, Microsoft.UI.WindowId windowId, string spec)
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        (int w, int h)? plan = MapaTur.Application.Diagnostics.RecordFramePlanner.Plan(spec, work.Width, work.Height);
        if (plan is null)
        {
            Serilog.Log.Warning("[RecordFrame] spec {Spec} nieczytelny albo nie mieści się w {W}x{H} — ignoruję",
                spec, work.Width, work.Height);
            return false;
        }

        (appWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Restore();
        appWindow.ResizeClient(new Windows.Graphics.SizeInt32(plan.Value.w, plan.Value.h));
        // Wyśrodkowanie po Resize (rozmiar OKNA = klient + ramka — bierzemy realny Size po zmianie).
        appWindow.Move(new Windows.Graphics.PointInt32(
            work.X + ((work.Width - appWindow.Size.Width) / 2),
            work.Y + Math.Max(0, (work.Height - appWindow.Size.Height) / 2)));
        Serilog.Log.Information("[RecordFrame] kadr {Spec} → klient {W}x{H} (obszar {AW}x{AH})",
            spec, plan.Value.w, plan.Value.h, work.Width, work.Height);
        return true;
    }
#endif

    private static void ConfigureSerilog()
    {
        // Write logs next to the exe so they're trivial to locate and immune to
        // FileSystem.AppDataDirectory quirks on unpackaged MAUI Windows apps.
        string logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");

        try
        {
            Directory.CreateDirectory(logDirectory);
        }
        catch (Exception)
        {
            logDirectory = Path.Combine(Path.GetTempPath(), "MapaTur", "logs");
            Directory.CreateDirectory(logDirectory);
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LogLevelSwitch)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .WriteTo.File(
                path: Path.Combine(logDirectory, "mapatur-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                flushToDiskInterval: TimeSpan.FromMilliseconds(250),
                shared: true)
            .WriteTo.Sink(new HarnessDiagSink())
            .CreateLogger();

        Log.Information("Logger initialised. Log directory: {LogDirectory}", logDirectory);
    }

    /// <summary>
    /// Forces the SQLite native provider to load eagerly. Microsoft.Data.Sqlite has its own
    /// auto-init, but BruTile.MbTiles uses sqlite-net-pcl which expects a Batteries call.
    /// Initialising once at startup keeps both stacks happy and surfaces native-load errors
    /// here rather than mid-feature.
    /// </summary>
    private static void InitializeNativeSqlite()
    {
        try
        {
            SQLitePCL.Batteries_V2.Init();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "SQLitePCL native initialisation failed");
        }
    }

    /// <summary>
    /// Routes unhandled exceptions from every dispatcher to Serilog so we can diagnose
    /// crashes that happen outside a try/catch block.
    /// </summary>
    private static void InstallUnhandledExceptionLogging()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Fatal(args.ExceptionObject as Exception, "AppDomain unhandled exception (terminating: {Terminating})", args.IsTerminating);
            Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
    }

    private static void RegisterServices(IServiceCollection services)
    {
#if WINDOWS
        services.AddSingleton<IFilePickerService, Platforms.Windows.WindowsFilePickerService>();
#else
        services.AddSingleton<IFilePickerService, MauiFilePickerService>();
#endif
        services.AddSingleton<IFileSaverService, AppDataFileSaverService>();
        services.AddSingleton<IOfflineMapLoader, MBTilesMapLoader>();
        services.AddSingleton<IMapAutoLoader, FileSystemMapAutoLoader>();
        services.AddSingleton<I3DSettingsStore, MauiPreferences3DSettingsStore>();
        services.AddSingleton<ITileSourceFactory, MBTilesTileSourceFactory>();
        services.AddSingleton<IRasterTileDecoder, SkiaRasterTileDecoder>();
        services.AddSingleton<MBTilesOrthoCompositor>();
        services.AddSingleton<IUserLocationService, MauiUserLocationService>();
        services.AddSingleton<IUserLocationLayerRenderer, MapsuiUserLocationLayerRenderer>();
        services.AddSingleton<ITrackLayerRenderer, MapsuiTrackLayerRenderer>();
        services.AddSingleton<ITrailLayerRenderer, MapsuiTrailLayerRenderer>();
        services.AddSingleton<IRouteLayerRenderer, MapsuiRouteLayerRenderer>();
        services.AddSingleton<IClimbingLayerRenderer, MapsuiClimbingLayerRenderer>();
        services.AddSingleton<IPoiLayerRenderer, MapsuiPoiLayerRenderer>();
        services.AddSingleton<IRoadLayerRenderer, MapsuiRoadLayerRenderer>();
        services.AddSingleton<ITcxParser, TcxParser>();
        services.AddSingleton<IGpxParser, GpxParser>();
        services.AddTransient<ImportTcxFileUseCase>();
        services.AddTransient<ImportTrackFileUseCase>();

        // Store trails at FULL geometry (no store-time simplification). Simplifying on store silently dropped
        // junction vertices that two trails SHARE in OSM (e.g. where the Żleb Kulczyńskiego meets the green
        // valley trail — a 0 m shared node became a 35 m gap), which disconnected the routing graph and forced
        // absurd detours. Render consumers simplify on READ instead: the 2D layer via the (bounds, epsilon)
        // overload, the 3D overlay via SimplifyForOverlay3D — so routing keeps the connectivity it needs.
        services.AddSingleton<ITrailRepository>(_ =>
            new SqliteTrailRepository(
                Path.Combine(FileSystem.AppDataDirectory, "mapatur-trails.db"),
                simplificationEpsilonMeters: 0.0));
        // Perci (nieznakowane ways OSM) żyją w OSOBNYM pliku — wchodzą do planowania wyłącznie jako
        // pozaszlaki (opt-in, kara kosztu), więc nie wolno im wylądować w mapatur-trails.db, skąd
        // domyślny graf bierze szlaki znakowane. Powód: Rohacze 08-05 (Nohavica/Zadná Zábrať istnieją
        // w OSM tylko jako perci — planer „prowadził dookoła").
        services.AddSingleton<IUnmarkedPathRepository>(_ =>
            new SqliteUnmarkedPathRepository(
                Path.Combine(FileSystem.AppDataDirectory, "mapatur-paths.db")));
        // Elevation source for the router: lifts trail geometry onto the base DEM so "fastest time" sees real
        // slopes (in the mountains shortest != fastest). One instance, shared: the view-model sets its raster
        // once the base DEM loads; the planner reads it.
        services.AddSingleton<DemElevationSource>();
        services.AddSingleton<IElevationSource>(sp => sp.GetRequiredService<DemElevationSource>());
        // Jawna fabryka zamiast auto-wire: planer bierze DWA magazyny tego samego kontraktu (szlaki
        // znakowane + perci) — kontener nie rozróżniłby ich po typie ITrailRepository.
        services.AddSingleton<IRoutePlanner>(sp => new TrailRoutePlanner(
            sp.GetRequiredService<ITrailRepository>(),
            sp.GetService<IElevationSource>(),
            sp.GetService<ITrackRepository>(),
            sp.GetRequiredService<IUnmarkedPathRepository>()));
        services.AddSingleton<IGpxWriter, GpxWriter>();
        services.AddTransient<PlanRouteUseCase>();
        services.AddTransient<MultiStopRoutePlanner>();
        services.AddTransient<ExportRouteToGpxUseCase>();

        services.AddHttpClient<IOverpassClient, OverpassHttpClient>(client =>
        {
            // Overpass main endpoint is rate-limited; 90s covers most regional queries.
            client.Timeout = TimeSpan.FromSeconds(90);
        });

        services.AddSingleton<IClimbingRepository>(_ =>
            new SqliteClimbingRepository(Path.Combine(FileSystem.AppDataDirectory, "mapatur-climbing.db")));
        services.AddSingleton<IPoiRepository>(_ =>
            new SqlitePoiRepository(Path.Combine(FileSystem.AppDataDirectory, "mapatur-pois.db")));
        // User-imported off-trail ("pozaszlaki") GPX/TCX tracks, persisted separately so they survive restarts.
        services.AddSingleton<ITrackRepository>(_ =>
            new SqliteTrackRepository(Path.Combine(FileSystem.AppDataDirectory, "mapatur-tracks.db")));
        services.AddHttpClient<IClimbingOverpassClient, OverpassClimbingHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
        });

        services.AddHttpClient<IPoiOverpassClient, OverpassPoiHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
        });

        services.AddHttpClient<IRoadOverpassClient, OverpassRoadHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
        });

        services.AddHttpClient<MapaTur.Application.Waterways.IWaterwayOverpassClient,
            MapaTur.Infrastructure.Waterways.OverpassWaterwayHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
        });

        // Online elevation: GUGiK NMT 1 m (Poland LiDAR) in front of the global Terrarium fallback,
        // composed behind one IDemTileSource. GUGiK short-circuits outside Poland so the composite falls
        // through to Terrarium worldwide. OnlineRegionDemLoader stitches a region's tiles into one mesh.
        services.AddHttpClient("dem-gugik", c => c.Timeout = TimeSpan.FromSeconds(60));
        services.AddHttpClient("dem-terrarium", c => c.Timeout = TimeSpan.FromSeconds(30));

        // GUGiK source registered on its own so the offline downloader can fetch + probe its cache
        // directly (bypassing the Terrarium fallback — an offline pull wants 1 m or nothing, not
        // 30 m filler tiles in the cache).
        services.AddSingleton<GugikNmtDemTileSource>(sp =>
        {
            var httpFactory = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
            string cacheRoot = Path.Combine(FileSystem.AppDataDirectory, "dem-cache");
            // The cache can be SEEDED out-of-band (phone ↔ desktop tile copies), so log where this
            // process actually resolves it — a path mismatch here silently disables all 1 m detail.
            string demCacheSubdir = MapaTur.Domain.Regions.MountainRegions.Default.DemCacheSubdir; // P-A2: alias wpisu "tatry" = "gugik"
            Log.Information("GUGiK DEM cache root: {Root}", Path.Combine(cacheRoot, demCacheSubdir));
            // P-B: dla regionu innego niz tatry zasieg zrodla = okno regionu (kafle spoza -> null ->
            // composite spada na Terrarium); kafle W oknie serwuje seedowany cache dem-cache/{subdir},
            // a rzadki miss odpytuje WCS GUGiK, ktory dla wspolrzednych CH grzecznie zawiedzie -> null.
            var bootRegion = MapaTur.Domain.Regions.MountainRegions.Default;
            return new GugikNmtDemTileSource(
                httpFactory.CreateClient("dem-gugik"),
                Path.Combine(cacheRoot, demCacheSubdir),
                tileSize: 256,
                coverage: bootRegion.Id == "tatry" ? null : bootRegion.DemLoad.Bounds);
        });
        services.AddSingleton<IDemTileSource>(sp =>
        {
            var httpFactory = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
            var decoder = sp.GetRequiredService<IRasterTileDecoder>();
            string cacheRoot = Path.Combine(FileSystem.AppDataDirectory, "dem-cache");
            var terrarium = new OnlineDemTileSource(
                httpFactory.CreateClient("dem-terrarium"),
                decoder,
                Path.Combine(cacheRoot, "terrarium"));
            return new CompositeDemTileSource(sp.GetRequiredService<GugikNmtDemTileSource>(), terrarium);
        });
        // cacheDecodedTiles: the 1 m detail re-center re-loads the SAME z16 window on every camera move, so the
        // per-tile fetch+decode dominated each re-center. The decoded-tile cache makes a sliding window decode only
        // the newly-entered tiles and reuse the overlap (zoom-scoped eviction keeps the rare z13 base load separate).
        services.AddSingleton<OnlineRegionDemLoader>(sp =>
            new OnlineRegionDemLoader(sp.GetRequiredService<IDemTileSource>(), cacheDecodedTiles: true));
        services.AddSingleton<OfflineRegionDownloader>(sp =>
        {
            var gugik = sp.GetRequiredService<GugikNmtDemTileSource>();
            return new OfflineRegionDownloader(gugik, gugik.IsCached);
        });

        // Stage 2c: scan the pre-baked DEM pyramid (dem-cache/baked/{z}/{x}/{y}.bdt) ONCE at startup into an
        // availability index. It backs the baked-tile streaming path (MapPageViewModel.UseBakedTileStreaming):
        // its roots/IsBaked drive the quadtree selector and its Load reads tiles off-thread. An absent/empty
        // baked root yields an empty index, so the VM cleanly falls back to the runtime-build detail path.
        services.AddSingleton<MapaTur.Application.Terrain.BakedTileAvailabilityIndex>(_ =>
        {
            string bakedRoot = Path.Combine(FileSystem.AppDataDirectory, "dem-cache", "baked");
            var index = MapaTur.Application.Terrain.BakedTileAvailabilityIndex.Scan(bakedRoot);
            Log.Information(
                "Baked DEM pyramid: {Count} tiles under {Root} (roots={Roots} z{MinZoom})",
                index.Count, bakedRoot, index.Roots.Count, index.Count == 0 ? 0 : index.MinZoom);
            return index;
        });

        // Region-package download: pull pre-baked DEM/ortho packages from our server and unpack them into the
        // exact dirs the renderer already reads (DEM cache + maps), so a fresh user gets full offline data
        // without side-loading anything. The manifest URL points at the package server (Railway); the
        // per-package download URLs inside the manifest may point at a CDN without any code change.
        // Railway package server (override per-build via the MAPATUR_PACKAGES_BASEURL env var).
        const string defaultPackagesBaseUrl = "https://mapatur-production.up.railway.app";
        string packagesBaseUrl =
            (Environment.GetEnvironmentVariable("MAPATUR_PACKAGES_BASEURL") ?? defaultPackagesBaseUrl).TrimEnd('/');
        services.AddHttpClient("packages", c => c.Timeout = TimeSpan.FromMinutes(10));
        services.AddSingleton<IInstalledPackageStore>(_ =>
            new FileInstalledPackageStore(Path.Combine(FileSystem.AppDataDirectory, "packages", "installed")));
        services.AddSingleton<IPackageContentExtractor>(_ =>
            new PackageContentExtractor(
                Path.Combine(FileSystem.AppDataDirectory, "dem-cache", MapaTur.Domain.Regions.MountainRegions.Default.DemCacheSubdir),
                Path.Combine(FileSystem.AppDataDirectory, "maps"),
                Path.Combine(FileSystem.AppDataDirectory, "dem")));
        services.AddSingleton<IPackageCatalogSource>(sp =>
        {
            var httpFactory = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
            return new HttpPackageCatalogSource(
                httpFactory.CreateClient("packages"), $"{packagesBaseUrl}/manifest.json");
        });
        services.AddSingleton<IPackageInstaller>(sp =>
        {
            var httpFactory = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
            return new PackageInstaller(
                new HttpPackageFileFetcher(httpFactory.CreateClient("packages")),
                sp.GetRequiredService<IPackageContentExtractor>(),
                sp.GetRequiredService<IInstalledPackageStore>(),
                Path.Combine(FileSystem.AppDataDirectory, "packages", "work"));
        });
        services.AddSingleton<OfflinePackageService>(sp => new OfflinePackageService(
            sp.GetRequiredService<IPackageCatalogSource>(),
            sp.GetRequiredService<IInstalledPackageStore>(),
            sp.GetRequiredService<IPackageInstaller>()));

        services.AddTransient<MapPageViewModel>();
        services.AddTransient<MapPage>();
    }
}
