using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCMonitor.Agent;

/// <summary>Where the hub's agent port is: a host name or IP address, and a port.</summary>
internal sealed record HubAddress(string Host, int Port)
{
    public bool IsValid => Port is > 0 and <= 65535
        && Host.Length is > 0 and <= 253
        && Uri.CheckHostName(Host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    public override string ToString() => Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}

/// <summary>How a call to the hub went. Never carries the hub's own error text or reply.</summary>
internal enum HubStatus
{
    Ok,

    /// <summary>401: a wrong or expired code, or a token the hub no longer knows (unpaired).</summary>
    Unauthorized,

    /// <summary>409: the hub already has a paired PC.</summary>
    Conflict,

    /// <summary>429: too many wrong codes from this address.</summary>
    TooManyTries,

    /// <summary>404: for an acknowledgement, the hub has no such command for this PC (any more).</summary>
    NotFound,

    /// <summary>The server's key isn't the pinned one. Nothing was sent on that connection.</summary>
    WrongKey,

    /// <summary>No answer: no network, refused, timed out.</summary>
    Unreachable,

    /// <summary>An answer that wasn't what the API promises: another status, too large, or not the right JSON.</summary>
    BadReply,
}

/// <param name="Why">A short reason for the logs, such as "timed out" or "HTTP 500". Never a secret or a reply.</param>
internal sealed record PairReply(HubStatus Status, string? Why = null, long AgentId = 0, string? Token = null, string? Pin = null)
{
    public override string ToString() => $"{Status} {Why}";
}

internal sealed record CheckinReply(HubStatus Status, string? Why = null, byte[]? Plan = null);

/// <param name="Results">On <see cref="HubStatus.Ok"/>, the hub's answer for each event it was sent.</param>
internal sealed record EventsReply(HubStatus Status, string? Why = null, IReadOnlyList<EventResult>? Results = null);

/// <summary>The hub's agent API (docs/decisions/0002-agent-api.md), behind an interface so the worker can be tested.</summary>
internal interface IHubApi
{
    /// <summary>Pairs with a code. The key seen on the connection that carried the code becomes the pin.</summary>
    Task<PairReply> PairAsync(HubAddress hub, string code, CancellationToken cancellationToken);

    /// <summary>Checks in; on <see cref="HubStatus.Ok"/> the reply is the plan, exactly as received.</summary>
    Task<CheckinReply> CheckinAsync(HubAddress hub, string pin, string token, CheckinBody body, CancellationToken cancellationToken);

    /// <summary>Sends a batch of at most 100 events.</summary>
    Task<EventsReply> SendEventsAsync(HubAddress hub, string pin, string token, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken);

    /// <summary>Acknowledges a command: <c>shown</c> or <c>not_shown</c>.</summary>
    Task<HubStatus> AckAsync(HubAddress hub, string pin, string token, long commandId, string result, CancellationToken cancellationToken);
}

/// <summary>
/// Talks to the hub over HTTPS, trusting only the pinned key.
/// <list type="bullet">
/// <item>The certificate check looks only at the key. Its dates, name and issuer are ignored, so a PC with a wrong
/// clock still reaches its hub. The check runs inside the TLS handshake, so with the wrong key nothing is sent.</item>
/// <item>TLS 1.2 or 1.3; no proxy (the hub is on the home network); no redirects; no cookies.</item>
/// <item>Time limits on connecting and on the whole call, and a size limit on replies.</item>
/// <item>A connection idle for <see cref="ReuseWithin"/> isn't used again, well before the hub closes it (uvicorn
/// closes idle connections after 5 seconds). The calls of one pass share a connection; the next check-in opens its
/// own. Reusing one just as the hub closed it failed the call ("ResponseEnded"), found on the test laptop with
/// check-ins every 5 seconds.</item>
/// </list>
/// </summary>
internal sealed partial class HubClient : IHubApi, IDisposable
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ReuseWithin = TimeSpan.FromSeconds(2);
    public const int MaxReplyBytes = 256 * 1024;
    public const int MaxHeaderKilobytes = 16;

    private readonly TimeSpan _callTimeout;
    private CheckinConnection? _checkin;

    public HubClient()
        : this(CallTimeout)
    {
    }

    internal HubClient(TimeSpan callTimeout) => _callTimeout = callTimeout;

