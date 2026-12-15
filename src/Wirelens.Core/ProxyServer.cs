using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Wirelens.Core;

public sealed class ProxyOptions
{
    /// <summary>Preferred port. If it is taken, the next free port (up to +20) is used.</summary>
    public int Port { get; set; } = 8877;

    /// <summary>Maximum number of body bytes kept per request or response. Larger bodies are still forwarded in full.</summary>
    public int MaxCapturedBodyBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Removes encodings wirelens can't decode for display (zstd, dictionary compression) from
    /// Accept-Encoding, so servers fall back to gzip or Brotli.
    /// </summary>
    public bool RemoveUnsupportedAcceptEncodings { get; set; } = true;

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// A local HTTP/1.1 proxy that forwards traffic and reports every exchange as a <see cref="Session"/>.
/// HTTPS is passed through as an opaque tunnel unless <see cref="DecryptHttps"/> is on.
/// </summary>
public sealed class ProxyServer : IDisposable
{
    private readonly ProxyOptions _options;
    private readonly CancellationTokenSource _shutdown = new();
    // Tracks live client connections so CloseAllConnections/Dispose can abort them from another thread.
    private readonly ConcurrentDictionary<long, ClientConnection> _connections = new();
    private TcpListener? _listener;
    private long _nextConnectionId;

    public ProxyServer(ProxyOptions? options = null) => _options = options ?? new ProxyOptions();

    public int Port { get; private set; }
    // The listener is bound to loopback only, so the proxy is not reachable from other machines.
    public string Address => $"127.0.0.1:{Port}";
    public bool IsRunning => _listener is not null;

    /// <summary>When true, new CONNECT tunnels are intercepted and decrypted using <see cref="CertificateAuthority"/>.</summary>
    public bool DecryptHttps { get; set; }

    public CertificateAuthority? CertificateAuthority { get; set; }

    /// <summary>Optional consumer of response bodies (used to save media to disk).</summary>
    public IResponseTap? ResponseTap { get; set; }

    // The events below are raised from proxy worker threads, never from the UI thread; UI subscribers must
    // marshal to their own dispatcher. Each handler is invoked in isolation (see SafeInvoke).
    /// <summary>Raised (on a worker thread) when a request is first seen.</summary>
    public event Action<Session>? SessionCreated;

    /// <summary>Raised (on a worker thread) when a session gets its response headers, completes, or fails.</summary>
    public event Action<Session>? SessionUpdated;

