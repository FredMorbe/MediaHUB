using System.Globalization;

namespace MediaCenter.Core;

/// <summary>Medientyp einer Videodatei, die unverändert an die Fernseh-App geht.</summary>
public static class VideoContentTypes
{
    public static string Of(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".ts" or ".m2ts" => "video/mp2t",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".wmv" => "video/x-ms-wmv",
        _ => "application/octet-stream",
    };
}

/// <summary>
/// Der Ausweg, wenn der Fernseher die Tonspur nicht abspielen kann (z. B. DTS oder TrueHD): Das Bild bleibt unverändert (auch 4K und HDR),
/// nur der Ton wird zu AAC. Heraus kommt ein Matroska-Strom auf der Standardausgabe; Springen startet ihn neu ab der Stelle.
/// </summary>
public static class TvRemux
{
    public const string ContentType = "video/x-matroska";

    /// <summary>
    /// So weit darf der Keyframe vor der Startstelle liegen, damit das Bild davor mit negativer Zeit mitgehen kann: Matroska schreibt die Zeit
    /// eines Blocks in 16 Bit (Millisekunden, gut 32 s), darüber wird der Strom unbrauchbar.
    /// </summary>
    public const double MaxLeadSeconds = 30;

    /// <param name="audioStreamIndex">Gewünschte Tonspur (ffmpeg-Streamnummer); null nimmt die Standardspur der Datei.</param>
    /// <param name="leadSeconds">
    /// Abstand des Keyframes vor <paramref name="startSeconds"/> (<see cref="FfprobeReader.KeyframeLeadAsync"/>). Bis <see cref="MaxLeadSeconds"/>
    /// ist Zeit 0 des Stroms genau die Startstelle: Das kopierte Bild beginnt am Keyframe mit negativer Zeit, der Player dekodiert es, ohne es zu
    /// zeigen. Darüber (oder unbekannt) beginnt der Strom am Keyframe, und Zeit 0 liegt um den Abstand vor der Startstelle.
    /// </param>
    /// <exception cref="InvalidDataException">Die Datei enthält kein Bild.</exception>
    /// <exception cref="ArgumentException">Die Datei hat keine Tonspur mit dieser Nummer.</exception>
    public static IReadOnlyList<string> FfmpegArguments(ProbeResult probe, string input, int? audioStreamIndex, double startSeconds, double? leadSeconds)
    {
        var video = probe.Video ?? throw new InvalidDataException("Die Datei enthält kein Bild.");
        var tracks = probe.Streams.Where(s => s.Type == "audio").ToList();
        var audio = audioStreamIndex is { } wanted
            ? tracks.FirstOrDefault(s => s.Index == wanted) ?? throw new ArgumentException($"Die Datei hat keine Tonspur mit der Nummer {wanted}.", nameof(audioStreamIndex))
            : tracks.FirstOrDefault(s => s.IsDefault) ?? tracks.FirstOrDefault();

        var args = new List<string> { "-v", "error", "-nostdin" };
        if (startSeconds > 0) args.AddRange(new[] { "-ss", startSeconds.ToString("F3", CultureInfo.InvariantCulture) });
        args.AddRange(new[] { "-i", input, "-map", $"0:{video.Index}" });
        if (audio is not null) args.AddRange(new[] { "-map", $"0:{audio.Index}" });
        args.AddRange(new[] { "-c:v", "copy" });
        if (audio is not null)
        {
            args.AddRange(new[] { "-c:a", "aac" });
            // AAC mit mehr als 5.1 Kanälen spielen viele Geräte nicht. Und 5.1(side) (so liegt DTS meist vor) schreibt ffmpegs AAC-Encoder
            // nur über ein PCE-Element (channel_config 0); der AAC-Decoder der Fernseher scheitert daran („Decoder failed: c2.android.aac.decoder“).
            // Mit dem Standardlayout 5.1 steht die Kanalzahl im Standardwert 6.
            args.AddRange(new[] { "-b:a", audio.Channels > 2 ? "448k" : "192k" });
            if (audio.Channels >= 6) args.AddRange(new[] { "-af", "aformat=channel_layouts=5.1" });
        }
        args.AddRange(new[] { "-sn", "-dn" });
        if (startSeconds > 0 && leadSeconds <= MaxLeadSeconds) args.AddRange(new[] { "-avoid_negative_ts", "disabled" });
        args.AddRange(new[] { "-f", "matroska", "pipe:1" });
        return args;
    }
}

/// <summary>
/// Merkt sich, wann zuletzt ein Gerät im Heimnetz Video geholt oder seinen Fortschritt gemeldet hat; solange das höchstens <see cref="Grace"/>
/// her ist, soll der PC nicht in den Standby gehen. Eine Pause am Fernseher überbrückt die Frist, eine über Nacht offene Verbindung nicht.
/// </summary>
public sealed class StreamActivity(Func<DateTime>? clock = null)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(30);

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private long _lastTicks;

    public void Touch() => Interlocked.Exchange(ref _lastTicks, _clock().Ticks);

    public bool Recent
    {
        get
        {
            var last = Interlocked.Read(ref _lastTicks);
            return last != 0 && _clock().Ticks - last < Grace.Ticks;
        }
    }
}

/// <summary>Reicht eine Datei durch und meldet jedes gelesene Stück an <see cref="StreamActivity"/>.</summary>
public sealed class ActivityStream(Stream inner, StreamActivity activity) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        activity.Touch();
        return inner.Read(buffer, offset, count);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        activity.Touch();
        return inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
