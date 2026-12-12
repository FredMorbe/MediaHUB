using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MediaCenter.Core;

namespace MediaCenter.Core.Tests;

public class DiscoveryTests
{
    private static readonly DiscoveryAnswer Answer = new("MediaCenter", DiscoveryResponder.ApiVersion, "0123456789abcdef0123456789abcdef", "WOHNZIMMER", 8484, "0.18.0");

    private static async Task<string?> Ask(int port, string question, int waitMs)
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(Encoding.ASCII.GetBytes(question), new IPEndPoint(IPAddress.Loopback, port));
        using var timeout = new CancellationTokenSource(waitMs);
        try
        {
            return Encoding.UTF8.GetString((await client.ReceiveAsync(timeout.Token)).Buffer);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    [Fact]
    public async Task The_question_gets_the_server_as_json()
    {
        await using var responder = DiscoveryResponder.Start(IPAddress.Loopback, 0, Answer, ex => throw ex);

        var reply = await Ask(responder.Port, DiscoveryResponder.Question, 5000);

        using var json = JsonDocument.Parse(Assert.IsType<string>(reply));
        Assert.Equal("MediaCenter", json.RootElement.GetProperty("app").GetString());
        Assert.Equal(Answer.Id, json.RootElement.GetProperty("id").GetString());
        Assert.Equal("WOHNZIMMER", json.RootElement.GetProperty("name").GetString());
        Assert.Equal(8484, json.RootElement.GetProperty("port").GetInt32());
        Assert.Equal(DiscoveryResponder.ApiVersion, json.RootElement.GetProperty("api").GetInt32());
    }

    [Fact]
    public async Task Other_messages_get_no_answer_and_the_search_keeps_running()
    {
        await using var responder = DiscoveryResponder.Start(IPAddress.Loopback, 0, Answer, ex => throw ex);

        Assert.Null(await Ask(responder.Port, "HALLO", 400));
        Assert.Null(await Ask(responder.Port, DiscoveryResponder.Question + "x", 400));
        Assert.NotNull(await Ask(responder.Port, DiscoveryResponder.Question, 5000));
    }

    [Fact]
    public async Task A_used_port_is_a_loud_error_and_a_stopped_search_frees_it()
    {
        var first = DiscoveryResponder.Start(IPAddress.Loopback, 0, Answer, ex => throw ex);
        var port = first.Port;
        Assert.Throws<SocketException>(() => DiscoveryResponder.Start(IPAddress.Loopback, port, Answer, ex => throw ex));

        await first.DisposeAsync();

        await using var second = DiscoveryResponder.Start(IPAddress.Loopback, port, Answer, ex => throw ex);
        Assert.NotNull(await Ask(port, DiscoveryResponder.Question, 5000));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.178.20", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("::ffff:192.168.1.2", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void Only_home_network_senders_count(string address, bool home) =>
        Assert.Equal(home, DiscoveryResponder.IsHomeNetwork(IPAddress.Parse(address)));
}

public class ServerIdTests
{
    [Fact]
    public void The_id_survives_saving_and_revoking_all_devices()
    {
        var access = new RemoteAccess();
        var id = access.ServerId;

        access.RevokeAll();

        Assert.Equal(32, id.Length);
        Assert.Equal(id, access.ServerId);
        Assert.Equal(id, new RemoteAccess(access.State).ServerId);
    }

    [Fact]
    public void A_state_from_an_older_version_keeps_pin_and_devices_and_gets_an_id()
    {
        var old = JsonSerializer.Deserialize<RemoteAccessState>("""{"Pin":"12345678","TokenHashes":["abc"]}""")!;

        var access = new RemoteAccess(old);

        Assert.Equal("12345678", access.Pin);
        Assert.Equal(1, access.DeviceCount);
        Assert.Equal(32, access.ServerId.Length);
    }
}

public class TvStreamingTests
{
    private static ProbeResult Probe(int channels = 6, bool audio = true)
    {
        var streams = new List<StreamInfo> { new(0, "video", "hevc", "Main 10", 3840, 2160, null, null, null, true, false, "smpte2084") };
        if (audio)
        {
            streams.Add(new StreamInfo(1, "audio", "dts", null, null, null, channels, "ger", null, true, false, null));
            streams.Add(new StreamInfo(2, "audio", "ac3", null, null, null, 2, "eng", null, false, false, null));
        }
        return new ProbeResult(100, "matroska", streams);
    }

    private static string Joined(IReadOnlyList<string> args) => string.Join(' ', args);

    [Fact]
    public void Remux_copies_the_picture_and_turns_the_default_track_into_aac()
    {
        var args = Joined(TvRemux.FfmpegArguments(Probe(), "film.mkv", null, 0, null));

        Assert.Contains("-map 0:0 -map 0:1 -c:v copy -c:a aac -b:a 448k", args);
        Assert.DoesNotContain("-ss", args);
        Assert.DoesNotContain("-ac", args);
        Assert.EndsWith("-f matroska pipe:1", args);
    }

    [Fact]
    public void Remux_takes_the_wanted_track_and_start_and_forces_standard_51_layout()
    {
        Assert.Contains("-map 0:2 -c:v copy -c:a aac -b:a 192k", Joined(TvRemux.FfmpegArguments(Probe(), "film.mkv", 2, 0, null)));
        Assert.Contains("-ss 90.500 -i film.mkv", Joined(TvRemux.FfmpegArguments(Probe(), "film.mkv", null, 90.5, null)));
        Assert.Contains("-af aformat=channel_layouts=5.1", Joined(TvRemux.FfmpegArguments(Probe(channels: 8), "film.mkv", null, 0, null)));
        Assert.DoesNotContain("-af", Joined(TvRemux.FfmpegArguments(Probe(channels: 2), "film.mkv", null, 0, null)));
    }

    [Fact]
    public void Remux_without_audio_works_and_an_unknown_track_or_missing_picture_is_an_error()
    {
        Assert.DoesNotContain("-c:a", Joined(TvRemux.FfmpegArguments(Probe(audio: false), "film.mkv", null, 0, null)));
        Assert.Throws<ArgumentException>(() => TvRemux.FfmpegArguments(Probe(), "film.mkv", 0, 0, null));
        Assert.Throws<InvalidDataException>(() => TvRemux.FfmpegArguments(new ProbeResult(1, "mp3", Array.Empty<StreamInfo>()), "a.mp3", null, 0, null));
    }

    [Theory]
    [InlineData(36.9, 6.9, true)]
    [InlineData(90.0, 30.0, true)]
    [InlineData(95.0, 35.0, false)] // Weiter zurück läuft die 16-Bit-Zeit eines Matroska-Blocks über.
    [InlineData(36.9, null, false)]
    [InlineData(0.0, 0.0, false)]
    public void Remux_keeps_the_picture_before_the_start_only_while_it_fits_into_a_matroska_block(double start, double? lead, bool kept)
    {
        var args = Joined(TvRemux.FfmpegArguments(Probe(), "film.mkv", null, start, lead));

        Assert.Equal(kept, args.Contains("-avoid_negative_ts disabled -f matroska"));
    }

    [Theory]
    [InlineData("a.MKV", "video/x-matroska")]
    [InlineData("a.m4v", "video/mp4")]
    [InlineData("a.m2ts", "video/mp2t")]
    [InlineData("a.unbekannt", "application/octet-stream")]
    public void Content_types_follow_the_extension(string path, string expected) => Assert.Equal(expected, VideoContentTypes.Of(path));

    [Fact]
    public void Every_video_extension_of_the_library_has_a_content_type() =>
        Assert.All(MediaExtensions.Video, extension => Assert.StartsWith("video/", VideoContentTypes.Of("film" + extension)));

    [Fact]
    public void Activity_counts_for_thirty_minutes_after_the_last_read()
    {
        var now = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
        var activity = new StreamActivity(() => now);
        Assert.False(activity.Recent);

        activity.Touch();
        now = now.AddMinutes(29);
        Assert.True(activity.Recent);

        now = now.AddMinutes(2);
        Assert.False(activity.Recent);
    }

    [Fact]
    public async Task Reading_a_file_through_the_stream_counts_as_activity_and_seeks_like_the_file()
    {
        var activity = new StreamActivity();
        await using var stream = new ActivityStream(new MemoryStream(new byte[] { 1, 2, 3, 4 }), activity);
        stream.Seek(2, SeekOrigin.Begin);
        Assert.False(activity.Recent);

        var buffer = new byte[4];
        var read = await stream.ReadAsync(buffer);

        Assert.Equal(2, read);
        Assert.Equal(3, buffer[0]);
        Assert.Equal(4, stream.Length);
        Assert.True(activity.Recent);
    }

    [Fact]
    public void Image_subtitles_are_listed_only_for_the_tv_app()
    {
        var probe = new ProbeResult(100, "matroska", new[]
        {
            new StreamInfo(0, "video", "h264", "High", 1920, 1080, null, null, null, true, false, "bt709"),
            new StreamInfo(1, "subtitle", "hdmv_pgs_subtitle", null, null, null, null, "ger", null, false, false, null),
            new StreamInfo(2, "subtitle", "subrip", null, null, null, null, "eng", null, false, false, null),
        });
        var preferences = new PlaybackPreferences(null, default, "de");

        var cast = CastTracks.Build(probe, null, Array.Empty<string>(), Array.Empty<string>(), preferences);
        var tv = CastTracks.Build(probe, null, Array.Empty<string>(), Array.Empty<string>(), preferences, includeImageSubtitles: true);

        Assert.Equal(new int?[] { 2 }, cast.Tracks.Select(t => t.FfIndex).ToArray());
        Assert.Equal(new int?[] { 1, 2 }, tv.Tracks.Select(t => t.FfIndex).ToArray());
    }
}
