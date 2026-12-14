namespace MapaTur.App.Views;

// UI-thread only. Inputs update camera state immediately, only painting is coalesced.
internal sealed class FrameRequest(Func<Action, bool> enqueue, Action paint)
{
    private bool pending;

    internal void Request()
    {
        if (pending) { return; }
        pending = true;
        if (!enqueue(Run)) { pending = false; }
    }

    private void Run()
    {
        // A request made by the paint itself belongs to the next dispatch.
        pending = false;
        paint();
    }
}