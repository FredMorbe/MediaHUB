using System.IO;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MediaCenter.Core;

namespace MediaCenter.App.Services;

// Die Schnittstelle der Fernseh-App (beschrieben in docs\tv-api.md; bei Änderungen dort mitpflegen). Anmeldung mit PIN über /api/tv/pair, danach
// „Authorization: Bearer <Schlüssel>“; schreibende Aufrufe brauchen wie die Weboberfläche den Kopf „X-MC: 1“. Alles zeigt die Bibliothek des gerade
// am PC gewählten Profils. Den Fortschritt meldet die App an /api/progress.
public sealed partial class RemoteServer
{
    /// <summary>So viele Titel stehen in der Reihe „Zuletzt hinzugefügt“.</summary>
    private const int RecentCount = 20;

    private const int MaxWatchedIds = 2000;

    private sealed record PairBody(string? Pin);

    private sealed record WatchedBody(long[]? VideoIds, bool Watched);

    private sealed record WatchlistBody(long TitleId, bool On);

    private sealed record SubtitleDelayBody(double Seconds);

    /// <summary>Wie viele ausgezogene Untertitelspuren im Speicher bleiben: Jede Änderung des Zeitversatzes holt dieselbe Spur noch einmal.</summary>
    private const int MaxCachedSubtitleStreams = 4;

    private readonly Dictionary<(string Path, int Stream, long Written), IReadOnlyList<SrtCue>> _embeddedCues = new();

    private void MapTvRoutes(WebApplication app)
    {
        app.MapPost("/api/tv/pair", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<PairBody>();
            var client = context.Connection.RemoteIpAddress?.ToString() ?? "unbekannt";
            var login = access.TryLogin(client, body?.Pin);
            return login.Ok
                ? Results.Json(new { ok = true, token = login.Token, serverId = access.ServerId, serverName = Environment.MachineName })
                : LoginFailed(login);
        });

        app.MapGet("/api/tv/status", async () => Results.Json(await host.OnUiAsync(() =>
        {
            var model = host.Services.Model;
            return new
            {
                serverId = access.ServerId, serverName = Environment.MachineName, version = AppInfo.Version, api = DiscoveryResponder.ApiVersion,
                revision = model.Revision, profile = new { id = model.Profile.Id, name = model.Profile.Name, kids = model.Profile.Kids },
            };
        })));

        app.MapGet("/api/tv/home", async () => Results.Json(await host.OnUiAsync(TvHome)));
        app.MapGet("/api/tv/library", async () => Results.Json(await host.OnUiAsync(TvLibrary)));

        app.MapGet("/api/tv/title/{id:long}", async (long id) =>
        {
            var detail = await host.OnUiAsync(() => TvTitle(id));
            return detail is null ? Results.NotFound(new { error = "Titel nicht gefunden." }) : Results.Json(detail);
        });

        app.MapGet("/api/tv/video/{id:long}", (long id, HttpContext context) => TvVideo(id, context));
        app.MapMethods("/api/tv/file/{id:long}", new[] { "GET", "HEAD" }, (long id, HttpContext context) => TvFile(id, context));
        app.MapGet("/api/tv/remux/{id:long}", (long id, HttpContext context) => TvRemuxStream(id, context));
        app.MapGet("/api/tv/subtitle/{id:long}/{index:int}.vtt", (long id, int index, HttpContext context) => TvSubtitle(id, index, context));
        app.MapGet("/api/tv/subtitle/{id:long}/stream/{streamIndex:int}.vtt", (long id, int streamIndex, HttpContext context) => TvEmbeddedSubtitle(id, streamIndex, context));

        app.MapPost("/api/tv/video/{id:long}/subtitle-delay", async (long id, HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<SubtitleDelayBody>();
            if (body is null) return Results.BadRequest(new { error = "Anfrage ohne Inhalt." });
            SubtitleAdjustment changed;
            try
            {
                changed = new SubtitleAdjustment(DelaySeconds: Math.Round(body.Seconds, 1)).Validated();
            }
            catch (ArgumentOutOfRangeException)
            {
                return DelayOutOfRange("seconds");
            }
            var done = await host.OnUiAsync(() =>
            {
                if (FindVideo(id) is null) return false;
                // Größe und Höhe gelten am PC-Bildschirm und bleiben, wie sie sind; nur der Zeitversatz gehört zur Untertitel-Datei.
                var db = host.Services.Model.Db;
                db.SaveSubtitleAdjustment(id, db.GetSubtitleAdjustment(id) with { DelaySeconds = changed.DelaySeconds });
                return true;
            });
            return done ? Results.Json(new { ok = true }) : Results.NotFound(new { error = "Video nicht gefunden." });
        });

