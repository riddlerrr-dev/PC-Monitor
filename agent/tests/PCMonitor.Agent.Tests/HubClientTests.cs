using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PCMonitor.Agent.Tests;

/// <summary>
/// The real <see cref="HubClient"/> against a small HTTPS server in the test, to check what reaches the wire: with the
/// wrong key nothing is sent, and stuck or oversized replies can't hold the agent up.
/// </summary>
public sealed class HubClientTests : IAsyncDisposable
{
    private static readonly string Token = new('K', 43);
    private static readonly CheckinBody Body = new("0.1.0", "2026-12-15T17:00:00Z");

    private readonly X509Certificate2 _cert = TestFiles.Certificate();
    private readonly TestServer _server;

    public HubClientTests() => _server = new TestServer(_cert);

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _cert.Dispose();
    }

    private HubAddress Address => new("127.0.0.1", _server.Port);

    private static byte[] Reply(int status, string body, string? extraHeaders = null) =>
        Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
            + (extraHeaders ?? "") + "Connection: close\r\n\r\n" + body);

    [Fact]
    public async Task CheckInWithThePinnedKeySendsTheTokenAndReturnsThePlan()
    {
        var plan = Encoding.UTF8.GetString(TestFiles.SamplePlan());
        _server.Respond = _ => Reply(200, plan);
        using var client = new HubClient();

        var reply = await client.CheckinAsync(Address, Pin.Of(_cert)!, Token, Body, CancellationToken.None);

        Assert.Equal(HubStatus.Ok, reply.Status);
        Assert.Equal(TestFiles.SamplePlan(), reply.Plan);
        var request = Assert.Single(_server.Requests);
        Assert.StartsWith("POST /agent/v1/checkin HTTP/1.1", request, StringComparison.Ordinal);
        Assert.Contains($"Authorization: Bearer {Token}", request, StringComparison.Ordinal);
        Assert.Contains("{\"version\":\"0.1.0\",\"clock\":\"2026-12-15T17:00:00Z\"}", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithTheWrongKeyNothingIsSent()
    {
        _server.Respond = _ => Reply(200, "{}");
        using var other = TestFiles.Certificate();
        using var client = new HubClient();

        var reply = await client.CheckinAsync(Address, Pin.Of(other)!, Token, Body, CancellationToken.None);

        Assert.Equal(HubStatus.WrongKey, reply.Status);
        Assert.Empty(_server.Requests); // the token never left the PC
        Assert.True(_server.Handshakes > 0);
    }

    [Fact]
    public async Task AnExpiredCertificateWithThePinnedKeyIsAccepted()
    {
        // A PC with a wrong clock, or a hub with an old certificate, must still connect: only the key matters.
        await using var server = new TestServer(ExpiredCertificate(out var pin));
        server.Respond = _ => Reply(200, "{}");
        using var client = new HubClient();
        var reply = await client.CheckinAsync(new("127.0.0.1", server.Port), pin, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.Ok, reply.Status);
    }

    [Fact]
    public async Task PairingPinsTheKeyOfTheConnectionThatCarriedTheCode()
    {
        _server.Respond = _ => Reply(200, $"{{\"agent_id\": 4, \"token\": \"{Token}\"}}");
        using var client = new HubClient();

        var reply = await client.PairAsync(Address, "123456", CancellationToken.None);

        Assert.Equal(HubStatus.Ok, reply.Status);
        Assert.Equal((4L, Token), (reply.AgentId, reply.Token));
        Assert.Equal(Pin.Of(_cert), reply.Pin);
        var request = Assert.Single(_server.Requests);
        Assert.StartsWith("POST /agent/v1/pair HTTP/1.1", request, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", request, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(401, (int)HubStatus.Unauthorized)]
    [InlineData(409, (int)HubStatus.Conflict)]
    [InlineData(429, (int)HubStatus.TooManyTries)]
    [InlineData(500, (int)HubStatus.BadReply)]
    public async Task HubErrorsBecomeStatusesWithoutTheHubsText(int status, int expectedValue)
    {
        var expected = (HubStatus)expectedValue;
        _server.Respond = _ => Reply(status, "{\"detail\": \"hub text that must not be passed on\"}");
        using var client = new HubClient();
        var reply = await client.PairAsync(Address, "123456", CancellationToken.None);
        Assert.Equal(expected, reply.Status);
        Assert.DoesNotContain("hub text", reply.Why ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        _server.Respond = _ => Reply(302, "", "Location: https://127.0.0.1:1/elsewhere\r\n");
        using var client = new HubClient();
        var reply = await client.CheckinAsync(Address, Pin.Of(_cert)!, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.BadReply, reply.Status);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task AReplyThatIsTooLargeIsRefused()
    {
        _server.Respond = _ => Reply(200, new string(' ', HubClient.MaxReplyBytes + 1));
        using var client = new HubClient();
        var reply = await client.CheckinAsync(Address, Pin.Of(_cert)!, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.BadReply, reply.Status);
        Assert.Null(reply.Plan);
    }

    [Fact]
    public async Task ATooLargeReplyWithoutALengthIsCutOff()
    {
        var chunk = new string('x', 64 * 1024);
        var chunked = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n");
        for (var i = 0; i < 6; i++)
        {
            chunked.Append(chunk.Length.ToString("x", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n").Append(chunk).Append("\r\n");
        }

        chunked.Append("0\r\n\r\n");
        _server.Respond = _ => Encoding.ASCII.GetBytes(chunked.ToString());
        using var client = new HubClient();
        var reply = await client.CheckinAsync(Address, Pin.Of(_cert)!, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.BadReply, reply.Status);
    }

    [Fact]
    public async Task AHubThatNeverAnswersIsGivenUpOn()
    {
        _server.Respond = _ => null; // reads the request, then says nothing
        using var client = new HubClient(TimeSpan.FromSeconds(2));
        var watch = Stopwatch.StartNew();
        var reply = await client.CheckinAsync(Address, Pin.Of(_cert)!, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.Unreachable, reply.Status);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task NobodyListeningIsUnreachable()
    {
        var port = _server.Port;
        await _server.DisposeAsync();
        using var client = new HubClient();
        var reply = await client.CheckinAsync(new("127.0.0.1", port), Pin.Of(_cert)!, Token, Body, CancellationToken.None);
        Assert.Equal(HubStatus.Unreachable, reply.Status);
        Assert.False(string.IsNullOrEmpty(reply.Why));
    }

    private static X509Certificate2 ExpiredCertificate(out string pin)
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=old hub", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-3), DateTimeOffset.UtcNow.AddYears(-2));
        var loaded = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        pin = Pin.Of(loaded)!;
        return loaded;
    }

    /// <summary>A tiny HTTPS/1.1 server: records each request it reads, and sends back whatever Respond gives.</summary>
    private sealed class TestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _cert;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _handshakes;
        private bool _disposed;

        public TestServer(X509Certificate2 cert)
        {
            _cert = cert;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }
        public List<string> Requests { get; } = [];
        public int Handshakes => Volatile.Read(ref _handshakes);
        public Func<string, byte[]?> Respond { get; set; } = _ => null;

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(tcp));
            }
        }

        private async Task HandleAsync(TcpClient tcp)
        {
            using (tcp)
            {
                var ssl = new SslStream(tcp.GetStream());
                await using (ssl)
                {
                    Interlocked.Increment(ref _handshakes);
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions
                            {
                                ServerCertificate = _cert,
                                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            },
                            _stop.Token);
                        var request = await ReadRequestAsync(ssl);
                        if (request is null)
                        {
                            return;
                        }

                        lock (Requests)
                        {
                            Requests.Add(request);
                        }

                        var reply = Respond(request);
                        if (reply is null)
                        {
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                            return;
                        }

                        await ssl.WriteAsync(reply, _stop.Token);
                        await ssl.FlushAsync(_stop.Token);
                    }
                    catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
                    {
                        // The client went away or refused the key.
                    }
                }
            }
        }

        private async Task<string?> ReadRequestAsync(Stream stream)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int? total = null;
            while (total is null || buffer.Length < total)
            {
                var read = await stream.ReadAsync(chunk, _stop.Token);
                if (read == 0)
                {
                    return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
                }

                buffer.Write(chunk, 0, read);
                var text = Encoding.UTF8.GetString(buffer.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (total is null && end >= 0)
                {
                    var length = text.Split("\r\n")
                        .FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    total = end + 4 + (length is null ? 0 : int.Parse(length[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}
