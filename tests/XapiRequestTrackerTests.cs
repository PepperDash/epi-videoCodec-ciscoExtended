using FluentAssertions;
using Xunit;

namespace PepperDash.Essentials.Plugin.CiscoRoomOsCodec.Tests;

/// <summary>XapiRequestTracker (#129, stage 4): replies are matched to their own request by resultId.</summary>
public class XapiRequestTrackerTests
{
    private static XapiRequestTracker New(Func<DateTime>? clock = null) => new(TimeSpan.FromSeconds(20), clock);

    [Fact]
    public void TryGetKind_Reads_Without_Completing()
    {
        var t = New();
        var id = t.Begin("sync.xstatus");
        t.TryGetKind(id, out var kind).Should().BeTrue();
        kind.Should().Be("sync.xstatus");
        t.PendingCount("sync.xstatus").Should().Be(1, "still pending");
        t.TryGetKind("nope", out _).Should().BeFalse();
        t.TryGetKind(null, out _).Should().BeFalse();
    }

    [Fact]
    public void Cancel_Drops_Only_The_Given_Kind()
    {
        // A reset sync drops its old full status requests, not a pending phonebook search.
        var t = New();
        var status1 = t.Begin("sync.xstatus");
        var status2 = t.Begin("sync.xstatus");
        var search = t.Begin("phonebook.search");

        t.Cancel("sync.xstatus").Should().Be(2);
        t.PendingCount("sync.xstatus").Should().Be(0);
        t.TryComplete(status1, out _).Should().BeFalse();
        t.TryComplete(status2, out _).Should().BeFalse();
        t.TryComplete(search, out var kind).Should().BeTrue();
        kind.Should().Be("phonebook.search");
    }

    [Fact]
    public void A_Reply_Completes_Its_Own_Request_Once()
    {
        var t = New();
        var id = t.Begin("phonebook.search");

        t.TryComplete(id, out var kind).Should().BeTrue();
        kind.Should().Be("phonebook.search");
        t.TryComplete(id, out _).Should().BeFalse("it was already completed");
    }

    [Fact]
    public void Replies_Without_A_ResultId_Complete_Nothing_And_Drop_Nothing()
    {
        // #109: an untagged start-up reply used to dequeue and drop a pending user search.
        var t = New();
        var search = t.Begin("phonebook.search");

        t.TryComplete(null, out _).Should().BeFalse();
        t.TryComplete("", out _).Should().BeFalse();
        t.TryComplete(Guid.Empty.ToString(), out _).Should().BeFalse();

        t.PendingCount("phonebook.search").Should().Be(1);
        t.TryComplete(search, out _).Should().BeTrue();
    }

    [Fact]
    public void Replies_May_Arrive_In_Any_Order()
    {
        var t = New();
        var first = t.Begin("phonebook.search");
        var second = t.Begin("phonebook.search");

        t.TryComplete(second, out _).Should().BeTrue();
        t.PendingCount("phonebook.search").Should().Be(1);
        t.TryComplete(first, out _).Should().BeTrue();
    }

    [Fact]
    public void An_Unknown_Id_Changes_Nothing()
    {
        var t = New();
        t.Begin("phonebook.search");

        t.TryComplete(Guid.NewGuid().ToString(), out _).Should().BeFalse();

        t.PendingCount("phonebook.search").Should().Be(1);
    }

    [Fact]
    public void Requests_Without_A_Reply_Expire_After_The_Timeout()
    {
        var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);
        var old = t.Begin("phonebook.search");
        now = now.AddSeconds(15);
        var recent = t.Begin("xstatus");

        t.Expire().Should().BeEmpty();

        now = now.AddSeconds(6);
        var expired = t.Expire();

