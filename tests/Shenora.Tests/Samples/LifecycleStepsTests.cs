using Shenora.Sample.Logic;

namespace Shenora.Tests.Samples;

/// <summary>
/// How the desktop samples' lifecycle probe ends a renderer. The engine takes its own time over it, or refuses, and neither may be
/// taken for the app's silence.
/// </summary>
public class LifecycleStepsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // As both engines leave it when the renderer dies of the call.
    private static readonly Task Unanswered = new TaskCompletionSource().Task;

    [Fact]
    public async Task A_renderer_that_is_still_starting_is_waited_for_and_asked_once()
    {
        var gone = new TaskCompletionSource();
        var asked = 0;
        var ending = LifecycleSteps.EndRendererAsync(() => { asked++; return Unanswered; }, gone.Task, Limit);

        await Task.Delay(100);
        Assert.False(ending.IsCompleted, "answered before the engine said that it was gone");
        gone.SetResult();

        Assert.True(await ending.WaitAsync(Limit) >= 50);
        Assert.Equal(1, asked);
    }

    /// <summary>"Page has pending navigations, not killing": nothing dies of that, and the probe used to wait for it all the same.</summary>
    [Fact]
    public async Task A_refusal_is_asked_again()
    {
        var gone = new TaskCompletionSource();
        var asked = 0;
        await LifecycleSteps.EndRendererAsync(() =>
        {
            if (++asked < 3) return Task.FromException(new InvalidOperationException("Page has pending navigations, not killing"));
            gone.SetResult();
            return Unanswered;
        }, gone.Task, Limit).WaitAsync(Limit);
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task An_engine_that_never_does_it_is_named_with_its_last_refusal()
    {
        var limit = TimeSpan.FromMilliseconds(100);
        var refused = await Assert.ThrowsAsync<TimeoutException>(() => LifecycleSteps.EndRendererAsync(
            () => Task.FromException(new InvalidOperationException("not killing")), new TaskCompletionSource().Task, limit).WaitAsync(Limit));
        Assert.Contains("the engine has not ended the renderer", refused.Message);
        Assert.Contains("not killing", refused.Message);

        var silent = await Assert.ThrowsAsync<TimeoutException>(() =>
            LifecycleSteps.EndRendererAsync(() => Unanswered, new TaskCompletionSource().Task, limit).WaitAsync(Limit));
        Assert.DoesNotContain("refused", silent.Message);
    }

    /// <summary>The port closing under the probe is no renderer's death.</summary>
    [Fact]
    public async Task Losing_the_engine_is_not_taken_for_the_renderers_end()
    {
        var lost = Task.FromException(new InvalidOperationException("the DevTools port has closed"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => LifecycleSteps.EndRendererAsync(() => Unanswered, lost, Limit).WaitAsync(Limit));
        Assert.Contains("port has closed", ex.Message);
    }
}
