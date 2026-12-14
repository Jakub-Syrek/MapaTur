using FluentAssertions;

using MapaTur.App.Views;

namespace MapaTur.Application.Tests.App;

public sealed class FrameRequestTests
{
    private readonly List<Action> queued = [];
    private int paints;

    private FrameRequest Create(Func<bool>? accept = null) =>
        new(callback =>
        {
            if (accept is not null && !accept()) { return false; }
            queued.Add(callback);
            return true;
        }, () => paints++);

    [Fact]
    public void should_enqueue_once_when_requested_twice_while_pending()
    {
        FrameRequest request = Create();

        request.Request();
        request.Request();

        queued.Should().HaveCount(1);
    }

    [Fact]
    public void should_enqueue_again_after_the_pending_frame_ran()
    {
        FrameRequest request = Create();
        request.Request();
        queued[0]();

        request.Request();

        (queued.Count, paints).Should().Be((2, 1));
    }

    [Fact]
    public void should_enqueue_again_after_a_failed_enqueue()
    {
        bool accept = false;
        FrameRequest request = Create(() => accept);
        request.Request();
        accept = true;

        request.Request();

        queued.Should().HaveCount(1);
    }

    [Fact]
    public void should_defer_a_request_made_during_paint_to_the_next_dispatch()
    {
        FrameRequest? request = null;
        request = new FrameRequest(callback => { queued.Add(callback); return true; }, () => { paints++; request!.Request(); });
        request.Request();

        queued[0]();

        (queued.Count, paints).Should().Be((2, 1));
    }
}