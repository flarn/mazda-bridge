using System.Text.Json;
using MazdaBridge.Hosting;

namespace MazdaBridge.Mazda;

internal sealed class CloudError(string code, int status = 503) : Exception(code)
{
    internal string Code => Message;
    internal int Status => status;
}

internal sealed record AuthStatus(string State, bool HttpOtpEnabled, string? SessionSource,
    DateTimeOffset? SessionExpiresAt = null, int Logins = 0, int Renewals = 0,
    DateTimeOffset? OtpRetryAfterAt = null, DateTimeOffset? OtpExpiresAt = null, string? ErrorCode = null);

internal sealed partial class MazdaClient
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly HttpClient auth, api;
    private readonly PrivateStore store;
    private readonly Session session;
    private readonly TimeProvider time;
    private readonly string? pin, loginEmail, loginPassword;
    private string? pendingEmail, pendingToken, pendingRefresh;
    private volatile AuthStatus status;
    internal AuthStatus Auth
    {
        get
        {
            var current = status;
            return current.State == "awaiting_otp" && current.OtpExpiresAt <= time.GetUtcNow()
                ? current with { State = "needs_bootstrap", ErrorCode = "expired_code" } : current;
        }
    }
    internal Func<Task>? SessionExpired { get; set; }
    internal bool Controls => pin is not null;
    internal RequestStats Stats { get; } = new();
    internal DateTimeOffset? Cooldown => session.RetryAfter;
    internal MazdaClient(HttpClient auth, HttpClient api, PrivateStore store, TimeProvider time,
        bool httpOtp = false, string? passcode = null, bool configured = true, string? email = null, string? password = null)
    {
        this.auth = auth;
        this.api = api;
        this.store = store;
        this.time = time;
        loginEmail = email;
        loginPassword = password;
        pin = passcode is { Length: 6 } && passcode.All(char.IsAsciiDigit) ? passcode : null;
        session = store.Load();
        var stored = session.Token is { Length: > 0 } && session.RefreshToken is { Length: > 0 };
        status = new(stored ? "authenticated" : session.ExpiredReason != null ? "session_expired" :
            configured ? "needs_bootstrap" : "unconfigured", httpOtp, stored ? "stored" : null,
            OtpRetryAfterAt: session.OtpRetry, ErrorCode: session.ExpiredReason);
    }

    internal static HttpClient Transport() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 2_000_000 };

    private string Timestamp => time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
    private const string Root = "https://cma-m.iov.changanauto.com.de/cma-app-gw/";

    private async Task<JsonElement> Post(string op, string path, object payload, string? token, CancellationToken ct,
        bool authentication = false)
    {
        if (Cooldown > time.GetUtcNow()) throw new CloudError("rate_limited", 429);
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("deviceid", session.DeviceId.ToString());
        request.Headers.Add("appid", "cma");
        request.Headers.Add("apptype", "IOS");
        request.Headers.Add("devicetype", "iPhone");
        request.Headers.Add("appversion", "V1.2.3");
        request.Headers.Add("accept", "*/*");
        request.Headers.Add("accept-language", "en-US;q=1.0");
        request.Headers.Add("language", "en_US");
        request.Headers.TryAddWithoutValidation("user-agent", "overseas/1.2.3 (com.mazda.mazda6e; build:1; iOS 18.0.0) Alamofire/5.5.0");
        if (token != null) request.Headers.TryAddWithoutValidation("authorization", token);
        var start = time.GetTimestamp();
        int? http = null;
        string? failure = "upstream_unavailable";
        try
        {
            using var response = await (authentication ? auth : api).SendAsync(request, ct);
            http = (int)response.StatusCode;
            if (http == 429)
            {
                var retry = response.Headers.RetryAfter;
                var now = time.GetUtcNow();
                session.RetryAfter = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(15));
                if (session.RetryAfter <= now) session.RetryAfter = now.AddMinutes(1);
                status = status with { ErrorCode = "rate_limited", OtpRetryAfterAt = Cooldown };
                store.Save(session);
                throw new CloudError("rate_limited", 429);
            }
            if (http == 404) throw new CloudError("upstream_unavailable", 404);
            if (http is >= 500 or < 200 or >= 300 and < 400) throw new CloudError("upstream_unavailable");
            JsonElement envelope = default;
            try { envelope = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct)); }
            catch (JsonException) when (http >= 400) { }
            var code = envelope.Field("code").ToString();
            if (code == "APP_1_1_02_005") throw new CloudError("session_displaced", 401);
            if (http is 401 or 403 || code == "APP_1_1_02_004") throw new CloudError("credentials_rejected", 401);
            if (http < 400 && envelope.Field("success").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new CloudError("upstream_unavailable");
            if (http >= 400 || envelope.Field("success").ValueKind != JsonValueKind.True)
                throw new CloudError(op == "verify" ? "invalid_code" : op is "login" or "refresh" ? "credentials_rejected" : "upstream_unavailable", 400);
            if (status.ErrorCode == "rate_limited")
                status = status with { ErrorCode = null, OtpRetryAfterAt = session.OtpRetry };
            failure = null;
            return envelope.Field("data");
        }
        catch (CloudError e) { failure = e.Code; throw; }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new CloudError("upstream_unavailable"); }
        finally { Stats.Add(new(time.GetUtcNow(), op, http, time.GetElapsedTime(start).TotalMilliseconds, failure)); }
    }

    private async Task<JsonElement> Login(string email, string password, CancellationToken ct)
    {
        using var key = session.OpenKey();
        return await Post("login", "cma-app-auth/api/login/email-pass-in/v2", new
        {
            loginTime = Timestamp,
            email = WireCrypto.Encrypt(email),
            password = WireCrypto.Encrypt(password),
            pubKey = WireCrypto.Encode(key.ExportSubjectPublicKeyInfo())
        }, null, ct, true);
    }

    internal async Task Bootstrap(string? email, string? password, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (status.State == "authenticated") throw new CloudError("challenge_unsupported", 409);
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password)) throw new CloudError("credentials_rejected", 400);
            if (session.OtpRetry > time.GetUtcNow() || Cooldown > time.GetUtcNow()) throw new CloudError("rate_limited", 429);
            session.OtpRetry = time.GetUtcNow().AddMinutes(1);
            store.Save(session);
            status = status with { State = "needs_bootstrap", OtpRetryAfterAt = session.OtpRetry, OtpExpiresAt = null, ErrorCode = null };
            var data = await Login(email, password, ct);
            var (token, refresh) = Tokens(data);
            if (data.Field("emailVerify").ValueKind == JsonValueKind.False)
            {
                Activate(token, refresh, false);
                return;
            }
            if (data.Field("emailVerify").ValueKind != JsonValueKind.True) throw new CloudError("challenge_unsupported", 400);
            await Post("otp", "cma-app-user/api/send-email/device-login/send",
                new { email = WireCrypto.Encrypt(email), deviceName = "Home Assistant", loginTime = Timestamp, type = "1" }, token, ct, true);
            pendingEmail = email;
            pendingToken = token;
            pendingRefresh = refresh;
            status = status with { State = "awaiting_otp", OtpExpiresAt = time.GetUtcNow().AddMinutes(10) };
        }
        catch (CloudError e) { if (status.State != "authenticated") status = status with { ErrorCode = e.Code }; throw; }
        finally { gate.Release(); }
    }

    internal async Task Verify(string? code, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (status.State != "awaiting_otp" || status.OtpExpiresAt <= time.GetUtcNow())
            {
                if (status.State == "awaiting_otp") status = status with { State = "needs_bootstrap" };
                throw new CloudError("expired_code", 400);
            }
            code = code?.Trim();
            if (code is not { Length: >= 4 and <= 12 }) throw new CloudError("invalid_code", 400);
            var result = await Post("verify", "cma-app-user/api/login-device/email-verify", new
            {
                authCode = code,
                email = WireCrypto.Encrypt(pendingEmail!),
                deviceName = "Home Assistant",
                deviceModel = "Home Assistant",
                lastLoginTime = Timestamp,
                type = "3"
            }, pendingToken, ct, true);
            if (result.ValueKind != JsonValueKind.True) throw new CloudError("invalid_code", 400);
            Activate(pendingToken!, pendingRefresh!, false);
            pendingEmail = pendingToken = pendingRefresh = null;
        }
        catch (CloudError e) { if (status.State != "authenticated") status = status with { ErrorCode = e.Code }; throw; }
        finally { gate.Release(); }
    }

    private static (string, string) Tokens(JsonElement data)
    {
        if (data.Field("token") is { ValueKind: JsonValueKind.String } token &&
            data.Field("refreshToken") is { ValueKind: JsonValueKind.String } refresh &&
            !string.IsNullOrWhiteSpace(token.GetString()) && !token.ToString().Any(char.IsControl) &&
            !string.IsNullOrWhiteSpace(refresh.GetString()) && !refresh.ToString().Any(char.IsControl))
            return (token.ToString(), refresh.ToString());
        throw new CloudError("credentials_rejected", 401);
    }

    private void Activate(string token, string refresh, bool renewal)
    {
        session.Token = token;
        session.RefreshToken = refresh;
        session.ExpiredReason = null;
        store.Save(session);
        status = new("authenticated", status.HttpOtpEnabled, renewal ? "refresh" : "login",
            Logins: status.Logins + (renewal ? 0 : 1), Renewals: status.Renewals + (renewal ? 1 : 0));
    }

    private async Task Renew(CancellationToken ct)
    {
        JsonElement data;
        try
        {
            data = await Post("refresh", "cma-app-auth/api/auth/refresh-token",
                new { refreshToken = session.RefreshToken }, session.Token, ct, true);
        }
        catch (CloudError e) when (e.Code == "credentials_rejected" &&
            !string.IsNullOrWhiteSpace(loginEmail) && !string.IsNullOrEmpty(loginPassword))
        {
            var now = time.GetUtcNow();
            if (session.ReloginRetryAfter > now || Cooldown > now) throw;
            // Reserve the attempt before sending credentials, including across restarts.
            session.ReloginRetryAfter = now.AddMinutes(10);
            store.Save(session);
            data = await Login(loginEmail, loginPassword, ct);
            if (data.Field("emailVerify").ValueKind != JsonValueKind.False) throw;
        }
        var (token, refresh) = Tokens(data);
        Activate(token, refresh, renewal: true);
    }

    // All callers hold gate for the entire transaction, including token rotation.
    private async Task<JsonElement> Api(string op, string path, object body, CancellationToken ct, bool replay = true)
    {
        if (status.State != "authenticated") throw new CloudError("credentials_rejected", 401);
        try
        {
            try { return await Post(op, path, body, session.Token, ct); }
            catch (CloudError e) when (e.Code == "credentials_rejected")
            {
                await Renew(ct);
                if (!replay) throw new CloudError("upstream_unavailable");
                return await Post(op, path, body, session.Token, ct);
            }
        }
        catch (CloudError e) when (e.Code is "credentials_rejected" or "session_displaced")
        {
            status = status with { State = "session_expired", ErrorCode = e.Code };
            session.ExpiredReason = e.Code;
            session.Token = session.RefreshToken = null;
            latest = latest with
            {
                Vehicles = latest.Vehicles.Select(v => v.Revoke()).ToArray()
            };
            try { store.Save(session); }
            finally { if (SessionExpired != null) await SessionExpired(); }
            throw;
        }
    }
}
