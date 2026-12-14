using FluentAssertions;

using NetArchTest.Rules;

namespace MapaTur.Architecture.Tests;

/// <summary>
/// Pins the dependency direction between the MapaTur assemblies (docs/VERIFY-PIPELINE.md, "SOLID gate", D3):
/// Domain is pure and depends on nothing of ours; Routing and Climbing depend on Domain at most;
/// Application never sees Infrastructure; nothing but the App sees the App.
/// </summary>
public sealed class DependencyDirectionTests
{
    [Fact]
    public void Domain_has_no_dependency_on_other_MapaTur_assemblies()
    {
        var result = Types.InAssembly(CoreAssemblies.Domain)
            .ShouldNot()
            .HaveDependencyOnAny(
                CoreAssemblies.ApplicationName,
                CoreAssemblies.InfrastructureName,
                CoreAssemblies.RoutingName,
                CoreAssemblies.ClimbingName,
                CoreAssemblies.AppName)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Offenders(result));
    }

    [Fact]
    public void Domain_does_not_touch_IO_or_network()
    {
        var result = Types.InAssembly(CoreAssemblies.Domain)
            .ShouldNot()
            .HaveDependencyOnAny("System.IO", "System.Net", "Microsoft.Data")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Offenders(result));
    }

    [Fact]
    public void Routing_depends_only_on_Domain()
    {
        // Assembly references are what the compiler actually emitted: an unused ProjectReference does not count
        // and a new MapaTur dependency cannot hide behind a namespace-level check.
        var mapaTurReferences = CoreAssemblies.Routing.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => n is not null && n.StartsWith("MapaTur.", StringComparison.Ordinal))
            .ToArray();

        mapaTurReferences.Should().BeEquivalentTo([CoreAssemblies.DomainName]);
    }

    [Fact]
    public void Climbing_has_no_dependency_on_other_MapaTur_assemblies()
    {
        var result = Types.InAssembly(CoreAssemblies.Climbing)
            .ShouldNot()
            .HaveDependencyOnAny(
                CoreAssemblies.DomainName,
                CoreAssemblies.ApplicationName,
                CoreAssemblies.InfrastructureName,
                CoreAssemblies.RoutingName,
                CoreAssemblies.AppName)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Offenders(result));
    }

    [Fact]
    public void Application_never_references_Infrastructure_or_App()
    {
        var result = Types.InAssembly(CoreAssemblies.Application)
            .ShouldNot()
            .HaveDependencyOnAny(CoreAssemblies.InfrastructureName, CoreAssemblies.AppName)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Offenders(result));
    }

    [Fact]
    public void Infrastructure_never_references_App()
    {
        var result = Types.InAssembly(CoreAssemblies.Infrastructure)
            .ShouldNot()
            .HaveDependencyOn(CoreAssemblies.AppName)
            .GetResult();

        result.IsSuccessful.Should().BeTrue(Offenders(result));
    }

    private static string Offenders(TestResult result)
    {
        return "offending types: " + string.Join(", ", result.FailingTypeNames ?? []);
    }
}