using FluentAssertions;

using NetArchTest.Rules;

namespace MapaTur.Architecture.Tests;

/// <summary>
/// Pins the port/adapter convention (docs/VERIFY-PIPELINE.md, "SOLID gate", D3): ports are interfaces in
/// MapaTur.Application, adapters are sealed classes in MapaTur.Infrastructure, and Application code reaches
/// files and the network only through a port. Existing offenders are an explicit allowlist so only NEW ones fail.
/// </summary>
public sealed class PortAdapterConventionTests
{
    /// <summary>
    /// Application types that still depend on System.IO or System.Net.Http directly.
    /// legacy; do not add - new IO goes behind a port (an interface in Application, adapter in Infrastructure).
    /// Removing an entry when its IO has moved behind a port is the only allowed edit.
    /// Measured 2026-10-08 (18 types; the I* entries are ports whose signatures expose System.IO.Stream).
    /// </summary>
    private static readonly string[] LegacyIoTypes =
    [
        "MapaTur.Application.Maps.RegionFileSelection",
        "MapaTur.Application.Packaging.IPackageFileFetcher",
        "MapaTur.Application.Packaging.PackageInstaller",
        "MapaTur.Application.Packaging.PackageManifestParser",
        "MapaTur.Application.Routing.ExportRouteToGpxUseCase",
        "MapaTur.Application.Routing.IGpxWriter",
        "MapaTur.Application.Terrain.BakedDemTileStore",
        "MapaTur.Application.Terrain.BakedTileAvailabilityIndex",
        "MapaTur.Application.Terrain.ClimberSkinnedModel",
        "MapaTur.Application.Terrain.DemRegionBaker",
        "MapaTur.Application.Terrain.OrthoPackIndex",
        "MapaTur.Application.Terrain.OrthoPagePack",
        "MapaTur.Application.Terrain.OrthoPageWindowAssembler",
        "MapaTur.Application.Terrain.OverpassPeakResponseParser",
        "MapaTur.Application.Tracks.IGpxParser",
        "MapaTur.Application.Tracks.ITcxParser",
        "MapaTur.Application.Tracks.ImportTcxFileUseCase",
        "MapaTur.Application.Tracks.ImportTrackFileUseCase",
    ];

    [Fact]
    public void Infrastructure_declares_no_public_interfaces()
    {
        var publicInterfaces = Types.InAssembly(CoreAssemblies.Infrastructure)
            .That()
            .AreInterfaces()
            .And()
            .ArePublic()
            .GetTypes()
            .Select(t => t.FullName)
            .ToArray();

        publicInterfaces.Should().BeEmpty("ports live in MapaTur.Application; Infrastructure only hosts adapters");
    }

    [Fact]
    public void Infrastructure_adapters_are_sealed()
    {
        // NetArchTest cannot say "implements ANY interface from assembly X", so this one walks the loaded types.
        // Static classes are abstract+sealed in metadata and never implement a port, so they fall out naturally.
        var unsealedAdapters = CoreAssemblies.Infrastructure.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsSealed)
            .Where(t => t.GetInterfaces().Any(i => i.Assembly == CoreAssemblies.Application))
            .Select(t => t.FullName)
            .ToArray();

        unsealedAdapters.Should().BeEmpty("adapters are leaves: nothing inherits from an Infrastructure adapter");
    }

    [Fact]
    public void Application_types_using_System_IO_are_only_the_legacy_allowlist()
    {
        var ioTypes = Types.InAssembly(CoreAssemblies.Application)
            .That()
            .HaveDependencyOnAny("System.IO", "System.Net.Http")
            .GetTypes()
            .Select(OutermostType)
            .Select(t => t.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        ioTypes.Should().BeSubsetOf(LegacyIoTypes, "new IO in Application goes behind a port; never extend the allowlist");
    }

    /// <summary>
    /// Compiler-generated nested types (async state machines, closures, iterators) carry the IO dependency of the
    /// method they were lifted from; the allowlist names the type a human edits, so fold them into their outermost owner.
    /// </summary>
    private static Type OutermostType(Type type)
    {
        Type current = type;
        while (current.DeclaringType is Type declaring)
        {
            current = declaring;
        }

        return current;
    }
}