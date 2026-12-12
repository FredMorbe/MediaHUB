using MediaCenter.Core;

namespace MediaCenter.Core.Tests;

public class TvRemoteHubTests
{
    private DateTime _now = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);

    private TvRemoteHub Hub() => new(() => _now);

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(30);

    private static TvRemoteCommand Pause => new("pause");

    [Fact]
    public async Task A_waiting_television_gets_the_command_at_once()
    {
        var hub = Hub();
        hub.Report("tv", "Wohnzimmer", new TvRemoteState());
        var waiting = hub.WaitAsync("tv", Long, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        Assert.Equal(TvRemoteSend.Sent, hub.Send("tv", Pause));

        Assert.Equal(Pause, Assert.Single((await waiting)!));
    }

    [Fact]
    public async Task Commands_between_two_requests_are_kept_in_order()
    {
        var hub = Hub();
        hub.Report("tv", "Wohnzimmer", new TvRemoteState());
        hub.Send("tv", new TvRemoteCommand("key", Key: "up"));
        hub.Send("tv", new TvRemoteCommand("key", Key: "ok"));

        var commands = await hub.WaitAsync("tv", Short, CancellationToken.None);

        Assert.Equal(["up", "ok"], commands!.Select(c => c.Key));
        Assert.Empty((await hub.WaitAsync("tv", Short, CancellationToken.None))!);
    }

    [Fact]
    public async Task An_old_command_is_not_executed_later()
    {
        var hub = Hub();
        hub.Report("tv", "Wohnzimmer", new TvRemoteState());
        hub.Send("tv", Pause);
        _now += TvRemoteHub.CommandLife + TimeSpan.FromSeconds(1);

        Assert.Empty((await hub.WaitAsync("tv", Short, CancellationToken.None))!);
    }

    [Fact]
    public async Task A_new_request_replaces_the_old_one_which_takes_nothing_away()
    {
        var hub = Hub();
        hub.Report("tv", "Wohnzimmer", new TvRemoteState());
        var stale = hub.WaitAsync("tv", Long, CancellationToken.None);

        var current = hub.WaitAsync("tv", Long, CancellationToken.None);

        Assert.Empty((await stale)!);
        hub.Send("tv", Pause);
        Assert.Single((await current)!);
    }

    [Fact]
    public async Task An_unknown_television_has_to_report_first()
    {
        var hub = Hub();

        Assert.Null(await hub.WaitAsync("tv", Short, CancellationToken.None));
        Assert.Equal(TvRemoteSend.Unreachable, hub.Send("tv", Pause));
    }

    [Fact]
    public void A_silent_or_departed_television_disappears()
    {
        var hub = Hub();
        hub.Report("a", "Küche", new TvRemoteState());
        hub.Report("b", "Wohnzimmer", new TvRemoteState(Player: true, Title: "Film"));
        Assert.Equal(["Küche", "Wohnzimmer"], hub.Devices().Select(d => d.Name));
        Assert.Equal("Film", hub.Devices()[1].State.Title);

        hub.Leave("a");
        Assert.Equal("b", Assert.Single(hub.Devices()).Id);

        _now += TvRemoteHub.Reachable + TimeSpan.FromSeconds(1);
        Assert.Empty(hub.Devices());
        Assert.Equal(TvRemoteSend.Unreachable, hub.Send("b", Pause));
    }

    [Fact]
    public void Devices_and_waiting_commands_are_limited()
    {
        var hub = Hub();
        for (var i = 0; i < TvRemoteHub.MaxDevices; i++) Assert.True(hub.Report($"tv{i}", "TV", new TvRemoteState()));
        Assert.False(hub.Report("noch einer", "TV", new TvRemoteState()));
        Assert.True(hub.Report("tv0", "TV", new TvRemoteState(Player: true))); // bekannte melden sich weiter

        for (var i = 0; i < TvRemoteHub.MaxPending; i++) Assert.Equal(TvRemoteSend.Sent, hub.Send("tv0", Pause));
        Assert.Equal(TvRemoteSend.Full, hub.Send("tv0", Pause));
    }

    [Fact]
    public async Task A_closed_request_keeps_the_command_for_the_next_one()
    {
        var hub = Hub();
        hub.Report("tv", "Wohnzimmer", new TvRemoteState());
        using var closed = new CancellationTokenSource();
        var first = hub.WaitAsync("tv", Long, closed.Token);
        closed.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        hub.Send("tv", Pause);

        Assert.Single((await hub.WaitAsync("tv", Short, CancellationToken.None))!);
    }

    [Theory]
    [InlineData("play", null, null, null, false)]
    [InlineData("pause", null, null, null, true)]
    [InlineData("resume", null, null, null, true)]
    [InlineData("next", null, null, null, true)]
    [InlineData("seek", null, null, null, false)]
    [InlineData("seek", -1.0, null, null, false)]
    [InlineData("seek", 90.0, null, null, true)]
    [InlineData("seekBy", -10.0, null, null, true)]
    [InlineData("audio", null, -1, null, false)]
    [InlineData("subtitle", null, -1, null, true)]
    [InlineData("subtitle", null, -2, null, false)]
    [InlineData("key", null, null, "ok", true)]
    [InlineData("key", null, null, "power", false)]
    [InlineData("format", null, null, null, false)]
    [InlineData(null, null, null, null, false)]
    public void Only_complete_known_commands_pass(string? type, double? seconds, int? index, string? key, bool valid) =>
        Assert.Equal(valid, new TvRemoteCommand(type, Seconds: seconds, Index: index, Key: key).Problem() is null);

    [Fact]
    public void A_state_with_nonsense_is_refused()
    {
        Assert.Null(new TvRemoteState(Player: true, Position: 3, Duration: 90, Audio: [new TvRemoteTrack(1, "Deutsch")]).Problem());
        Assert.NotNull(new TvRemoteState(Position: -1).Problem());
        Assert.NotNull(new TvRemoteState(Duration: double.NaN).Problem());
        Assert.NotNull(new TvRemoteState(Title: new string('x', 501)).Problem());
        Assert.NotNull(new TvRemoteState(Audio: [new TvRemoteTrack(1, null!)]).Problem());
        Assert.NotNull(new TvRemoteState(Subtitles: Enumerable.Range(0, 101).Select(i => new TvRemoteTrack(i, "x")).ToList()).Problem());
    }
}