    /// <summary>Raised (on a worker thread) for unexpected internal errors, for logging.</summary>
    public event Action<Exception>? InternalError;

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        // Probe consecutive ports: another app (or a previous run that is still shutting down) may own the preferred one.
        SocketException? lastError = null;
        for (int port = _options.Port; port < _options.Port + 20; port++)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                // Backlog = pending-connection queue length; large so bursts from a browser aren't refused.
                listener.Start(512);
                _listener = listener;
                Port = port;
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                lastError = ex;
            }
        }
        if (_listener is null)
        {
            throw new InvalidOperationException($"No free port between {_options.Port} and {_options.Port + 19}.", lastError);
        }

        // Fire-and-forget on purpose: the loop runs for the life of the listener and handles its own exceptions.
        _ = AcceptLoopAsync(_listener);
    }

    /// <summary>
    /// Drops every open client connection. Clients reconnect automatically; useful after turning
    /// HTTPS decryption on or off so existing tunnels pick up the new mode.
    /// </summary>
    public void CloseAllConnections()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Abort();
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _listener?.Stop();
        _listener = null;
        CloseAllConnections();
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_shutdown.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            // Dispose() stops the listener, which makes a pending accept throw ObjectDisposedException.
            catch (ObjectDisposedException)
            {
                break;
            }
            // A single failed accept (e.g. the client reset before we accepted) shouldn't stop the server.
            catch (SocketException)
            {
                continue;
            }

            // Each connection runs on its own thread-pool task so one slow client can't block the accept loop.
            _ = Task.Run(() => HandleClientAsync(socket));
        }
    }

    private sealed class ClientConnection(Socket socket, CancellationToken shutdown) : IDisposable
    {
        // Linked to the server-wide shutdown token, so cancelling either aborts this connection's I/O.
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        public Socket Socket { get; } = socket;
        public CancellationToken Token => _cts.Token;

        public void Abort()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException) { }
            // Disposing the socket also unblocks any read/write currently awaiting on it.
            Socket.Dispose();
        }

        public void Dispose()
        {
            Socket.Dispose();
            _cts.Dispose();
        }
    }

    /// <summary>State for one stream of requests: a plain client connection, or a decrypted TLS tunnel inside one.</summary>
    private sealed class ExchangeContext
    {
        public required Stream ClientStream { get; init; }
        public required HttpStreamReader ClientReader { get; init; }
        public required CancellationToken Token { get; init; }
        public string? ClientProcess { get; init; }
        public bool IsDecryptedTls { get; init; }
        public string TunnelHost { get; init; } = "";
        public int TunnelPort { get; init; }
        // The single keep-alive connection to the origin server, reused while consecutive requests target the same host.
        public Upstream? Upstream { get; set; }
    }

    private sealed class Upstream(string host, int port, bool tls, Stream stream) : IDisposable
    {
        public string Host { get; } = host;
        public int Port { get; } = port;
        public bool Tls { get; } = tls;
        public Stream Stream { get; } = stream;
        public HttpStreamReader Reader { get; } = new(stream);
        // True once a second request has been sent over this connection; a failure on a reused connection
        // is probably the server closing an idle keep-alive connection, so the request can be retried.
        public bool Reused { get; set; }
        public void Dispose() => Stream.Dispose();
    }

    private async Task HandleClientAsync(Socket socket)
    {
        long id = Interlocked.Increment(ref _nextConnectionId);
        using var connection = new ClientConnection(socket, _shutdown.Token);
        _connections[id] = connection;
        ExchangeContext? context = null;
        try
        {
            // Disable Nagle's algorithm: a proxy forwards small writes (headers, TLS records) and
            // shouldn't hold them back waiting to coalesce packets, which adds latency.
            socket.NoDelay = true;
            var stream = new NetworkStream(socket, ownsSocket: false);
            context = new ExchangeContext
            {
                ClientStream = stream,
                ClientReader = new HttpStreamReader(stream),
                Token = connection.Token,
                ClientProcess = LookupClientProcess(socket),
            };
            await ProcessRequestsAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Client or server went away; nothing to report beyond what the session already shows.
        }
        catch (Exception ex)
        {
            try
            {
                InternalError?.Invoke(ex);
            }
            catch (Exception) { }
        }
        finally
        {
            context?.Upstream?.Dispose();
            _connections.TryRemove(id, out _);
        }
    }

    private string? LookupClientProcess(Socket socket)
    {
        if (!OperatingSystem.IsWindows() || socket.RemoteEndPoint is not IPEndPoint remote)
        {
            return null;
        }

        // IPv4 clients can show up as IPv4-mapped IPv6 addresses (::ffff:a.b.c.d) when a dual-mode socket is
        // used; those connections live in the IPv4 TCP table, so only genuine IPv6 uses the v6 lookup.
        bool ipv6 = remote.AddressFamily == AddressFamily.InterNetworkV6 && !remote.Address.IsIPv4MappedToIPv6;
        return WindowsProcessLookup.Describe(remote.Port, Port, ipv6);
    }

    // Exceptions that mean "the peer went away or misbehaved" (expected during normal proxying), as
    // opposed to bugs, which are reported through InternalError.
    private static bool IsConnectionError(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException
            or AuthenticationException or HttpProtocolException;

    private async Task ProcessRequestsAsync(ExchangeContext ctx)
    {
        while (true)
        {
            RequestHead? head;
            try
            {
                head = await Http1.ReadRequestHeadAsync(ctx.ClientReader, ctx.Token).ConfigureAwait(false);
            }
            // Malformed request framing: answer 400 and close, since the stream can no longer be parsed reliably.
            catch (HttpProtocolException ex)
            {
                await TrySendSimpleResponseAsync(ctx.ClientStream, 400, "Bad Request", ex.Message, ctx.Token).ConfigureAwait(false);
                return;
            }
            if (head is null)
            {
                return;
            }

            // CONNECT asks the proxy to open a raw TCP tunnel (used for HTTPS). It is only valid on the outer
            // connection; inside a decrypted tunnel, requests are ordinary HTTP. Nothing more is parsed after it.
            if (!ctx.IsDecryptedTls && string.Equals(head.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                await HandleConnectAsync(ctx, head).ConfigureAwait(false);
                return;
            }

            if (!await HandleRequestAsync(ctx, head).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    // ---------------------------------------------------------------- HTTP requests

    /// <summary>Handles one request/response exchange. Returns true if the client connection can be reused.</summary>
    private async Task<bool> HandleRequestAsync(ExchangeContext ctx, RequestHead head)
    {
        string scheme, host, pathAndQuery;
        int port;

        // A request target comes in two forms: absolute-form ("GET http://host/path", what clients send to a
        // proxy) and origin-form ("GET /path", what they send to a server; inside a decrypted tunnel the
        // host is known from the CONNECT instead).
        if (ctx.IsDecryptedTls)
        {
            scheme = "https";
            host = ctx.TunnelHost;
            port = ctx.TunnelPort;
            pathAndQuery = head.Target;
            if (TryParseAbsoluteTarget(head.Target, out _, out _, out _, out var absPath))
            {
                pathAndQuery = absPath;
            }
        }
        else if (TryParseAbsoluteTarget(head.Target, out scheme, out host, out port, out pathAndQuery))
        {
            if (scheme != "http")
            {
                await TrySendSimpleResponseAsync(ctx.ClientStream, 400, "Bad Request",
                    $"Unsupported scheme \"{scheme}\".", ctx.Token).ConfigureAwait(false);
                return false;
            }
            // A request addressed to the proxy's own port is the user browsing to wirelens itself, not traffic to forward.
            if (IsSelf(host, port))
            {
                await ServeLocalPageAsync(ctx, pathAndQuery).ConfigureAwait(false);
                return false;
            }
        }
        else if (head.Target.StartsWith('/'))
        {
            // Someone opened http://127.0.0.1:<port>/ directly in a browser.
            await ServeLocalPageAsync(ctx, head.Target).ConfigureAwait(false);
            return false;
        }
        else
        {
            await TrySendSimpleResponseAsync(ctx.ClientStream, 400, "Bad Request",
                "Expected an absolute URL (this is a proxy).", ctx.Token).ConfigureAwait(false);
            return false;
        }

        bool tls = scheme == "https";
        string authority = FormatAuthority(host, port, tls ? 443 : 80);
        var headers = head.Headers;

        // Hop-by-hop headers are meaningful only for the client-to-proxy leg and must not be forwarded.
        // Proxy-Connection is a non-standard precursor of Connection; Proxy-Authorization is for this proxy.
        headers.Remove("Proxy-Connection");
        headers.Remove("Proxy-Authorization");
        // "Expect: 100-continue": the client pauses before sending a body until it gets an interim "100 Continue".
        // The proxy answers that itself (below) rather than relaying it, so the body can be read immediately.
        bool expectContinue = headers.HasToken("Expect", "100-continue");
        if (expectContinue)
        {
            headers.Remove("Expect");
        }

        if (_options.RemoveUnsupportedAcceptEncodings)
        {
            StripUnsupportedEncodings(headers);
        }

        // HTTP/1.1 requires Host; add it if an HTTP/1.0 client omitted it (absolute-form tells us the authority).
        if (!headers.Contains("Host"))
        {
            headers.Add("Host", authority);
        }

        var session = new Session
        {
            Kind = tls ? SessionKind.Https : SessionKind.Http,
            Method = head.Method,
            Host = authority,
            PathAndQuery = pathAndQuery,
            Url = $"{scheme}://{authority}{pathAndQuery}",
            RequestVersion = head.Version,
            // Cloned so later changes to the forwarded headers don't alter what the inspector shows.
            RequestHeaders = headers.Clone(),
            ClientProcess = ctx.ClientProcess,
        };
        RaiseCreated(session);

        bool clientWantsClose = Http1.WantsClose(head.Version, headers);
        var (requestKind, requestLength) = Http1.GetRequestFraming(headers);
        var requestHeadBytes = Http1.SerializeRequestHead(head.Method, pathAndQuery, head.Version, headers);
        var requestCapture = new BodyCapture(_options.MaxCapturedBodyBytes);

        if (expectContinue && requestKind != BodyKind.None)
        {
            // We removed Expect before forwarding, so tell the client to go ahead ourselves.
            // (Only when there is a body; a request without one never waits for 100.)
            await ctx.ClientStream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ctx.Token).ConfigureAwait(false);
        }

        // Send the request and read the response head, retrying once on a fresh connection if a
        // pooled keep-alive connection turned out to be closed by the server.
        Upstream upstream;
        ResponseHead? response = null;
        Exception? error = null;
        bool requestBodyDone = requestKind == BodyKind.None;
        try
        {
            upstream = await GetUpstreamAsync(ctx, host, port, tls).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex) && !ctx.Token.IsCancellationRequested)
        {
            await FailWithGatewayErrorAsync(ctx, session, DescribeConnectError(authority, ex)).ConfigureAwait(false);
            return false;
        }

        try
        {
            // Buffered so the head and small bodies leave in one write; RelayBodyAsync flushes when the client stalls.
            var output = new BufferedStream(upstream.Stream, 64 * 1024);
            await output.WriteAsync(requestHeadBytes, ctx.Token).ConfigureAwait(false);
            await Http1.RelayBodyAsync(ctx.ClientReader, output, requestKind, requestLength, requestCapture, ctx.Token).ConfigureAwait(false);
            await output.FlushAsync(ctx.Token).ConfigureAwait(false);
            requestBodyDone = true;
            response = await ReadFinalResponseHeadAsync(ctx, upstream).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex) && !ctx.Token.IsCancellationRequested)
        {
            error = ex;
        }

        // Stale-connection retry: a reused keep-alive connection may have been closed by the server while idle,
        // which only shows up as a failure on the next write/read. Retrying is safe only if the whole request
        // was already read from the client and fully captured (a truncated capture can't be replayed).
        if (response is null && upstream.Reused && requestBodyDone && !requestCapture.Truncated)
        {
            DropUpstream(ctx);
            error = null;
            try
            {
                upstream = await GetUpstreamAsync(ctx, host, port, tls).ConfigureAwait(false);
                var output = new BufferedStream(upstream.Stream, 64 * 1024);
                await output.WriteAsync(requestHeadBytes, ctx.Token).ConfigureAwait(false);
                await WriteCapturedBodyAsync(output, requestKind, requestCapture.ToArray(), ctx.Token).ConfigureAwait(false);
                await output.FlushAsync(ctx.Token).ConfigureAwait(false);
                response = await ReadFinalResponseHeadAsync(ctx, upstream).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectionError(ex) && !ctx.Token.IsCancellationRequested)
            {
                error = ex;
            }
        }

        session.RequestBody = requestCapture.ToArray();
        session.RequestBodyLength = requestCapture.TotalLength;
        session.RequestBodyTruncated = requestCapture.Truncated;

        if (response is null)
        {
            DropUpstream(ctx);
            ctx.Token.ThrowIfCancellationRequested();

            var message = error switch
            {
                null => $"{authority} closed the connection without sending a response.",
                AuthenticationException auth => $"TLS handshake with {authority} failed: {auth.InnerException?.Message ?? auth.Message}",
                _ => $"Error talking to {authority}: {error.Message}",
            };
            await FailWithGatewayErrorAsync(ctx, session, message).ConfigureAwait(false);
            return false;
        }

        session.ResponseVersion = response.Version;
        session.StatusCode = response.StatusCode;
        session.ReasonPhrase = response.ReasonPhrase;
        session.ResponseHeaders = response.Headers.Clone();
        RaiseUpdated(session);

        // 101 Switching Protocols (typically a WebSocket upgrade): after the handshake the connection no
        // longer carries HTTP, so stop parsing and just shuttle bytes in both directions.
        if (response.StatusCode == 101)
        {
            // Protocol switch (WebSocket): forward the handshake, then relay raw bytes both ways.
            session.Kind = SessionKind.WebSocket;
            await ctx.ClientStream.WriteAsync(
                Http1.SerializeResponseHead(response.Version, response.StatusCode, response.ReasonPhrase, response.Headers), ctx.Token).ConfigureAwait(false);
            // Ownership moves to the using block below; the connection can't be reused for HTTP afterwards.
            ctx.Upstream = null;
            using (upstream)
            {
                await RelayBidirectionalAsync(ctx.ClientReader, ctx.ClientStream, upstream.Reader, upstream.Stream, session, ctx.Token).ConfigureAwait(false);
            }
            Complete(session);
            return false;
        }

        var (responseKind, responseLength) = Http1.GetResponseFraming(head.Method, response.StatusCode, response.Headers);
        // Offer the body to the tap (e.g. media capture) only if the response actually has one.
        var sink = responseKind == BodyKind.None ? null : OpenTapSink(session);
        var responseCapture = new BodyCapture(
            // A sink that stores the body elsewhere asks for a smaller in-memory copy to avoid keeping it twice.
            sink is null ? _options.MaxCapturedBodyBytes : Math.Min(sink.MemoryCaptureLimit, _options.MaxCapturedBodyBytes), sink);
        try
        {
            var toClient = new BufferedStream(ctx.ClientStream, 64 * 1024);
            await toClient.WriteAsync(
                Http1.SerializeResponseHead(response.Version, response.StatusCode, response.ReasonPhrase, response.Headers), ctx.Token).ConfigureAwait(false);
            await Http1.RelayBodyAsync(upstream.Reader, toClient, responseKind, responseLength, responseCapture, ctx.Token).ConfigureAwait(false);
            await toClient.FlushAsync(ctx.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            responseCapture.CompleteSink(false);
            DropUpstream(ctx);
            SetResponseBody(session, responseCapture);
            Fail(session, ctx.Token.IsCancellationRequested
                ? "Connection closed before the response finished."
                : $"Connection lost while transferring the response: {ex.Message}");
            return false;
        }

        responseCapture.CompleteSink(true);
        SetResponseBody(session, responseCapture);
        Complete(session);

        // A body delimited by connection close leaves nothing to reuse, so the upstream is always dropped then.
        bool serverWantsClose = responseKind == BodyKind.UntilClose || Http1.WantsClose(response.Version, response.Headers);
        if (serverWantsClose)
        {
            DropUpstream(ctx);
        }

        return !clientWantsClose && !serverWantsClose;
    }

    private IResponseSink? OpenTapSink(Session session)
    {
        var tap = ResponseTap;
        if (tap is null)
        {
            return null;
        }

        try
        {
            return tap.OpenSink(session);
        }
        catch (Exception ex)
        {
            try
            {
                InternalError?.Invoke(ex);
            }
            catch (Exception) { }
            return null;
        }
    }

    private static async Task<ResponseHead?> ReadFinalResponseHeadAsync(ExchangeContext ctx, Upstream upstream)
    {
        while (true)
        {
            var head = await Http1.ReadResponseHeadAsync(upstream.Reader, ctx.Token).ConfigureAwait(false);
            if (head is null)
            {
                return null;
            }

            // 1xx interim responses precede the real one and carry no body. 101 is excluded because it is final
            // (the protocol switches). 100 is not forwarded: the proxy already sent its own (or the client didn't ask).
            if (head.StatusCode is >= 100 and < 200 && head.StatusCode != 101)
            {
                // Interim response (e.g. 103 Early Hints): forward it and keep waiting.
                if (head.StatusCode != 100)
                {
                    await ctx.ClientStream.WriteAsync(
                        Http1.SerializeResponseHead(head.Version, head.StatusCode, head.ReasonPhrase, head.Headers), ctx.Token).ConfigureAwait(false);
                }

                continue;
            }
            return head;
        }
    }

    // Replays a captured request body for the stale-connection retry, re-creating the original framing:
    // a chunked request must be re-chunked (a single chunk plus the terminating zero-size chunk).
    private static async Task WriteCapturedBodyAsync(Stream output, BodyKind kind, byte[] body, CancellationToken ct)
    {
        if (kind == BodyKind.None)
        {
            return;
        }

        if (kind == BodyKind.Chunked)
        {
            if (body.Length > 0)
            {
                await output.WriteAsync(Encoding.ASCII.GetBytes(body.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n"), ct).ConfigureAwait(false);
                await output.WriteAsync(body, ct).ConfigureAwait(false);
                await output.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            }
            await output.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }
        await output.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task<Upstream> GetUpstreamAsync(ExchangeContext ctx, string host, int port, bool tls)
    {
        var existing = ctx.Upstream;
        if (existing is not null)
        {
            if (existing.Port == port && existing.Tls == tls &&
                string.Equals(existing.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                existing.Reused = true;
                return existing;
            }
            DropUpstream(ctx);
        }

        Stream stream = await ConnectAsync(host, port, ctx.Token).ConfigureAwait(false);
        if (tls)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            try
            {
                // The same timeout applies to the TLS handshake; the linked token also honours connection shutdown.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
                timeout.CancelAfter(_options.ConnectTimeout);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    // Offer only http/1.1 via ALPN: the proxy parses HTTP/1.1 only, so HTTP/2 must not be negotiated.
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    // Skip online CRL/OCSP lookups to avoid slow handshakes. The server certificate chain, name and
                    // expiry are still validated (default validation is not overridden), so bad upstreams are rejected.
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            stream = ssl;
        }

        var upstream = new Upstream(host, port, tls, stream);
        ctx.Upstream = upstream;
        return upstream;
    }

    private static void DropUpstream(ExchangeContext ctx)
    {
        ctx.Upstream?.Dispose();
        ctx.Upstream = null;
    }

    private async Task<NetworkStream> ConnectAsync(string host, int port, CancellationToken ct)
    {
        // This overload with no address family creates a dual-mode socket (IPv6 with IPv4 allowed), so the
        // DnsEndPoint connect can try whichever address family the host resolves to.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new DnsEndPoint(host, port), timeout.Token).ConfigureAwait(false);
        }
        // Cancellation without the caller's token being cancelled means our own connect timeout fired.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new IOException($"Timed out after {_options.ConnectTimeout.TotalSeconds:0}s connecting to {host}:{port}.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static string DescribeConnectError(string authority, Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => $"DNS lookup failed for {authority}.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => $"{authority} refused the connection.",
        AuthenticationException auth => $"TLS handshake with {authority} failed: {auth.InnerException?.Message ?? auth.Message}",
        _ => $"Could not connect to {authority}: {ex.Message}",
    };

    // ---------------------------------------------------------------- CONNECT / HTTPS

    private async Task HandleConnectAsync(ExchangeContext ctx, RequestHead head)
    {
        if (!TryParseAuthority(head.Target, 443, out var host, out var port))
        {
            await TrySendSimpleResponseAsync(ctx.ClientStream, 400, "Bad Request", "Invalid CONNECT target.", ctx.Token).ConfigureAwait(false);
            return;
        }

        // CONNECT targets are always "host:port" (authority-form), so the port is always shown (-1 = no default).
        string authority = FormatAuthority(host, port, -1);
        // Created only when it will be reported, so successfully decrypted tunnels don't use up IDs.
        Session NewTunnelSession() => new()
        {
            Kind = SessionKind.Tunnel,
            Method = "CONNECT",
            Host = authority,
            PathAndQuery = authority,
            Url = authority,
            RequestVersion = head.Version,
            RequestHeaders = head.Headers.Clone(),
            ClientProcess = ctx.ClientProcess,
        };

        var ca = CertificateAuthority;
        bool decrypt = DecryptHttps && ca is not null;

        if (decrypt)
        {
            // When intercepting, the client is told the tunnel is up before any upstream connection exists, because
            // it speaks first (TLS ClientHello); the real connection is made per decrypted request instead.
            await ctx.ClientStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ctx.Token).ConfigureAwait(false);
            int first = await ctx.ClientReader.PeekByteAsync(ctx.Token).ConfigureAwait(false);
            if (first == -1)
            {
                return;
            }

            // Peek (without consuming) at the first byte: 0x16 is the TLS record type "handshake", i.e. a ClientHello.
            if (first == 0x16) // TLS handshake record
            {
                await InterceptTlsAsync(ctx, NewTunnelSession, ca!, host, port).ConfigureAwait(false);
                return;
            }
            // Not TLS (rare: plain protocol over CONNECT) — fall through to a blind tunnel.
        }

        // Plain pass-through tunnel: the proxy sees only encrypted bytes and can only count them.
        var session = NewTunnelSession();
        RaiseCreated(session);
        NetworkStream upstream;
        try
        {
            upstream = await ConnectAsync(host, port, ctx.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex) && !ctx.Token.IsCancellationRequested)
        {
            // In decrypt mode the client has already received "200", so a 502 can no longer be sent.
            if (!decrypt)
            {
                await FailWithGatewayErrorAsync(ctx, session, DescribeConnectError(authority, ex)).ConfigureAwait(false);
            }
            else
            {
                Fail(session, DescribeConnectError(authority, ex));
            }

            return;
        }

        using (upstream)
        {
            if (!decrypt)
            {
                await ctx.ClientStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ctx.Token).ConfigureAwait(false);
            }

            session.StatusCode = 200;
            session.ReasonPhrase = "Connection Established";
            session.ResponseVersion = "HTTP/1.1";
            RaiseUpdated(session);

            await RelayBidirectionalAsync(ctx.ClientReader, ctx.ClientStream, new HttpStreamReader(upstream), upstream, session, ctx.Token).ConfigureAwait(false);
        }
        Complete(session);
    }

    private async Task InterceptTlsAsync(ExchangeContext ctx, Func<Session> newSession, CertificateAuthority ca, string host, int port)
    {
        // Wrap the reader (not the raw socket) so bytes already buffered while peeking the ClientHello are not lost.
        var ssl = new SslStream(new ReaderStream(ctx.ClientReader), leaveInnerStreamOpen: false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
            timeout.CancelAfter(_options.ConnectTimeout);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                // Called mid-handshake with the client's SNI (Server Name Indication) hostname, so the forged
                // certificate matches what the client asked for; fall back to the CONNECT host if no SNI was sent.
                ServerCertificateSelectionCallback = (_, sni) => ca.GetCertificateFor(string.IsNullOrEmpty(sni) ? host : sni),
                // Advertise only http/1.1 in ALPN so clients don't pick HTTP/2 (or h3), which this proxy can't parse;
                // browsers then fall back to HTTP/1.1 on the intercepted connection.
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, timeout.Token).ConfigureAwait(false);
        }
        // Typically the client aborts the handshake because it doesn't trust our root certificate (or pins the real one).
        catch (Exception ex) when (!ctx.Token.IsCancellationRequested)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            var session = newSession();
            RaiseCreated(session);
            Fail(session, ex is AuthenticationException or IOException or OperationCanceledException
                ? "The client rejected the TLS handshake. It probably doesn't trust the wirelens root " +
                  "certificate, or it pins certificates (common for some apps). " +
                  $"Details: {ex.InnerException?.Message ?? ex.Message}"
                : $"Could not set up HTTPS decryption for {host}: {ex.Message}");
            return;
        }

        var inner = new ExchangeContext
        {
            ClientStream = ssl,
            ClientReader = new HttpStreamReader(ssl),
            Token = ctx.Token,
            ClientProcess = ctx.ClientProcess,
            IsDecryptedTls = true,
            TunnelHost = host,
            TunnelPort = port,
        };
        try
        {
            await ProcessRequestsAsync(inner).ConfigureAwait(false);
        }
        finally
        {
            inner.Upstream?.Dispose();
            await ssl.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Copies bytes both ways until either side closes, counting traffic on the session.</summary>
    private static async Task RelayBidirectionalAsync(
        HttpStreamReader clientReader, Stream clientStream, HttpStreamReader serverReader, Stream serverStream,
        Session session, CancellationToken ct)
    {
        // Two pumps run concurrently, one per direction. When either ends (EOF or error), the linked token is
        // cancelled so the other pump stops too instead of waiting forever on a read.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = PumpAsync(clientReader, serverStream, session.AddBytesUp, cts.Token);
        var down = PumpAsync(serverReader, clientStream, session.AddBytesDown, cts.Token);

        await Task.WhenAny(up, down).ConfigureAwait(false);
        cts.Cancel();
        // Disposing the server side forces any read still blocked on it to complete immediately.
        serverStream.Dispose();
        try
        {
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        // Expected: the cancelled/disposed side throws; the session just ends.
        catch (Exception ex) when (IsConnectionError(ex)) { }
    }

    private static async Task PumpAsync(HttpStreamReader from, Stream to, Action<long> count, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        while (true)
        {
            int n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            count(n);
        }
    }

    // ---------------------------------------------------------------- local pages and errors

    // Matches loopback names/addresses on the proxy's own port, to avoid forwarding requests to ourselves in a loop.
    private bool IsSelf(string host, int port) =>
        port == Port && (host is "127.0.0.1" or "localhost" or "::1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private async Task ServeLocalPageAsync(ExchangeContext ctx, string path)
    {
        var ca = CertificateAuthority;
        if (path.StartsWith("/wirelensRoot.cer", StringComparison.OrdinalIgnoreCase) && ca is not null)
        {
            // Cert export gives the public DER certificate only (no private key), safe to hand out to other devices.
            var cert = ca.RootCertificate.Export(X509ContentType.Cert);
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/x-x509-ca-cert\r\nContent-Disposition: attachment; filename=\"wirelensRoot.cer\"\r\nContent-Length: {cert.Length}\r\nConnection: close\r\n\r\n";
            await ctx.ClientStream.WriteAsync(Encoding.ASCII.GetBytes(head), ctx.Token).ConfigureAwait(false);
            await ctx.ClientStream.WriteAsync(cert, ctx.Token).ConfigureAwait(false);
            return;
        }

        // Braces are escaped as {"{"} because this is an interpolated raw string literal.
        var html = $"""
            <!doctype html><html><head><meta charset="utf-8"><title>wirelens</title>
            <style>body{"{"}font-family:system-ui,sans-serif;max-width:40em;margin:4em auto;line-height:1.5{"}"}</style></head>
            <body><h1>wirelens is running</h1>
            <p>Listening on <code>{Address}</code>. Point a browser or device at this address as its HTTP proxy.</p>
            {(ca is not null ? "<p><a href=\"/wirelensRoot.cer\">Download the wirelens root certificate</a> to decrypt HTTPS from another device or browser.</p>" : "")}
            </body></html>
            """;
        await TrySendSimpleResponseAsync(ctx.ClientStream, 200, "OK", html, ctx.Token, "text/html; charset=utf-8").ConfigureAwait(false);
    }

    private async Task FailWithGatewayErrorAsync(ExchangeContext ctx, Session session, string message)
    {
        // Record the synthesized 502 on the session too, so the inspector shows what the client actually received.
        var body = Encoding.UTF8.GetBytes($"wirelens: {message}\n");
        session.StatusCode = 502;
        session.ReasonPhrase = "Bad Gateway";
        session.ResponseVersion = "HTTP/1.1";
        session.ResponseFromProxy = true;
        session.ResponseHeaders = new HeaderList();
        session.ResponseHeaders.Add("Content-Type", "text/plain; charset=utf-8");
        session.ResponseHeaders.Add("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture));
        session.ResponseHeaders.Add("Connection", "close");
        session.ResponseBody = body;
        session.ResponseBodyLength = body.Length;
        Fail(session, message);
        await TrySendSimpleResponseAsync(ctx.ClientStream, 502, "Bad Gateway", $"wirelens: {message}\n", ctx.Token).ConfigureAwait(false);
    }

    private static async Task TrySendSimpleResponseAsync(Stream stream, int status, string reason, string body,
        CancellationToken ct, string contentType = "text/plain; charset=utf-8")
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            // Connection: close because the proxy stops reading from this client after an error/local page.
            var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
        }
    }

    // ---------------------------------------------------------------- session bookkeeping

    private static void SetResponseBody(Session session, BodyCapture capture)
    {
        session.ResponseBody = capture.ToArray();
        session.ResponseBodyLength = capture.TotalLength;
        session.ResponseBodyTruncated = capture.Truncated;
    }

    private void Complete(Session session)
    {
        session.EndTime = DateTimeOffset.Now;
        session.State = SessionState.Completed;
        RaiseUpdated(session);
    }

    private void Fail(Session session, string error)
    {
        session.EndTime = DateTimeOffset.Now;
        session.Error = error;
        session.State = SessionState.Failed;
        RaiseUpdated(session);
    }

    private void RaiseCreated(Session session) => SafeInvoke(SessionCreated, session);
    private void RaiseUpdated(Session session) => SafeInvoke(SessionUpdated, session);

    private static void SafeInvoke(Action<Session>? handler, Session session)
    {
        if (handler is null)
        {
            return;
        }

        // Invoke subscribers one by one so an exception in one doesn't prevent the others from running.
        foreach (Action<Session> h in handler.GetInvocationList())
        {
            try
            {
                h(session);
            }
            catch (Exception) { /* a faulty subscriber must not break proxying */ }
        }
    }

    // ---------------------------------------------------------------- parsing helpers

    /// <summary>
    /// Splits "http://host:port/path?query" without normalising the path (System.Uri would rewrite
    /// escapes and dot segments, changing what the server receives).
    /// </summary>
    internal static bool TryParseAbsoluteTarget(string target, out string scheme, out string host, out int port, out string pathAndQuery)
    {
        scheme = host = pathAndQuery = "";
        port = 0;
        int sep = target.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        scheme = target[..sep].ToLowerInvariant();
        if (scheme is not ("http" or "https" or "ws" or "wss"))
        {
            return false;
        }

        int authStart = sep + 3;
        // The authority ends at the first '/', '?' or '#'. A query without a path ("http://h?x") gets "/" added below,
        // and the fragment is never sent to a server, so it is dropped.
        int pathStart = target.IndexOfAny(['/', '?', '#'], authStart);
        string authority = pathStart < 0 ? target[authStart..] : target[authStart..pathStart];
        pathAndQuery = pathStart < 0 ? "/" : target[pathStart..];
        if (pathAndQuery.StartsWith('?'))
        {
            pathAndQuery = "/" + pathAndQuery;
        }

        int hash = pathAndQuery.IndexOf('#');
        if (hash >= 0)
        {
            pathAndQuery = pathAndQuery[..hash];
        }

        int at = authority.LastIndexOf('@'); // strip userinfo
        if (at >= 0)
        {
            authority = authority[(at + 1)..];
        }

        // WebSocket URLs use ws/wss, but on the wire they are plain HTTP(S) requests with an Upgrade header,
        // so map them to http/https after choosing the default port.
        int defaultPort = scheme is "https" or "wss" ? 443 : 80;
        if (scheme == "ws")
        {
            scheme = "http";
        }

        if (scheme == "wss")
        {
            scheme = "https";
        }

        return TryParseAuthority(authority, defaultPort, out host, out port);
    }

    internal static bool TryParseAuthority(string authority, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrEmpty(authority))
        {
            return false;
        }

        // IPv6 literals are bracketed ("[::1]:8080") because they contain colons; use the last colon otherwise.
        string portText = "";
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            host = authority[1..close];
            if (close + 1 < authority.Length)
            {
                if (authority[close + 1] != ':')
                {
                    return false;
                }

                portText = authority[(close + 2)..];
            }
        }
        else
        {
            int colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                host = authority[..colon];
                portText = authority[(colon + 1)..];
            }
            else
            {
                host = authority;
            }
        }

        if (portText.Length > 0 &&
            (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535))
        {
            return false;
        }

        return host.Length > 0;
    }

    private static string FormatAuthority(string host, int port, int defaultPort)
    {
        // Re-add brackets that were stripped from IPv6 literals (a colon in the host can only be IPv6).
        string h = host.Contains(':') ? $"[{host}]" : host;
        return port == defaultPort ? h : $"{h}:{port}";
    }

    // Content codings the inspector can't decompress: zstd, plus "dcb"/"dcz" (Brotli/Zstandard with a shared
    // dictionary). Removing them from Accept-Encoding makes servers choose gzip/deflate/Brotli instead.
    private static readonly string[] s_unsupportedEncodings = ["zstd", "dcb", "dcz"];

    private static void StripUnsupportedEncodings(HeaderList headers)
    {
        var value = headers.Get("Accept-Encoding");
        if (value is null)
        {
            return;
        }

        var kept = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token =>
            {
                int semi = token.IndexOf(';');
                var name = (semi >= 0 ? token[..semi] : token).Trim();
                return !s_unsupportedEncodings.Contains(name, StringComparer.OrdinalIgnoreCase);
            })
            .ToArray();
        if (kept.Length == 0)
        {
            headers.Remove("Accept-Encoding");
        }
        else
        {
            headers.Set("Accept-Encoding", string.Join(", ", kept));
        }
    }
}
