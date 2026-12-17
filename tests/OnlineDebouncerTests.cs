using FluentAssertions;
using PepperDash.Essentials.Plugin.CiscoRoomOsCodec.UserInterface.Navigator;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>
/// The Navigator's published online state: online at once, offline only if it holds, so a brief offline reading (the
/// codec's status passing through other values while a panel is switched between modes) never flaps the feedback.
/// </summary>
public class OnlineDebouncerTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    /// <summary>Timers the test fires by hand.</summary>
    private sealed class ManualTimers
    {
        public sealed class Timer : IDisposable
        {
            public TimeSpan Delay { get; init; }
            public Action Callback { get; init; } = () => { };
            public bool Disposed { get; private set; }
            public void Dispose() => Disposed = true;
            public void Fire() => Callback();
        }

        public List<Timer> Started { get; } = new();

        public IDisposable Start(TimeSpan delay, Action callback)
        {
            var timer = new Timer { Delay = delay, Callback = callback };
            Started.Add(timer);
            return timer;
        }

        public Timer Last => Started[^1];
    }

    private static (OnlineDebouncer Debouncer, ManualTimers Timers, List<bool> Changes) Create(TimeSpan? delay = null)
    {
        var timers = new ManualTimers();
        var changes = new List<bool>();
        return (new OnlineDebouncer(delay ?? Delay, changes.Add, timers.Start), timers, changes);
    }

    [Fact]
    public void Starts_Offline_And_An_Offline_Reading_Changes_Nothing()
    {
        var (debouncer, timers, changes) = Create();

        debouncer.Value.Should().BeFalse();
        debouncer.Update(false);

        debouncer.Value.Should().BeFalse();
        changes.Should().BeEmpty();
        timers.Started.Should().BeEmpty("nothing is online, so there is nothing to wait out");
    }

    [Fact]
    public void Going_Online_Is_Published_At_Once()
    {
        var (debouncer, timers, changes) = Create();

        debouncer.Update(true);

        debouncer.Value.Should().BeTrue();
        changes.Should().Equal(true);
        timers.Started.Should().BeEmpty();
    }

    [Fact]
    public void Going_Offline_Is_Published_Only_After_The_Delay()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);

        debouncer.Update(false);

        debouncer.Value.Should().BeTrue("still reported online while the offline reading waits");
        debouncer.IsWaitingToGoOffline.Should().BeTrue();
        timers.Last.Delay.Should().Be(Delay);
        changes.Should().Equal(true);

        timers.Last.Fire();

        debouncer.Value.Should().BeFalse();
        debouncer.IsWaitingToGoOffline.Should().BeFalse();
        changes.Should().Equal(true, false);
    }

    [Fact]
    public void A_Brief_Offline_Reading_Is_Never_Published()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);

        debouncer.Update(false); // the mode switch looks offline for a moment
        debouncer.Update(true);  // and the Navigator is back

        debouncer.Value.Should().BeTrue();
        debouncer.IsWaitingToGoOffline.Should().BeFalse();
        timers.Last.Disposed.Should().BeTrue("the wait was cancelled");
        changes.Should().Equal(true);
    }

    [Fact]
    public void A_Timer_That_Fires_After_It_Was_Cancelled_Does_Nothing()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);
        debouncer.Update(false);
        var cancelled = timers.Last;
        debouncer.Update(true);

        cancelled.Fire(); // a timer already running when it was cancelled can still call back

        debouncer.Value.Should().BeTrue();
        changes.Should().Equal(true);
    }

    [Fact]
    public void A_Stale_Timer_Cannot_Publish_A_Later_Offline_Reading_Early()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);
        debouncer.Update(false);
        var first = timers.Last;
        debouncer.Update(true);
        debouncer.Update(false); // a new wait starts
        var second = timers.Last;

        first.Fire();
        debouncer.Value.Should().BeTrue("the first wait was cancelled; the second has not run its course");

        second.Fire();
        debouncer.Value.Should().BeFalse();
        changes.Should().Equal(true, false);
    }

    [Fact]
    public void A_Second_Offline_Reading_Does_Not_Restart_The_Wait()
    {
        var (debouncer, timers, _) = Create();
        debouncer.Update(true);

        debouncer.Update(false);
        debouncer.Update(false);
        debouncer.Update(false);

        timers.Started.Should().HaveCount(1, "the wait counts from the first moment it looked offline");
    }

    [Fact]
    public void A_Flapping_Reading_Publishes_Nothing_Until_It_Settles()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);

        for (var i = 0; i < 20; i++)
        {
            debouncer.Update(false);
            debouncer.Update(true);
        }

        debouncer.Value.Should().BeTrue();
        changes.Should().Equal(true);

        debouncer.Update(false);
        timers.Last.Fire();
        changes.Should().Equal(true, false);
    }

    [Fact]
    public void Coming_Back_After_The_Offline_Report_Is_Published_At_Once()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);
        debouncer.Update(false);
        timers.Last.Fire();

        debouncer.Update(true);

        debouncer.Value.Should().BeTrue();
        changes.Should().Equal(true, false, true);
    }

    [Fact]
    public void A_Zero_Delay_Publishes_Offline_At_Once()
    {
        var (debouncer, timers, changes) = Create(TimeSpan.Zero);
        debouncer.Update(true);

        debouncer.Update(false);

        debouncer.Value.Should().BeFalse();
        changes.Should().Equal(true, false);
        timers.Started.Should().BeEmpty();
    }

    [Fact]
    public void Dispose_Cancels_The_Wait_And_Stops_Publishing()
    {
        var (debouncer, timers, changes) = Create();
        debouncer.Update(true);
        debouncer.Update(false);

        debouncer.Dispose();
        timers.Last.Fire();
        debouncer.Update(true);

        timers.Last.Disposed.Should().BeTrue();
        changes.Should().Equal(true);
    }

    [Fact]
    public void A_Subscriber_That_Throws_Does_Not_Break_The_Update_Or_The_Timer()
    {
        var timers = new ManualTimers();
        var debouncer = new OnlineDebouncer(Delay, _ => throw new InvalidOperationException("subscriber"), timers.Start);

        var act = () =>
        {
            debouncer.Update(true);
            debouncer.Update(false);
            timers.Last.Fire();
        };

        act.Should().NotThrow();
        debouncer.Value.Should().BeFalse();
    }

    [Fact]
    public void The_Constructor_Needs_A_Callback()
    {
        var act = () => new OnlineDebouncer(Delay, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task The_Default_Timer_Publishes_Offline_After_The_Real_Delay()
    {
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var debouncer = new OnlineDebouncer(TimeSpan.FromMilliseconds(80), online => { if (!online) published.TrySetResult(true); });
        debouncer.Update(true);
        var started = DateTime.UtcNow;

        debouncer.Update(false);

        (await Task.WhenAny(published.Task, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(published.Task);
        (DateTime.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(60));
        debouncer.Value.Should().BeFalse();
    }

    [Fact]
    public async Task The_Default_Timer_Does_Not_Publish_A_Reading_That_Went_Back_Online()
    {
        var offlineReports = 0;
        using var debouncer = new OnlineDebouncer(TimeSpan.FromMilliseconds(80), online => { if (!online) Interlocked.Increment(ref offlineReports); });
        debouncer.Update(true);

        debouncer.Update(false);
        debouncer.Update(true);
        await Task.Delay(300);

        offlineReports.Should().Be(0);
        debouncer.Value.Should().BeTrue();
    }
}
