using FluentAssertions;

namespace MapaTur.Application.Tests.Startup;

public sealed class StartupOrderTests
{
    [Fact]
    public void Should_show_local_scene_before_waiting_for_weekly_network_refresh()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "MapaTur.App")))
        {
            root = root.Parent;
        }

        root.Should().NotBeNull();
        var text = File.ReadAllText(Path.Combine(root!.FullName, "src", "MapaTur.App", "ViewModels", "MapPageViewModel.cs"));
        int start = text.IndexOf("public async Task AutoLoadOnStartupAsync()", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        int scene = text.IndexOf("await BuildLodSceneAsync(", start, StringComparison.Ordinal);
        scene.Should().BeGreaterThan(-1);
        int reveal = text.IndexOf("IsInitialLoading = false;", scene, StringComparison.Ordinal);
        reveal.Should().BeGreaterThan(-1);
        int sync = text.IndexOf("await AutoSyncTatraTrailsAsync()", start, StringComparison.Ordinal);

        sync.Should().BeGreaterThan(reveal);
    }
}