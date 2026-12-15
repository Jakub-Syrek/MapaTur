using System.Text.RegularExpressions;

using FluentAssertions;

namespace MapaTur.Application.Tests.Terrain;

/// <summary>
/// Startup freeze fixes (2026-12-14) live in the GL renderer and the 3D view, which the gate does not build; these
/// tests read their source to pin the rules that keep the UI thread free: the terrain program link is submitted
/// without waiting for it, every reset that rebuilds programs also forgets the submitted link, the exposed-route and
/// off-trail line geometry is built on a worker like the trails, and marker occlusion never waits for a tile read.
/// </summary>
public sealed class StartupStallContractTests
{
    private static string RendererSource() => AppSource("Services", "Terrain3DGlRenderer.cs");

    private static string ViewSource() => AppSource("Views", "Terrain3DView.xaml.cs");

    private static string AppSource(string folder, string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "MapaTur.App", folder, file);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(file + " not found above " + AppContext.BaseDirectory);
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

        Regex.IsMatch(body, @"if \(ParallelShaderCompile\(gl\) && !\(TerrainLinkComplete\(gl\) && smallProgramsSubmitted && PrelinkedProgramsComplete\(gl\)\)\)\s*\{\s*return true;").Should().BeTrue();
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

    [Fact]
    public void Should_keep_the_first_paint_of_a_scene_out_of_the_tiles_changed_callback()
    {
        string body = MethodBody(ViewSource(), "public void FrameMesh()");

        (body.Contains("RequestCameraFrame();", StringComparison.Ordinal)
            && !body.Contains("Canvas.InvalidateSurface(", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Fact]
    public void Should_build_the_forest_programs_in_a_later_warm_up_call_than_the_main_programs()
    {
        string body = MethodBody(RendererSource(), "public bool WarmUp()");

        Regex.IsMatch(body, @"if \(programReady\)\s*\{[^}]*EnsureForestProgram\(gl\);[^}]*return false;\s*\}[\s\S]*EnsureProgram\(gl\);\s*return true;").Should().BeTrue();
    }

    [Fact]
    public void Should_submit_the_small_programs_with_the_terrain_program_and_wait_for_them_without_blocking()
    {
        string source = RendererSource();
        string submit = MethodBody(source, "private void SubmitSmallPrograms(GL g)");
        string warmUp = MethodBody(source, "public bool WarmUp()");
        string ensure = MethodBody(source, "private void EnsureProgram(GL g)");

        (submit.Contains("foreach ((string vsSource, string fsSource) in PrelinkedSources)", StringComparison.Ordinal)
            && Regex.IsMatch(warmUp, @"SubmitTerrainProgram\(gl\);\s*\}\s*else if \(!smallProgramsSubmitted && ParallelShaderCompile\(gl\)\)\s*\{\s*SubmitSmallPrograms\(gl\);")
            && !ensure.Contains("g.LinkProgram(", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Fact]
    public void Should_list_every_program_EnsureProgram_takes_in_the_prelinked_table()
    {
        string source = RendererSource();
        string table = Regex.Match(source, @"PrelinkedSources =\s*\[(?<rows>[\s\S]*?)\];").Groups["rows"].Value;
        string ensure = MethodBody(source, "private void EnsureProgram(GL g)");

        var taken = Regex.Matches(ensure, @"TakeProgram\(g, (\w+), (\w+)\)").Select(m => $"({m.Groups[1].Value}, {m.Groups[2].Value})")
            .Concat(Regex.Matches(ensure, @"BuildPostProgram\(g, (\w+),").Select(m => $"(PostVertexShaderSource, {m.Groups[1].Value})"))
            .ToList();

        taken.Should().NotBeEmpty().And.OnlyContain(pair => table.Contains(pair, StringComparison.Ordinal));
    }

    [Fact]
    public void Should_march_marker_occlusion_only_on_the_non_blocking_ground_sampler()
    {
        string source = ViewSource();

        (Regex.Count(source, @"IsVisibleFine\([^;]*SampleWalkGround"), Regex.Count(source, @"IsVisibleFine\([^;]*SampleContactGround"))
            .Should().Be((0, 3));
    }

    [Fact]
    public void Should_rerun_occlusion_once_the_tiles_it_met_cold_are_warm()
    {
        string source = ViewSource();

        Regex.Count(source, @"\bNoteTileWarmups\(\);").Should().Be(2, "the GL path and the Skia fallback both arm the settle");
        (Regex.IsMatch(source, @"bool occlusionRecompute = [^;]*\|\| occlusionSettleDue;")
            && MethodBody(source, "private void ScheduleOcclusionSettle()").Contains("ContactWarmProgress", StringComparison.Ordinal))
            .Should().BeTrue();
    }
}