    public async Task<PairReply> PairAsync(HubAddress hub, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hub);
        // A new handler, used once for this one request, that allows a single TLS connection. The pin is taken from
        // that connection: a second handshake on this handler is refused, so the reply can only have come over the
        // connection whose key was recorded.
        var tls = new PairingTls();
        using var handler = NewHandler(tls.Validate, maxConnections: 1);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var body = JsonSerializer.SerializeToUtf8Bytes(new PairBody(code), AgentJson.Default.PairBody);
        var (status, why, reply) = await PostAsync(client, hub, "/agent/v1/pair", body, null, () => false, cancellationToken)
            .ConfigureAwait(false);
        if (status != HubStatus.Ok)
        {
            return new PairReply(status, why);
        }

        PairReplyBody? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(reply, AgentJson.Default.PairReplyBody);
        }
        catch (JsonException)
        {
            parsed = null;
        }

        var pin = tls.Pin;
        return parsed is null || parsed.AgentId <= 0 || !TokenPattern().IsMatch(parsed.Token) || !Pin.IsValid(pin)
            ? new PairReply(HubStatus.BadReply, "the reply to pairing wasn't understood")
            : new PairReply(HubStatus.Ok, null, parsed.AgentId, parsed.Token, pin);
    }

    public async Task<CheckinReply> CheckinAsync(
        HubAddress hub, string pin, string token, CheckinBody body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hub);
        var connection = Connection(hub, pin);
        connection.Tls.WrongKeySeen = false;
        var json = JsonSerializer.SerializeToUtf8Bytes(body, AgentJson.Default.CheckinBody);
        var (status, why, reply) = await PostAsync(
            connection.Client, hub, "/agent/v1/checkin", json, token, () => connection.Tls.WrongKeySeen, cancellationToken)
            .ConfigureAwait(false);
        return new CheckinReply(status, why, status == HubStatus.Ok ? reply : null);
    }

    public async Task<EventsReply> SendEventsAsync(
        HubAddress hub, string pin, string token, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new EventsBody(events), AgentJson.Default.EventsBody);
        var (status, why, reply) = await PostPinnedAsync(hub, pin, token, "/agent/v1/events", json, cancellationToken)
            .ConfigureAwait(false);
        if (status != HubStatus.Ok)
        {
            return new EventsReply(status, why);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(reply, AgentJson.Default.EventsReplyBody);
            return parsed is null
                ? new EventsReply(HubStatus.BadReply, "the reply to the events wasn't understood")
                : new EventsReply(HubStatus.Ok, null, parsed.Results);
        }
        catch (JsonException)
        {
            return new EventsReply(HubStatus.BadReply, "the reply to the events wasn't understood");
        }
    }

    public async Task<HubStatus> AckAsync(
        HubAddress hub, string pin, string token, long commandId, string result, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new AckBody(result), AgentJson.Default.AckBody);
        var path = string.Create(CultureInfo.InvariantCulture, $"/agent/v1/commands/{commandId}/ack");
        var (status, _, _) = await PostPinnedAsync(hub, pin, token, path, json, cancellationToken).ConfigureAwait(false);
        return status;
    }

    private Task<(HubStatus Status, string? Why, byte[] Reply)> PostPinnedAsync(
        HubAddress hub, string pin, string token, string path, byte[] json, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hub);
        var connection = Connection(hub, pin);
        connection.Tls.WrongKeySeen = false;
        return PostAsync(connection.Client, hub, path, json, token, () => connection.Tls.WrongKeySeen, cancellationToken);
    }

    /// <summary>The check-in connection pool, rebuilt whenever the address or the pin changes.</summary>
    private CheckinConnection Connection(HubAddress hub, string pin)
    {
        if (_checkin is { } c && c.Hub == hub && c.Tls.PinnedKey == pin)
        {
            return c;
        }

        _checkin?.Dispose();
        var tls = new CheckinTls(pin);
        var handler = NewHandler(tls.Validate, maxConnections: 2);
        _checkin = new CheckinConnection(hub, tls, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });
        return _checkin;
    }

    private static SocketsHttpHandler NewHandler(RemoteCertificateValidationCallback validate, int maxConnections) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        PreAuthenticate = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = ConnectTimeout,
        MaxConnectionsPerServer = maxConnections,
        MaxResponseHeadersLength = MaxHeaderKilobytes,
        PooledConnectionIdleTimeout = ReuseWithin,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        SslOptions = new SslClientAuthenticationOptions
        {
            // At least TLS 1.2, as the hub requires.
#pragma warning disable CA5398 // The protocols are named on purpose: never anything older than TLS 1.2.
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
#pragma warning restore CA5398
            // The pin replaces the certificate authority, so there is nothing to check for revocation.
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = validate,
        },
    };

    private async Task<(HubStatus Status, string? Why, byte[] Reply)> PostAsync(
        HttpClient client,
        HubAddress hub,
        string path,
        byte[] body,
        string? token,
        Func<bool> wrongKeySeen,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_callTimeout);
        var uri = new UriBuilder(Uri.UriSchemeHttps, hub.Host, hub.Port, path).Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    break;
                case HttpStatusCode.Unauthorized:
                    return (HubStatus.Unauthorized, "HTTP 401", []);
                case HttpStatusCode.Conflict:
                    return (HubStatus.Conflict, "HTTP 409", []);
                case HttpStatusCode.TooManyRequests:
                    return (HubStatus.TooManyTries, "HTTP 429", []);
                case HttpStatusCode.NotFound:
                    return (HubStatus.NotFound, "HTTP 404", []);
                default:
                    return (HubStatus.BadReply, $"HTTP {(int)response.StatusCode}", []);
            }

            if (response.Content.Headers.ContentLength > MaxReplyBytes)
            {
                return (HubStatus.BadReply, "the reply is too large", []);
            }

            var reply = await ReadLimitedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            return reply is null ? (HubStatus.BadReply, "the reply is too large", []) : (HubStatus.Ok, null, reply);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (HubStatus.Unreachable, $"no answer within {_callTimeout.TotalSeconds:0} seconds", []);
        }
        catch (HttpRequestException e)
        {
            return wrongKeySeen()
                ? (HubStatus.WrongKey, "the hub's key isn't the one this PC paired with", [])
                : (HubStatus.Unreachable, Describe(e), []);
        }
        catch (IOException e)
        {
            return (HubStatus.Unreachable, Describe(e), []);
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxReplyBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    /// <summary>A short reason, from the socket error where there is one. Exception texts never hold headers.</summary>
    private static string Describe(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case SocketException s:
                    return s.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => "the connection was refused",
                        SocketError.TimedOut => "connecting timed out",
                        SocketError.HostNotFound or SocketError.NoData => "the hub's name wasn't found",
                        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown =>
                            "no network",
                        _ => $"network error {s.SocketErrorCode}",
                    };
                case AuthenticationException:
                    return "the secure connection failed";
                case TimeoutException:
                    return "connecting timed out";
                default:
                    break;
            }
        }

        return e is HttpRequestException { HttpRequestError: var error } && error != HttpRequestError.Unknown
            ? $"connection error {error}"
            : "the connection failed";
    }

    public void Dispose()
    {
        _checkin?.Dispose();
        _checkin = null;
    }

    // secrets.token_urlsafe(32), as the hub makes it.
    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}\z")]
    internal static partial Regex TokenPattern();

    private sealed record CheckinConnection(HubAddress Hub, CheckinTls Tls, HttpClient Client) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    /// <summary>For check-ins: accept a server only if its key is the pinned one.</summary>
    private sealed class CheckinTls(string pin)
    {
        public string PinnedKey { get; } = pin;

        /// <summary>For telling a wrong key apart from other failures in the logs; it isn't a security decision.</summary>
        public volatile bool WrongKeySeen;

        public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            // Dates, name and chain (errors) are ignored on purpose: the pin replaces them.
            if (Pin.Matches(Pin.Of(certificate), PinnedKey))
            {
                return true;
            }

            WrongKeySeen = true;
            return false;
        }
    }

    /// <summary>For pairing: no pin yet, so the key on the one connection allowed becomes the pin.</summary>
    private sealed class PairingTls
    {
        private int _handshakes;
        private string? _pin;

        public string? Pin => Volatile.Read(ref _pin);

        public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (Interlocked.Increment(ref _handshakes) != 1)
            {
                return false; // only one connection may carry the code, so the pin can't come from another
            }

            var seen = Agent.Pin.Of(certificate);
            Volatile.Write(ref _pin, seen);
            return seen is not null;
        }
    }
}
