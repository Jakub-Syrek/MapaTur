using System.Text.RegularExpressions;

using FluentAssertions;

namespace MapaTur.Application.Tests.Terrain;

/// <summary>
/// MapaTur.App is not built by the gate, so these pin, from the renderer's source text, that the one-metre
/// layer is streamed through <c>ComposedSliceStream</c> and no longer kept in managed memory (measured
/// 2026-12-15: 87 chains, 928 MB of large-object heap held for the session).
/// </summary>
public class OneMetreLayerMemoryContractTests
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

    [Fact]
    public void Should_not_keep_the_composed_chains_in_a_renderer_field()
    {
        string source = RendererSource();

        (source.Contains("byte[] Chain, ulong CovBits", StringComparison.Ordinal)
            || source.Contains("det1mLoaded", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Fact]
    public void Should_return_each_buffer_to_the_stream_right_after_its_upload()
    {
        string source = RendererSource();

        Regex.IsMatch(source, @"stream\.TryTake\(out MapaTur\.Application\.Terrain\.ComposedSlice slice\)[\s\S]{0,2500}?stream\.Return\(chain\);[\s\S]{0,1200}?det1mUploadCursor\+\+;")
            .Should().BeTrue();
    }

    [Fact]
    public void Should_stop_the_stream_on_context_loss_and_on_dispose()
    {
        string source = RendererSource();

        Regex.Count(source, @"det1mStream\?\.Dispose\(\);\s*det1mStream = null;").Should().BeGreaterThanOrEqualTo(3);
    }
}