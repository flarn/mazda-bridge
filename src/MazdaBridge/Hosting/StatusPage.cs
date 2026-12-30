using MazdaBridge.Domain;
using MazdaBridge.Mazda;
using MazdaBridge.Mqtt;

namespace MazdaBridge.Hosting;

internal sealed record Observation(DateTimeOffset At, string Operation, int? StatusCode, double DurationMs, string? Failure);
internal sealed class RequestStats
{
    private readonly Queue<Observation> recent = new();
    private long total, failed, limited;
    private double duration;
    private DateTimeOffset? success, failure;
    private string? reason;
    internal void Add(Observation request)
    {
        lock (recent)
        {
            total++;
            duration += request.DurationMs;
            if (request.Failure == null) success = request.At;
            else
            {
                failed++;
                failure = request.At;
                reason = request.Failure;
                if (request.StatusCode == 429) limited++;
            }
            recent.Enqueue(request);
            if (recent.Count > 20) recent.Dequeue();
        }
    }

    internal object Report(DateTimeOffset startedAt, DateTimeOffset observedAt, bool mqttConnected,
        DateTimeOffset? nextPollAt, AuthStatus auth, bool controlsEnabled, BridgeSnapshot snapshot,
        IReadOnlyDictionary<string, LastCommand> commands, bool stale)
    {
        lock (recent)
        {
            bool? apiReachable = recent.Count == 0 ? null : recent.Last().Failure is null;
            return new
            {
                startedAt,
                observedAt,
                apiReachable,
                mqttConnected,
                vehicleCount = snapshot.Vehicles.Count,
                lastSuccessAt = success,
                lastFailureAt = failure,
                lastFailure = reason,
                nextPollAt,
                nextStatePollAt = nextPollAt,
                requestCount = total,
                requestFailures = failed,
                rateLimitedResponses = limited,
                averageDurationMs = total == 0 ? 0 : duration / total,
                recentRequests = recent.ToArray(),
                controlsEnabled,
                auth,
                vehicles = snapshot.States.Select(v => new
                {
                    id = v.VehicleId,
                    name = "Mazda",
                    model = (string?)null,
                    v.IsOnline,
                    v.VehicleUpdatedAt,
                    v.BridgeUpdatedAt,
                    dataFreshness = stale ? "stale" : Freshness(v, observedAt),
                    v.BatteryPercent,
                    v.EstimatedRangeKm,
                    v.IsPluggedIn,
                    v.IsCharging,
                    v.ChargingPowerKw,
                    v.RemainingChargeTimeMinutes,
                    v.AcChargeLimitPercent,
                    v.IsLocked,
                    v.IsClimateOn,
                    v.CabinTemperatureCelsius,
                    v.OutsideTemperatureCelsius,
                    v.TargetTemperatureCelsius,
                    openings = Openings(v),
                    v.AuxiliaryBatteryPercent,
                    v.IsTirePressureLow,
                    lastCommand = commands.GetValueOrDefault(v.VehicleId)
                }).ToArray()
            };
        }
    }

    internal static string Freshness(VehicleState v, DateTimeOffset now) =>
        v.VehicleUpdatedAt is not { } timestamp ? "unknown" : now - timestamp > TimeSpan.FromMinutes(30) ? "stale" : "current";

    private static string[] Openings(VehicleState v) => new Dictionary<string, bool?>
    {
        ["frontLeftDoor"] = v.IsFrontLeftDoorOpen,
        ["frontRightDoor"] = v.IsFrontRightDoorOpen,
        ["rearLeftDoor"] = v.IsRearLeftDoorOpen,
        ["rearRightDoor"] = v.IsRearRightDoorOpen,
        ["frontLeftWindow"] = v.IsFrontLeftWindowOpen,
        ["frontRightWindow"] = v.IsFrontRightWindowOpen,
        ["rearLeftWindow"] = v.IsRearLeftWindowOpen,
        ["rearRightWindow"] = v.IsRearRightWindowOpen,
        ["hood"] = v.IsHoodOpen,
        ["trunk"] = v.IsTrunkOpen,
        ["sunroof"] = v.IsSunroofOpen,
        ["chargePort"] = v.IsChargePortOpen
    }.Where(x => x.Value == true).Select(x => x.Key).ToArray();
}

internal sealed record LastCommand(string Command, string Status, DateTimeOffset At);

internal static class StatusPage
{
    internal static void Map(WebApplication app, BridgeWorker worker, MazdaClient cloud)
    {
        app.MapGet("/health/live", () => Results.Json(new { live = true }));
        app.MapGet("/health/ready", () => worker.Reason is { } reason
            ? Results.Json(new { reason }, statusCode: 503) : Results.Json(new { ready = true }));
        app.MapGet("/api/status", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(worker.Report());
        });
        app.MapPost("/api/auth/request-otp", async Task<IResult> (HttpContext context) => await Bootstrap(context, false));
        app.MapPost("/api/auth/verify-otp", async Task<IResult> (HttpContext context) => await Bootstrap(context, true));

        async Task<IResult> Bootstrap(HttpContext context, bool verify)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!cloud.Auth.HttpOtpEnabled) return Results.Json(new { errorCode = "http_otp_disabled" }, statusCode: 403);
            try
            {
                var request = context.Request;
                var origin = request.Headers.Origin;
                if ((origin.Count != 0 && !string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase)) ||
                    request.Headers["Sec-Fetch-Site"].Any(v => string.Equals(v, "cross-site", StringComparison.OrdinalIgnoreCase)))
                    throw new CloudError("challenge_unsupported", 403);
                if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
                    !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new CloudError("challenge_unsupported", 415);
                if (request.ContentLength > 4096) throw new CloudError("challenge_unsupported", 413);
                var ct = context.RequestAborted;
                var body = await request.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                if (body.ValueKind != System.Text.Json.JsonValueKind.Object) throw new CloudError("invalid_code", 400);
                if (verify)
                {
                    if (body.Field("code").ValueKind != System.Text.Json.JsonValueKind.String) throw new CloudError("invalid_code", 400);
                    await cloud.Verify(body.Field("code").GetString(), ct);
                }
                else await cloud.Bootstrap(BridgeOptions.Secret("MAZDA_EMAIL"), BridgeOptions.Secret("MAZDA_PASSWORD"), ct);
                var auth = cloud.Auth;
                if (auth.State == "authenticated")
                {
                    worker.Wake();
                    return Results.Json(new { auth.State });
                }
                return Results.Json(new { auth.State, auth.OtpRetryAfterAt, auth.OtpExpiresAt });
            }
            catch (CloudError e) { return Results.Json(new { errorCode = e.Code }, statusCode: e.Status); }
            catch (System.Text.Json.JsonException) { return Results.Json(new { errorCode = "invalid_code" }, statusCode: 400); }
            catch (Exception) { return Results.Json(new { errorCode = "upstream_unavailable" }, statusCode: 503); }
        }
    }
}