        app.MapGet("/api/tv/art/{id:long}/{kind}", async (long id, string kind, HttpContext context) =>
        {
            if (kind is not ("poster" or "backdrop")) return Results.NotFound();
            var path = await host.OnUiAsync(() =>
            {
                var model = host.Services.Model;
                if (model.FindTitle(id) is null) return null;
                return kind == "poster" ? model.BestCover(id)?.Path : model.ArtPath(ArtworkOwner.Title, id, ArtworkKind.Landscape);
            });
            return Image(path, context);
        });

        app.MapGet("/api/tv/still/{id:long}", async (long id, HttpContext context) =>
        {
            var path = await host.OnUiAsync(() => FindVideo(id) is null ? null : host.Services.Model.ArtPath(ArtworkOwner.Video, id, ArtworkKind.Landscape));
            return Image(path, context);
        });

        app.MapPost("/api/tv/watched", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<WatchedBody>();
            if (body?.VideoIds is not { Length: > 0 and <= MaxWatchedIds } ids) return Results.BadRequest(new { error = $"videoIds braucht 1 bis {MaxWatchedIds} Einträge." });
            var done = await host.OnUiAsync(() =>
            {
                var visible = host.Services.Model.VideosByTitle.Values.SelectMany(v => v).Select(v => v.VideoId).ToHashSet();
                if (!ids.All(visible.Contains)) return false;
                host.Services.Model.Db.SetVideosWatched(ids, body.Watched);
                host.LibraryChangedRemotely();
                return true;
            });
            return done ? Results.Json(new { ok = true }) : Results.NotFound(new { error = "Video nicht gefunden." });
        });

        app.MapPost("/api/tv/watchlist", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<WatchlistBody>();
            if (body is null) return Results.BadRequest(new { error = "Anfrage ohne Inhalt." });
            var done = await host.OnUiAsync(() =>
            {
                var model = host.Services.Model;
                if (model.FindTitle(body.TitleId) is null) return false;
                model.SetOnWatchlist(body.TitleId, body.On);
                return true;
            });
            return done ? Results.Json(new { ok = true }) : Results.NotFound(new { error = "Titel nicht gefunden." });
        });

        MapTvRemoteRoutes(app);
    }

    // --- Bibliothek (Oberflächen-Thread) -------------------------------------------------------------------

    private List<object> Summaries(IEnumerable<TitleRow> titles)
    {
        var model = host.Services.Model;
        var states = model.WatchStatesByTitle();
        return titles.Select(t => Summary(t, states.GetValueOrDefault(t.Id))).ToList();
    }

    private object Summary(TitleRow title, WatchState state)
    {
        var model = host.Services.Model;
        return new
        {
            id = title.Id, kind = title.Kind == TitleKind.Movie ? "movie" : "series", name = title.Name, year = title.Year, meta = model.MetaOf(title),
            genres = model.GenresOf(title.Id), rating = model.Infos.GetValueOrDefault(title.Id)?.Rating,
            watched = state.ToString(), onWatchlist = model.IsOnWatchlist(title.Id), online = model.IsOnline(title.Id),
            poster = model.BestCover(title.Id) is null ? null : $"/api/tv/art/{title.Id}/poster",
            backdrop = model.ArtPath(ArtworkOwner.Title, title.Id, ArtworkKind.Landscape) is null ? null : $"/api/tv/art/{title.Id}/backdrop",
        };
    }

    private object TvHome()
    {
        var model = host.Services.Model;
        var states = model.WatchStatesByTitle();
        var continueWatching = model.Db.GetContinueWatching()
            .Select(c => (Item: c, Title: model.FindTitle(c.TitleId)))
            .Where(x => x.Title is not null)
            .Select(x => new
            {
                title = Summary(x.Title!, states.GetValueOrDefault(x.Title!.Id)),
                videoId = x.Item.VideoId, season = x.Item.Season, episode = x.Item.Episode, position = x.Item.PositionSeconds, duration = x.Item.DurationSeconds,
            }).ToList();

        return new
        {
            revision = model.Revision,
            continueWatching,
            watchlist = Summaries(model.WatchlistTitles()),
            recentlyAdded = Summaries(TitleOrdering.Order(model.Titles, TitleSort.Added, model.Ratings(), model.Heights()).Take(RecentCount)),
        };
    }

    private object TvLibrary()
    {
        var model = host.Services.Model;
        return new
        {
            revision = model.Revision,
            titles = Summaries(model.Titles.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)),
            collections = model.Collections.Select(c => new { id = c.Id, name = c.Name, titleIds = model.CollectionItems.GetValueOrDefault(c.Id) ?? new List<long>() }).ToList(),
        };
    }

    private object? TvTitle(long id)
    {
        var model = host.Services.Model;
        if (model.FindTitle(id) is not { } title) return null;

        var info = model.Infos.GetValueOrDefault(id);
        var playback = model.Db.GetAllPlayback();
        var texts = model.Db.GetEpisodeInfos(id).ToDictionary(e => (e.Season, e.Episode));
        var ordered = model.VideosOf(id).OrderBy(v => v.Season ?? 0).ThenBy(v => v.Episode ?? 0).ThenBy(v => v.VideoId).ToList();

        // Weiter geht es mit dem angefangenen Video, sonst mit dem ersten ungesehenen (Extras in Staffel 0 zuletzt), sonst von vorn.
        var started = model.Db.GetContinueWatching().FirstOrDefault(c => c.TitleId == id)?.VideoId;
        var unwatched = ordered.Where(v => playback.GetValueOrDefault(v.VideoId)?.Watched != true).OrderBy(v => v.Season == 0).FirstOrDefault();

        var videos = ordered.Select(v =>
        {
            var state = playback.GetValueOrDefault(v.VideoId);
            var text = v.Season is { } s && v.Episode is { } e ? texts.GetValueOrDefault((s, e)) : null;
            var online = model.PathOf(v) is not null;
            return new
            {
                id = v.VideoId, season = v.Season, episode = v.Episode, name = text?.Name, summary = text?.Summary, duration = v.DurationSeconds,
                position = state?.PositionSeconds ?? 0, watched = state?.Watched ?? false, playable = online && v.Disc == DiscKind.None,
                problem = v.Disc != DiscKind.None ? "DVDs und Blu-rays spielt nur der PC ab." : online ? null : "Die Datei ist gerade nicht erreichbar.",
                width = v.Width, height = v.Height, videoCodec = v.VideoCodec, hdr = v.Hdr == HdrFormat.None ? null : v.Hdr.Label(),
                still = model.ArtPath(ArtworkOwner.Video, v.VideoId, ArtworkKind.Landscape) is null ? null : $"/api/tv/still/{v.VideoId}",
            };
        }).ToList();

        return new
        {
            title = Summary(title, WatchStates.Of(ordered, playback)),
            plot = info?.Plot, director = info?.Director, cast = info?.Cast, trailerKey = info?.TrailerKey,
            nextVideoId = started ?? unwatched?.VideoId ?? ordered.FirstOrDefault()?.VideoId,
            videos,
        };
    }

    // --- Wiedergabe ----------------------------------------------------------------------------------------

    private VideoRow? FindVideo(long id) => host.Services.Model.VideosByTitle.Values.SelectMany(v => v).FirstOrDefault(v => v.VideoId == id);

    private Task<(VideoRow? Video, string? Path, PlaybackPreferences Preferences)> LocateAsync(long id) => host.OnUiAsync(() =>
    {
        var video = FindVideo(id);
        return (video, video is null ? null : host.Services.Model.PathOf(video), host.Services.Settings.Playback);
    });

    private static IResult? Unplayable(VideoRow? video, string? path)
    {
        if (video is null || path is null) return Results.NotFound(new { error = "Video nicht gefunden oder nicht erreichbar." });
        return video.Disc == DiscKind.None ? null
            : Results.Json(new { error = "DVDs und Blu-rays spielt nur der PC ab." }, statusCode: StatusCodes.Status415UnsupportedMediaType);
    }

    /// <summary>
    /// Untertitel-Dateien zum Video, die sich als WebVTT ausliefern lassen: selbst hinzugefügte (<c>Stored</c>) und in <c>All</c> danach die neben
    /// der Datei. Die Stelle in <c>All</c> steht in der Adresse.
    /// </summary>
    private (List<string> Stored, List<string> All) ExternalSubtitles(long videoId, string path)
    {
        var stored = host.Services.Subtitles.List(videoId).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".srt" or ".ass" or ".ssa" or ".vtt").ToList();
        return (stored, stored.Concat(CastTracks.FindSidecars(path).Except(stored, StringComparer.OrdinalIgnoreCase)).ToList());
    }

    private async Task<(ProbeResult? Probe, IResult? Error)> ProbeForTvAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await host.Services.Probe.ProbeAsync(path, ct), null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or InvalidDataException or FileNotFoundException)
        {
            return (null, Results.Json(new { error = $"Die Datei lässt sich nicht lesen: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError));
        }
    }

    /// <summary>Alles zum Abspielen eines Videos: Datei, Spuren mit der Vorauswahl nach den Einstellungen des PCs, gemerkte Stelle und nächste Folge.</summary>
    private async Task<IResult> TvVideo(long id, HttpContext context)
    {
        var (video, path, preferences) = await LocateAsync(id);
        if (Unplayable(video, path) is { } refused) return refused;
        var (probe, error) = await ProbeForTvAsync(path!, context.RequestAborted);
        if (probe is null) return error!;

        var (stored, externals) = ExternalSubtitles(id, path!);
        var tracks = CastTracks.Build(probe, CastTracks.PreferredAudioStream(probe, preferences), stored, externals, preferences, includeImageSubtitles: true).Tracks;
        var (state, next, episodeName, subtitleDelay) = await host.OnUiAsync(() =>
        {
            var model = host.Services.Model;
            var following = video!.TitleId is { } titleId ? EpisodeOrder.Next(model.VideosOf(titleId), video)?.VideoId : null;
            var name = video.TitleId is { } owner && video.Season is { } s && video.Episode is { } e
                ? model.Db.GetEpisodeInfos(owner).FirstOrDefault(x => x.Season == s && x.Episode == e)?.Name
                : null;
            return (model.Db.GetPlayback(id), following, name, model.Db.GetSubtitleAdjustment(id).DelaySeconds);
        });

        return Results.Json(new
        {
            id, titleId = video!.TitleId, title = video.TitleName ?? video.ParsedTitle, season = video.Season, episode = video.Episode, episodeName,
            duration = probe.DurationSeconds ?? video.DurationSeconds,
            position = state is { Watched: false } ? state.PositionSeconds : 0, watched = state?.Watched ?? false, nextVideoId = next,
            file = new
            {
                url = $"/api/tv/file/{id}", contentType = VideoContentTypes.Of(path!), size = new FileInfo(path!).Length, container = probe.Container,
                videoCodec = probe.Video?.Codec, width = probe.Video?.Width, height = probe.Video?.Height, hdr = probe.Hdr == HdrFormat.None ? null : probe.Hdr.Label(),
            },
            subtitleDelay,
            remuxUrl = $"/api/tv/remux/{id}",
            transcodeUrl = $"/api/stream/{id}",
            audio = tracks.Where(t => t.Type == "audio").Select(t => new
            {
                streamIndex = t.FfIndex, codec = t.Codec, channels = t.Channels, language = t.Language?.Codes.FirstOrDefault() ?? t.Lang, label = t.Label,
                isDefault = t.Default, selected = t.Selected,
            }).ToList(),
            subtitles = tracks.Where(t => t.Type == "sub").Select(t => new
            {
                external = t.External, streamIndex = t.External ? null : t.FfIndex,
                url = t.File is { } file ? $"/api/tv/subtitle/{id}/{externals.IndexOf(file)}.vtt"
                    : t.FfIndex is { } stream && SubtitleExtractor.IsText(t.Codec) ? $"/api/tv/subtitle/{id}/stream/{stream}.vtt" : null,
                codec = t.Codec, text = t.External || SubtitleExtractor.IsText(t.Codec), language = t.Language?.Codes.FirstOrDefault() ?? t.Lang, label = t.Label,
                isDefault = t.Default, forced = t.IsForced, selected = t.Selected,
            }).ToList(),
        });
    }

    private async Task<IResult> TvFile(long id, HttpContext context)
    {
        var (video, path, _) = await LocateAsync(id);
        if (Unplayable(video, path) is { } refused) return refused;
        try
        {
            return SendFile(context, path!, VideoContentTypes.Of(path!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { error = $"Die Datei lässt sich nicht öffnen: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private async Task<IResult> TvRemuxStream(long id, HttpContext context)
    {
        var (video, path, _) = await LocateAsync(id);
        if (Unplayable(video, path) is { } refused) return refused;

        int? audio = null;
        if (context.Request.Query.TryGetValue("audio", out var text))
        {
            if (!int.TryParse(text.ToString(), out var number)) return Results.BadRequest(new { error = "audio braucht eine Streamnummer." });
            audio = number;
        }
        var (probe, error) = await ProbeForTvAsync(path!, context.RequestAborted);
        if (probe is null) return error!;

        var start = StartOf(context);
        double? lead = null;
        if (start > 0 && probe.Video is { } picture)
        {
            try
            {
                lead = await host.Services.Probe.KeyframeLeadAsync(path!, picture.Index, start, probe.StartSeconds ?? 0, context.RequestAborted);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or FileNotFoundException)
            {
                return Results.Json(new { error = $"Die Datei lässt sich nicht lesen: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        IReadOnlyList<string> arguments;
        try
        {
            arguments = TvRemux.FfmpegArguments(probe, path!, audio, start, lead);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        return await PipeFfmpeg(context, arguments, TvRemux.ContentType, "Bild kopiert, Ton zu AAC umgewandelt.");
    }

    private async Task<IResult> TvSubtitle(long id, int index, HttpContext context)
    {
        var (video, path, _) = await LocateAsync(id);
        if (Unplayable(video, path) is { } refused) return refused;

        var files = ExternalSubtitles(id, path!).All;
        if (index < 0 || index >= files.Count) return Results.NotFound(new { error = "Untertitel nicht gefunden." });
        if (ShiftOf(context) is not { } shift) return DelayOutOfRange("delay");
        try
        {
            var cues = await host.Services.SubtitleText.FromFileAsync(files[index], context.RequestAborted);
            return Results.Text(WebVtt.Format(cues, shift), "text/vtt; charset=utf-8", Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            return Results.Json(new { error = $"Der Untertitel lässt sich nicht lesen: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>Eine eingebaute Textspur als WebVTT. ffmpeg liest dafür die ganze Datei; deshalb merkt sich der Server die letzten Spuren.</summary>
    private async Task<IResult> TvEmbeddedSubtitle(long id, int streamIndex, HttpContext context)
    {
        var (video, path, _) = await LocateAsync(id);
        if (Unplayable(video, path) is { } refused) return refused;
        if (ShiftOf(context) is not { } shift) return DelayOutOfRange("delay");

        var (probe, error) = await ProbeForTvAsync(path!, context.RequestAborted);
        if (probe is null) return error!;
        var stream = probe.Streams.FirstOrDefault(s => s.Type == "subtitle" && s.Index == streamIndex);
        if (stream is null) return Results.NotFound(new { error = "Untertitelspur nicht gefunden." });
        if (!SubtitleExtractor.IsText(stream.Codec)) return Results.BadRequest(new { error = $"Die Spur ({stream.Codec}) ist ein Bilduntertitel und lässt sich nicht als Text liefern." });

        try
        {
            var key = (path!, streamIndex, File.GetLastWriteTimeUtc(path!).Ticks);
            IReadOnlyList<SrtCue>? cues;
            lock (_embeddedCues) _embeddedCues.TryGetValue(key, out cues);
            if (cues is null)
            {
                cues = await host.Services.SubtitleText.FromStreamAsync(path!, streamIndex, context.RequestAborted);
                lock (_embeddedCues)
                {
                    if (_embeddedCues.Count >= MaxCachedSubtitleStreams) _embeddedCues.Clear();
                    _embeddedCues[key] = cues;
                }
            }
            return Results.Text(WebVtt.Format(cues, shift), "text/vtt; charset=utf-8", Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            return Results.Json(new { error = $"Der Untertitel lässt sich nicht lesen: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>Verschiebung der Zeiten aus <c>start</c> und <c>delay</c> der Anfrage; null, wenn <c>delay</c> keine Zahl im erlaubten Bereich ist.</summary>
    private static double? ShiftOf(HttpContext context)
    {
        var delay = 0.0;
        var text = context.Request.Query["delay"].ToString();
        if (text.Length > 0 && !double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out delay)) return null;
        try
        {
            return TvSubtitleTiming.ShiftFor(StartOf(context), delay);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static IResult DelayOutOfRange(string name) =>
        Results.BadRequest(new { error = $"{name} braucht eine Zahl zwischen -{SubtitleAdjustment.MaxDelaySeconds:0} und {SubtitleAdjustment.MaxDelaySeconds:0} Sekunden." });

    private static IResult Image(string? path, HttpContext context)
    {
        if (path is null || !File.Exists(path)) return Results.NotFound();
        context.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.File(path, MimeOf(path), lastModified: File.GetLastWriteTimeUtc(path));
    }
}
