using System.Text.RegularExpressions;

using FluentAssertions;

namespace MapaTur.Application.Tests.Terrain;

/// <summary>
/// MapaTur.App is not built by the gate, so these pin, from source text, that a packed base orthophoto cell
/// holds its level chain only while it uploads (measured 2026-12-15: eight chains of 179 MB kept for the
/// session = 1.43 GB of managed memory).
/// </summary>
public class BaseOrthoMemoryContractTests
{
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

    [Fact]
    public void Should_hand_the_renderer_sidecar_headers_not_loaded_chains()
    {
        string view = AppSource("Views", "Terrain3DView.xaml.cs");
        string pages = AppSource("Services", "Terrain3DGlRenderer.OrthoPages.cs");

        (view.Contains("OrthoBasePack.TryProbe(ordered[i])", StringComparison.Ordinal)
            && !view.Contains("OrthoBasePack.TryLoad(", StringComparison.Ordinal)
            && pages.Contains("public void SetPackedBase(IReadOnlyList<OrthoBasePackInfo> packs)", StringComparison.Ordinal))
            .Should().BeTrue();
    }

    [Fact]
    public void Should_drop_the_chain_when_the_cell_finished_uploading()
    {
        string renderer = AppSource("Services", "Terrain3DGlRenderer.cs");

        Regex.IsMatch(renderer, @"if \(!TryGetPackedChain\(tile\) \|\| !UploadBaseStrips\(g, tile, start\)\) \{ break; \}\s*tile\.Packed = null;")
            .Should().BeTrue();
    }

    [Fact]
    public void Should_use_the_packed_base_by_default_on_desktop()
    {
        string pages = AppSource("Services", "Terrain3DGlRenderer.OrthoPages.cs");

        (pages.Contains("public bool UsePackedBase { get; set; } = OperatingSystem.IsWindows();", StringComparison.Ordinal)
            && !pages.Contains("MAPATUR_ORTHO_BASE_BC1", StringComparison.Ordinal))
            .Should().BeTrue();
    }

    [Fact]
    public void Should_not_read_a_sidecar_once_the_packed_path_is_off()
    {
        string pages = AppSource("Services", "Terrain3DGlRenderer.OrthoPages.cs");

        Regex.IsMatch(pages, @"if \(tile\.Packed is not null\) \{ return true; \}[^;]*?if \(!UsePackedBase\)\s*\{\s*tile\.PackedLoad = null;\s*return false;\s*\}\s*string source = tile\.PackedSource!;")
            .Should().BeTrue();
    }

    [Fact]
    public void Should_drop_the_chain_and_its_load_when_the_cell_is_evicted()
    {
        string renderer = AppSource("Services", "Terrain3DGlRenderer.cs");

        Regex.IsMatch(renderer, @"ResetStagingUpload\(g, tile\);\s*tile\.Packed = null;[^\n]*\s*tile\.PackedLoad = null;\s*orthoUploadQueue\.Remove\(idx\);")
            .Should().BeTrue();
    }
}