        expired.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>(old, "phonebook.search"));
        t.TryComplete(old, out _).Should().BeFalse("an expired request can't be completed");
        t.TryComplete(recent, out _).Should().BeTrue();
    }

    [Fact]
    public void A_Request_Can_Have_Its_Own_Timeout()
    {
        var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);                       // default 20 s
        var search = t.Begin("phonebook.search");
        var status = t.Begin("sync.xstatus", TimeSpan.FromSeconds(120));

        now = now.AddSeconds(30);

        t.Expire().Select(e => e.Key).Should().Equal(search);
        t.TryComplete(status, out var kind).Should().BeTrue("its own timeout is longer");
        kind.Should().Be("sync.xstatus");
        ((Action)(() => t.Begin("k", TimeSpan.Zero))).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void PendingCount_Without_A_Kind_Counts_Every_Request()
    {
        var t = New();
        t.Begin("phonebook.search");
        t.Begin("phonebook.folder");
        var status = t.Begin("status.full");

        t.PendingCount().Should().Be(3);
        t.TryComplete(status, out _);
        t.PendingCount().Should().Be(2);
        t.Clear();
        t.PendingCount().Should().Be(0);
    }

    [Fact]
    public void Clear_Drops_Everything()
    {
        var t = New();
        var id = t.Begin("phonebook.search");

        t.Clear();

        t.TryComplete(id, out _).Should().BeFalse();
        t.PendingCount("phonebook.search").Should().Be(0);
    }

    [Fact]
    public void Begin_And_Complete_Are_Thread_Safe()
    {
        var t = New();
        var ids = new System.Collections.Concurrent.ConcurrentBag<string>();

        Parallel.For(0, 2000, _ => ids.Add(t.Begin("k")));
        var completed = 0;
        Parallel.ForEach(ids, id => { if (t.TryComplete(id, out _)) Interlocked.Increment(ref completed); });

        completed.Should().Be(2000);
        t.PendingCount("k").Should().Be(0);
    }

    [Fact]
    public void IsPending_Says_A_Request_Of_That_Kind_Is_Waiting_Without_Completing_It()
    {
        var t = New();
        var id = t.Begin("sync.xstatus");

        t.IsPending(id, "sync.xstatus").Should().BeTrue();
        t.IsPending(id, "sync.xstatus").Should().BeTrue("asking does not complete it");
        t.PendingCount("sync.xstatus").Should().Be(1);

        t.TryComplete(id, out _).Should().BeTrue();
        t.IsPending(id, "sync.xstatus").Should().BeFalse("it was completed");
    }

    [Fact]
    public void IsPending_Is_False_For_Another_Kind_An_Unknown_Id_And_No_Id()
    {
        var t = New();
        var id = t.Begin("peripherals.xstatus");

        t.IsPending(id, "sync.xstatus").Should().BeFalse("a request of another kind");
        t.IsPending(Guid.NewGuid().ToString(), "peripherals.xstatus").Should().BeFalse();
        t.IsPending(null, "peripherals.xstatus").Should().BeFalse();
        t.IsPending("", "peripherals.xstatus").Should().BeFalse();
        t.IsPending(Guid.Empty.ToString(), "peripherals.xstatus").Should().BeFalse();
    }

    [Fact]
    public void IsPending_Is_False_Once_A_Request_Has_Expired()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);
        var id = t.Begin("peripherals.xstatus");

        now = now.AddSeconds(21);
        t.Expire();

        t.IsPending(id, "peripherals.xstatus").Should().BeFalse();
    }

    [Fact]
    public void A_Late_Reply_To_An_Expired_Request_Is_Recognised_Once()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);
        var old = t.Begin("peripherals.xstatus");

        now = now.AddSeconds(21);
        t.Expire();
        var retry = t.Begin("peripherals.xstatus");

        t.TryComplete(retry, out _).Should().BeTrue("the retry's reply comes first");
        t.TryTakeExpired(retry, "peripherals.xstatus").Should().BeFalse("it was answered, not expired");
        t.TryTakeExpired(old, "xstatus").Should().BeFalse("it expired as another kind");
        t.TryTakeExpired(old, "peripherals.xstatus").Should().BeTrue("the old request's reply is late");
        t.TryTakeExpired(old, "peripherals.xstatus").Should().BeFalse("it is recognised once");
    }

    [Fact]
    public void TryTakeExpired_Is_False_For_No_Id_And_An_Unknown_Id()
    {
        var t = New();
        t.TryTakeExpired(null, "peripherals.xstatus").Should().BeFalse();
        t.TryTakeExpired("", "peripherals.xstatus").Should().BeFalse();
        t.TryTakeExpired(Guid.NewGuid().ToString(), "peripherals.xstatus").Should().BeFalse();
    }

    [Fact]
    public void Only_The_Most_Recent_Expired_Requests_Are_Remembered()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);
        var ids = Enumerable.Range(0, 33).Select(_ => t.Begin("peripherals.xstatus")).ToList();

        now = now.AddSeconds(21);
        t.Expire();

        // Expire's order follows the dictionary; which one is dropped isn't the point, only that one is.
        ids.Count(id => t.TryTakeExpired(id, "peripherals.xstatus")).Should().Be(32);
    }

    [Fact]
    public void Clear_Forgets_Expired_Requests()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var t = New(() => now);
        var id = t.Begin("peripherals.xstatus");
        now = now.AddSeconds(21);
        t.Expire();

        t.Clear();

        t.TryTakeExpired(id, "peripherals.xstatus").Should().BeFalse();
    }

    [Fact]
    public void Timeout_Must_Be_Positive()
    {
        ((Action)(() => new XapiRequestTracker(TimeSpan.Zero))).Should().Throw<ArgumentOutOfRangeException>();
    }
}
