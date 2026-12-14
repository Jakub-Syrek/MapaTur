using System.Text.RegularExpressions;

using FluentAssertions;

namespace MapaTur.Application.Tests.Terrain;

/// <summary>
/// Startup freeze fixes (2026-12-14) live in the GL renderer, which the gate does not build; these tests read its
/// source to pin the rules that keep the UI thread free: the terrain program link is submitted without waiting for
/// it, every reset that rebuilds programs also forgets the submitted link, and the exposed-route and off-trail line
/// geometry is built on a worker like the trails.
/// </summary>
public sealed class StartupStallContractTests
{
    private static string RendererSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "MapaTur.App", "Services", "Terrain3DGlRenderer.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Terrain3DGlRenderer.cs not found above " + AppContext.BaseDirectory);
    }

    private static string MethodBody(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, signature);
        int open = source.IndexOf('{', start);
        int depth = 0;
        for (int i = open; i < source.Length; i++)
        {
            depth += source[i] switch { '{' => 1, '}' => -1, _ => 0 };
            if (depth == 0)
            {
                return source[open..(i + 1)];
            }
        }

        throw new InvalidOperationException("Unbalanced braces after " + signature);
    }

    [Fact]
    public void Should_submit_the_terrain_link_without_waiting_for_its_status()
    {
        string body = MethodBody(RendererSource(), "private void SubmitTerrainProgram(GL g)");

        (body.Contains("LinkProgram(program)", StringComparison.Ordinal)
            && !body.Contains("ProgramPropertyARB.LinkStatus", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Fact]
    public void Should_return_early_from_warm_up_only_while_a_parallel_link_is_incomplete()
    {
        string body = MethodBody(RendererSource(), "public bool WarmUp()");

        Regex.IsMatch(body, @"if \(ParallelShaderCompile\(gl\) && !TerrainLinkComplete\(gl\)\)\s*\{\s*return true;").Should().BeTrue();
    }

    [Fact]
    public void Should_forget_the_submitted_link_wherever_programs_are_reset()
    {
        string source = RendererSource();

        int resets = Regex.Count(source, @"programReady = false;\s*\r?\n\s*terrainLinkSubmitted = false;");

        resets.Should().Be(Regex.Count(source, @"programReady = false;"));
    }

    [Theory]
    [InlineData("private void DrawExposedRoutes(", "exposedBuild")]
    [InlineData("private void DrawOffTrailLines(", "offTrailBuild")]
    public void Should_build_line_geometry_on_a_worker(string signature, string pending)
    {
        string body = MethodBody(RendererSource(), signature);

        body.Should().Contain("PollRibbonBuild(" + pending + ",");
    }
}