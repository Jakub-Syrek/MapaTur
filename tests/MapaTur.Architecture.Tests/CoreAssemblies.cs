using System.Reflection;

using MapaTur.Application.Trails;
using MapaTur.Climbing;
using MapaTur.Domain.Geography;
using MapaTur.Infrastructure.Trails;
using MapaTur.Routing;

namespace MapaTur.Architecture.Tests;

/// <summary>
/// The assemblies under test, resolved through one public type each so the ProjectReferences are
/// really loaded (an unused reference would be trimmed and the rules would silently test nothing).
/// MapaTur.App is deliberately absent: it is MAUI and the pre-commit gate cannot build it (D1).
/// </summary>
internal static class CoreAssemblies
{
    /// <summary>Names of the MapaTur assemblies as they appear in IL references (also their namespace roots).</summary>
    public const string DomainName = "MapaTur.Domain";
    public const string ApplicationName = "MapaTur.Application";
    public const string InfrastructureName = "MapaTur.Infrastructure";
    public const string RoutingName = "MapaTur.Routing";
    public const string ClimbingName = "MapaTur.Climbing";
    public const string AppName = "MapaTur.App";

    public static readonly Assembly Domain = typeof(GeoPoint).Assembly;

    public static readonly Assembly Application = typeof(ITrailRepository).Assembly;

    public static readonly Assembly Infrastructure = typeof(SqliteTrailRepository).Assembly;

    public static readonly Assembly Routing = typeof(AStarRouter).Assembly;

    public static readonly Assembly Climbing = typeof(ClimbHold).Assembly;
}