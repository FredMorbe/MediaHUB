using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using MediaCenter.Core;

namespace MediaCenter.App.Services;

// Fernbedienung vom Handy für die TV-App (docs\tv-api.md, „Fernbedienung“; bei Änderungen dort mitpflegen). Die TV-App meldet ihren Stand und hält eine
// wartende Anfrage offen; das Handy liest die Fernseher und schickt Befehle. Nichts davon zählt als Videoabruf: Die Standby-Sperre bleibt unberührt.
public sealed partial class RemoteServer
{
    private const int MaxDeviceText = 100;

    private readonly TvRemoteHub _remote = new();

    private sealed record RemoteStateBody(string? DeviceId, string? Name, TvRemoteState? State);

    private sealed record RemoteLeaveBody(string? DeviceId);

    private sealed record RemoteCommandBody(string? DeviceId, TvRemoteCommand? Command);

    private void MapTvRemoteRoutes(WebApplication app)
    {
        app.MapPost("/api/tv/remote/state", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<RemoteStateBody>();
            if (body is not { DeviceId: { Length: > 0 and <= MaxDeviceText } id, Name: { Length: > 0 and <= MaxDeviceText } name, State: { } state })
            {
                return Results.BadRequest(new { error = "deviceId, name und state sind nötig." });
            }
            if (state.Problem() is { } problem) return Results.BadRequest(new { error = problem });
            return _remote.Report(id, name, state)
                ? Results.Json(new { ok = true })
                : Results.Json(new { error = $"Es sind schon {TvRemoteHub.MaxDevices} Fernseher angemeldet." }, statusCode: StatusCodes.Status409Conflict);
        });

        app.MapGet("/api/tv/remote/wait", async (HttpContext context) =>
        {
            var id = context.Request.Query["device"].ToString();
            // Beim Anhalten des Servers nicht auf das Ende der Wartezeit warten.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);
            try
            {
                var commands = await _remote.WaitAsync(id, TvRemoteHub.PollWait, stop.Token);
                return commands is null
                    ? Results.NotFound(new { error = "Dieser Fernseher hat sich noch nicht gemeldet." })
                    : Results.Json(new { commands });
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPost("/api/tv/remote/leave", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<RemoteLeaveBody>();
            if (body?.DeviceId is not { } id) return Results.BadRequest(new { error = "deviceId ist nötig." });
            _remote.Leave(id);
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/tv/remote/devices", () => Results.Json(new { devices = _remote.Devices() }));

        app.MapPost("/api/tv/remote/command", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<RemoteCommandBody>();
            if (body is not { DeviceId: { } id, Command: { } command }) return Results.BadRequest(new { error = "deviceId und command sind nötig." });
            if (command.Problem() is { } problem) return Results.BadRequest(new { error = problem });
            if (command.Type == "play")
            {
                // Gleich dem Handy sagen, warum es nicht gehen wird, statt den Fernseher in eine Fehlerseite zu schicken.
                var (video, path, _) = await LocateAsync(command.VideoId!.Value);
                if (Unplayable(video, path) is { } refused) return refused;
            }
            return _remote.Send(id, command) switch
            {
                TvRemoteSend.Sent => Results.Json(new { ok = true }),
                TvRemoteSend.Unreachable => Results.NotFound(new { error = "Der Fernseher ist nicht mehr erreichbar." }),
                _ => Results.Json(new { error = "Der Fernseher kommt nicht hinterher. Bitte kurz warten." }, statusCode: StatusCodes.Status429TooManyRequests),
            };
        });
    }
}
