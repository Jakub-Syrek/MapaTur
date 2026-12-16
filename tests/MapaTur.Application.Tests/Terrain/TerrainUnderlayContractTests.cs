using FluentAssertions;

namespace MapaTur.Application.Tests.Terrain;

public sealed class TerrainUnderlayContractTests
{
    private static string RendererSource()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "src", "MapaTur.App")))
        {
            root = root.Parent;
        }

        return File.ReadAllText(Path.Combine(root!.FullName, "src", "MapaTur.App", "Services", "Terrain3DGlRenderer.cs"));
    }

    [Fact]
    public void Scene_swap_should_retire_old_base_only_after_uploading_its_replacement()
    {
        string renderer = RendererSource();

        int drain = renderer.IndexOf("DrainTileUploads(gl);", StringComparison.Ordinal);
        renderer.IndexOf("RetireReplacedBase(gl, tiles);", StringComparison.Ordinal).Should().BeGreaterThan(drain);
    }

    [Fact]
    public void Main_pass_should_preserve_base_triangles_under_uploaded_detail()
    {
        string renderer = RendererSource();
        int fragment = renderer.IndexOf("private const string TerrainFragmentShaderSource", StringComparison.Ordinal);
        int sky = renderer.IndexOf("private const string SkyVertexShaderSource", StringComparison.Ordinal);

        renderer[fragment..sky].Should().NotContain("texture(uBaseCover", "discarding the underlay opens holes on steep slopes");
    }
}