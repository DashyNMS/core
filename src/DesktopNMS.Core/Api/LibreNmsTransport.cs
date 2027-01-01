using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DesktopNMS.Core.Json;
using DesktopNMS.Core.Security;
using Microsoft.Extensions.Logging;

namespace DesktopNMS.Core.Api;

/// <summary>
/// HTTP transport for the LibreNMS API. Holds a single <see cref="HttpClient"/>
/// that is rebuilt whenever the connection details change.
/// </summary>
public sealed class LibreNmsTransport : ILibreNmsTransport, IDisposable
{
    /// <summary>26.10 filters large sensor lists per account; allow two minutes without slowing other calls.</summary>
    internal static TimeSpan RequestTimeout(string relativeUrl, int connectionSeconds)
        => TimeSpan.FromSeconds(relativeUrl.Split('?')[0].Trim('/') == "resources/sensors"
            ? Math.Max(120, connectionSeconds) : connectionSeconds);

    private readonly ILogger<LibreNmsTransport> _logger;
    private readonly ServerFailover _failover;
    private readonly object _sync = new();

    private HttpClient? _http;
    private HttpMessageHandler? _handler;

    /// <summary>The web root <see cref="_http"/> talks to - the backup's own URL when on one that isn't just another route - for files outside the API.</summary>
    private Uri? _webBase;

    /// <summary>The last certificate turned down under "Allow untrusted certificate", picked up by the request that failed on it (#189).</summary>
    private CertificateDetails? _rejectedCertificate;
    private LibreNmsConnection? _connection;
    private bool _disposed;
    private bool _configuring;

    /// <param name="failover">The backup address state - shared with the app, which shows it and switches back; a throwaway transport (a connection test) gets its own.</param>
    public LibreNmsTransport(ILogger<LibreNmsTransport> logger, ServerFailover? failover = null)
    {
        _logger = logger;
        _failover = failover ?? new ServerFailover();
        _failover.Changed += OnFailoverChanged;
    }

    private Action<ApiRequestMeasurement>? _requestObserver;

    /// <summary>
    /// Optional host callback after each logical request including all retries/failover.
    /// Null by default: no timing is captured. Hosts own consent and delivery and must
    /// keep callbacks fast; callback failures are ignored. No URL or request content
    /// is exposed. Replacing this callback affects requests starting afterwards.
    /// </summary>
    public Action<ApiRequestMeasurement>? RequestObserver
    {
        get => Volatile.Read(ref _requestObserver);
        set => Volatile.Write(ref _requestObserver, value);
    }

    private IRequestGate? _requestGate;

    /// <summary>
    /// Optional host limit on requests in flight (#99), entered by every HTTP
    /// attempt before its timeout starts. Null by default. A connection test
    /// uses a transport of its own and isn't counted. A time reported to
    /// <see cref="RequestObserver"/> includes the wait. Replacing the gate
    /// affects attempts starting afterwards.
    /// </summary>
    public IRequestGate? RequestGate
    {
        get => Volatile.Read(ref _requestGate);
        set => Volatile.Write(ref _requestGate, value);
    }

    public ServerFailover Failover => _failover;

    /// <summary>
    /// A request failed on a certificate that isn't trusted yet - typically
    /// the backup address's, the first time the app fails over to it. Raised
    /// on the thread that made the request, so the app can ask whether to
    /// trust it there and then rather than only at sign-in.
    /// </summary>
    public event EventHandler<CertificateDetails>? CertificateRejected;

    /// <summary>Accept <paramref name="fingerprint"/> from now on, without signing in again - a fresh client with it added to the trusted ones.</summary>
    public void TrustCertificate(string fingerprint)
    {
        var connection = Connection;
        if (connection is null || connection.TrustedCertificates.Any(f => CertificateTrust.SameFingerprint(f, fingerprint)))
        {
            return;
        }

        Install(connection.WithTrustedCertificate(fingerprint));
        _logger.LogInformation("Now trusting the certificate {Fingerprint}", fingerprint);
    }

    /// <summary>
    /// Applies a new request timeout to the connection in use, straight away -
    /// an HttpClient's timeout is fixed once it's sent anything, so the client
    /// is rebuilt, keeping the address it's on and everything else.
    /// </summary>
    public void SetTimeout(int timeoutSeconds)
    {
        var connection = Connection;
        if (connection is null || connection.WithTimeout(timeoutSeconds) is var updated && updated.TimeoutSeconds == connection.TimeoutSeconds)
        {
            return;
        }

        Install(updated);
        _logger.LogInformation("Request timeout now {Seconds}s", updated.TimeoutSeconds);
    }

    /// <summary>
    /// Whether a struggling or unreachable server gets the usual few retries
    /// with growing waits (see <see cref="TransientRetryPolicy"/>). Off for a
    /// connection test, which should answer quickly - one try at the server
    /// address, then one at the backup - rather than retry an address that
    /// isn't answering for a minute or more first.
    /// </summary>
    public bool RetryTransientFailures { get; init; } = true;

    public LibreNmsConnection? Connection
    {
        get
        {
            lock (_sync)
            {
                return _connection;
            }
        }
    }

    /// <summary>
    /// Points the transport at a LibreNMS instance. Safe to call repeatedly;
    /// the previous client and handler are disposed.
    /// </summary>
    /// <param name="startOnBackup">Dial the backup address from the start - the main one was unreachable when signing in.</param>
    /// <summary>Writes this token has been refused this session (#51) - forgotten whenever the connection changes.</summary>
    public ApiPermissions Permissions { get; } = new();

    ApiPermissions? ILibreNmsTransport.Permissions => Permissions;

    public void Configure(LibreNmsConnection connection, bool startOnBackup = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Permissions.Forget();

        // The failover state first, so the client below is built for the right
        // address from the start - no request slips out to the other one.
        _configuring = true;
        try
        {
            _failover.Configure(connection.BackupWebRoot?.ToString(), startOnBackup);
        }
        finally
        {
            _configuring = false;
        }

        Install(connection);
        _logger.LogInformation(
            "LibreNMS transport configured for {ApiBase}{Backup}",
            connection.ApiBase,
            connection.Handler is not null ? " (answered in process, not over the network)"
                : connection.BackupWebRoot is { } backup ? $" (backup address {backup}{(startOnBackup ? ", in use" : string.Empty)})" : string.Empty);
    }

    /// <summary>Switched to the backup address or back: a fresh client, so no pooled connection to the old address carries on being used.</summary>
    private void OnFailoverChanged(object? sender, EventArgs e)
    {
        var connection = Connection;
        if (connection is null || _configuring)
        {
            return;
        }

        Install(connection);
        if (_failover.IsOnBackup)
        {
            _logger.LogWarning("{Host} stopped answering - now using the backup address {Backup}", connection.WebRoot.Host, _failover.BackupAddress);
        }
        else
        {
            _logger.LogInformation("Switched back to the main address for {Host}", connection.WebRoot.Host);
        }
    }

    private void Install(LibreNmsConnection connection)
    {
        // A demo's connection answers in the same process (#119).
        var create = connection.Handler;
        HttpMessageHandler inner = create is not null ? create() : SocketsHandler(connection);
        var onBackup = create is null && _failover.IsOnBackup && connection.BackupWebRoot is not null;
        var dialBackupHost = onBackup && connection.BackupIsAnotherRoute;
        var redirects = new SameServerRedirectHandler(inner);
        var http = new HttpClient(redirects, disposeHandler: false)
        {
            BaseAddress = onBackup && !dialBackupHost ? connection.BackupApiBase : connection.ApiBase,
            // Each request owns its timeout so slow sensor lists can have
            // longer without changing concurrent interactive requests (#26).
            Timeout = Timeout.InfiniteTimeSpan,
        };

        http.DefaultRequestHeaders.Add(SameServerRedirectHandler.TokenHeader, connection.ApiToken);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DashyNMS/0.1 (+https://librenms.org)");

        HttpClient? oldHttp;
        HttpMessageHandler? oldHandler;

        lock (_sync)
        {
            oldHttp = _http;
            oldHandler = _handler;
            _http = http;
            _webBase = onBackup && !dialBackupHost ? connection.BackupWebRoot : connection.WebRoot;

            // The outer handler: disposing it disposes the sockets handler too.
            _handler = redirects;
            _connection = connection;
        }

        oldHttp?.Dispose();
        oldHandler?.Dispose();
    }

    private SocketsHttpHandler SocketsHandler(LibreNmsConnection connection)
    {
        // A plain HttpClientHandler leaves .NET's default pooled-connection
        // lifetime (effectively unbounded) in place. Many LibreNMS installs sit
        // behind a reverse proxy (openresty/nginx) that silently drops
        // keep-alive connections after a short idle period; reusing one of
        // those from the pool surfaces as an ObjectDisposedException /
        // "read operation failed" deep inside SslStream on the next poll, and
        // every subsequent request through that connection fails until the app
        // is restarted. SocketsHttpHandler is used instead so idle connections
        // are proactively evicted well before a typical proxy timeout.
        //
        // Redirects are followed by SameServerRedirectHandler (below) rather
        // than here: .NET would carry the X-Auth-Token header to wherever a
        // redirect pointed, another host included.
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        // On a backup that's just another route to the server (same scheme,
        // port and path - see LibreNmsConnection.BackupIsAnotherRoute), dial
        // its host in place of the URL's. The request itself still names the
        // server, so TLS (SNI and the certificate check) and the Host header
        // stay as they are. Any other backup is simply its own URL (below).
        var onBackup = _failover.IsOnBackup && connection.BackupWebRoot is not null;
        var dialBackupHost = onBackup && connection.BackupIsAnotherRoute;
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var host = dialBackupHost ? connection.BackupWebRoot!.DnsSafeHost : context.DnsEndPoint.Host;
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(host, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

        _rejectedCertificate = null;
        if (connection.AllowUntrustedCertificate)
        {
            // Opt-in only: many LibreNMS installs sit behind an internal CA or
            // use a self-signed certificate. Even then, only certificates the
            // user has looked at and accepted get through (#189).
            handler.SslOptions.RemoteCertificateValidationCallback = CertificateTrust.CreateCallback(
                onBackup && !dialBackupHost ? connection.BackupWebRoot!.Host : connection.WebRoot.Host,
                allowUntrusted: true,
                connection.TrustedCertificates,
                // On the backup address a certificate the server address's
                // trusted ones don't cover is just a new one, not a changed one.
                details => _rejectedCertificate = onBackup ? details with { ReplacesTrustedCertificate = false } : details);
        }

        return handler;
    }

    /// <summary>Drops the current connection; subsequent calls fail as "not signed in".</summary>
    public void Clear()
    {
        Permissions.Forget();
        HttpClient? oldHttp;
        HttpMessageHandler? oldHandler;

        lock (_sync)
        {
            oldHttp = _http;
            oldHandler = _handler;
            _http = null;
            _handler = null;
            _webBase = null;
            _connection = null;
        }

        oldHttp?.Dispose();
        oldHandler?.Dispose();
    }

    public Task<JsonDocument> SendAsync(
        HttpMethod method,
        string relativeUrl,
        object? body = null,
        CancellationToken cancellationToken = default)
        => ApiRequestObservation.Observe(relativeUrl, RequestObserver,
            () => SendCoreAsync(method, relativeUrl, body, cancellationToken), cancellationToken, method);

    private Task<JsonDocument> SendCoreAsync(HttpMethod method, string relativeUrl, object? body, CancellationToken cancellationToken)
        => LearnPermissionsAsync(method, relativeUrl, TrackReachabilityAsync(() => SendWithRetriesAsync(method, relativeUrl, body, cancellationToken)));

    /// <summary>A write refused with a 403 is remembered (#51), so the app can turn its buttons off instead of letting it fail again.</summary>
    private async Task<T> LearnPermissionsAsync<T>(HttpMethod method, string relativeUrl, Task<T> request)
    {
        try
        {
            return await request.ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.IsPermissionDenied)
        {
            if (Permissions.Learn(method, relativeUrl, ex))
            {
                _logger.LogInformation("LibreNMS refused {Method} {Url} with 403 - turning that action off for this session", method, relativeUrl);
            }

            throw;
        }
        catch (LibreNmsApiException ex) when (Permissions.IsCrashedPermissionCheckOnThisServer(method, relativeUrl, ex))
        {
            // LibreNMS's own permission check crashed for a user who isn't an
            // admin - see ApiPermissions.IsCrashedPermissionCheck. Nothing was
            // written; report it as a refusal, but LibreNMS's API's, not the
            // token's (#294).
            var refused = new LibreNmsApiException(
                ApiPermissions.DescribeAdminOnly(ApiPermissions.For(method, relativeUrl)!.Value),
                HttpStatusCode.Forbidden,
                innerException: ex)
            {
                IsAdminOnlyInApi = true,
            };

            if (Permissions.Learn(method, relativeUrl, refused))
            {
                _logger.LogInformation("LibreNMS's permission check for {Method} {Url} failed with a 500 (its API only allows admins this) - turning that action off for this session", method, relativeUrl);
            }

            throw refused;
        }
    }

    public Task<string> SendRawAsync(string relativeUrl, CancellationToken cancellationToken = default)
        => ApiRequestObservation.Observe(relativeUrl, RequestObserver,
            () => TrackReachabilityAsync(() => SendRawWithRetriesAsync(relativeUrl, cancellationToken)), cancellationToken);

    /// <summary>
    /// Counts each request, once its own retries are spent, towards the
    /// backup address failover (see <see cref="ServerFailover"/>): an answer of
    /// any kind shows the server's reachable; not reaching it at all counts
    /// against it. The request that tips it over to the backup is tried
    /// again there straight away, so its caller never sees the switch.
    /// </summary>
    private async Task<T> TrackReachabilityAsync<T>(Func<Task<T>> send)
    {
        try
        {
            var result = await send().ConfigureAwait(false);
            _failover.RecordSuccess();
            return result;
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode is not null)
        {
            _failover.RecordSuccess();
            throw;
        }
        catch (LibreNmsApiException ex) when (ServerFailover.IsUnreachable(ex) && _failover.RecordUnreachable())
        {
            var result = await send().ConfigureAwait(false);
            _failover.RecordSuccess();
            return result;
        }
    }

    private async Task<JsonDocument> SendWithRetriesAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        CancellationToken cancellationToken)
    {
        // A request that lands on a pooled connection the server (or an
        // intervening proxy) closed moments earlier hangs until HttpClient's
        // own timeout fires, surfacing as a generic OperationCanceledException
        // with an IOException/ObjectDisposedException underneath rather than a
        // clean connection-refused error - there is no way to distinguish that
        // from a genuinely slow server up front. One retry on a fresh
        // connection resolves it without the caller ever seeing it; a second
        // failure is treated as real.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(method, relativeUrl, body, cancellationToken).ConfigureAwait(false);
            }
            catch (LibreNmsApiException ex) when (attempt == 1 && ex.LooksLikeStaleConnection && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Retrying {Url} after a possible stale pooled connection", relativeUrl);
            }
            // Beyond the immediate retry above, a genuinely struggling server
            // (502/503/504, or the connection/timeout layer failing outright)
            // gets a few more attempts with growing, jittered delays instead
            // of an instant hard failure - see TransientRetryPolicy for what
            // counts as transient and why only GET/PUT are eligible.
            catch (LibreNmsApiException ex) when (
                RetryTransientFailures
                && attempt <= TransientRetryPolicy.MaxAttempts
                && TransientRetryPolicy.IsRetryable(method)
                && TransientRetryPolicy.IsTransientFailure(ex)
                && !cancellationToken.IsCancellationRequested)
            {
                var delay = TransientRetryPolicy.ComputeBackoffDelay(attempt);
                _logger.LogDebug(
                    ex,
                    "Retrying {Url} after a transient failure (attempt {Attempt}/{Max}), waiting {DelayMs:0}ms",
                    relativeUrl,
                    attempt,
                    TransientRetryPolicy.MaxAttempts,
                    delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonDocument> SendOnceAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        CancellationToken cancellationToken)
    {
        // Before the client is picked up: it can be replaced (and disposed)
        // while this attempt waits its turn.
        using var turn = await RequestGate.EnterOrPassAsync(cancellationToken).ConfigureAwait(false);

        HttpClient http;
        lock (_sync)
        {
            http = _http ?? throw new LibreNmsApiException("Not connected to a LibreNMS server.");
        }

        using var request = new HttpRequestMessage(method, relativeUrl);
        var requestTimeout = RequestTimeout(relativeUrl, Connection?.TimeoutSeconds ?? 30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);

        if (body is not null)
        {
            var payload = JsonSerializer.Serialize(body, LibreNmsJson.Options);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LibreNmsApiException(
                $"The request to LibreNMS timed out after {requestTimeout.TotalSeconds:0} seconds.",
                innerException: ex,
                looksLikeStaleConnection: !timeout.IsCancellationRequested && IsStaleConnectionFailure(ex))
            { IsTimeout = timeout.IsCancellationRequested || !IsStaleConnectionFailure(ex) };
        }
        catch (HttpRequestException ex)
        {
            throw TransportFailure(ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseEnvelope(response.StatusCode, content, relativeUrl);
        }
    }

    /// <summary>
    /// True when the failure's cause, however deeply wrapped, is the socket or
    /// TLS layer being torn down mid-read/write - the signature of reusing a
    /// connection the far end already closed, as opposed to a slow response or
    /// a real network-down condition.
    /// </summary>
    private static bool IsStaleConnectionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is ObjectDisposedException or IOException or SocketException)
            {
                return true;
            }
        }

        return false;
    }

    private Task<string> SendRawWithRetriesAsync(string relativeUrl, CancellationToken cancellationToken)
        => GetWithRetriesAsync(relativeUrl, () => SendRawOnceAsync(relativeUrl, cancellationToken), cancellationToken);

    /// <summary>A GET with the same retry shape as SendAsync above - see its own comments for why.</summary>
    private async Task<T> GetWithRetriesAsync<T>(string relativeUrl, Func<Task<T>> sendOnce, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await sendOnce().ConfigureAwait(false);
            }
            catch (LibreNmsApiException ex) when (attempt == 1 && ex.LooksLikeStaleConnection && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Retrying {Url} after a possible stale pooled connection", relativeUrl);
            }
            catch (LibreNmsApiException ex) when (
                RetryTransientFailures
                && attempt <= TransientRetryPolicy.MaxAttempts
                && TransientRetryPolicy.IsRetryable(HttpMethod.Get)
                && TransientRetryPolicy.IsTransientFailure(ex)
                && !cancellationToken.IsCancellationRequested)
            {
                var delay = TransientRetryPolicy.ComputeBackoffDelay(attempt);
                _logger.LogDebug(
                    ex,
                    "Retrying {Url} after a transient failure (attempt {Attempt}/{Max}), waiting {DelayMs:0}ms",
                    relativeUrl,
                    attempt,
                    TransientRetryPolicy.MaxAttempts,
                    delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> SendRawOnceAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        // Before the client is picked up: it can be replaced (and disposed)
        // while this attempt waits its turn.
        using var turn = await RequestGate.EnterOrPassAsync(cancellationToken).ConfigureAwait(false);

        HttpClient http;
        lock (_sync)
        {
            http = _http ?? throw new LibreNmsApiException("Not connected to a LibreNMS server.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        var requestTimeout = RequestTimeout(relativeUrl, Connection?.TimeoutSeconds ?? 30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LibreNmsApiException(
                $"The request to LibreNMS timed out after {requestTimeout.TotalSeconds:0} seconds.",
                innerException: ex,
                looksLikeStaleConnection: !timeout.IsCancellationRequested && IsStaleConnectionFailure(ex))
            { IsTimeout = timeout.IsCancellationRequested || !IsStaleConnectionFailure(ex) };
        }
        catch (HttpRequestException ex)
        {
            throw TransportFailure(ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!IsSuccess(response.StatusCode))
            {
                // A graph LibreNMS can't draw answers with its JSON error envelope
                // ("No Data files"), whose message says why (#159).
                throw new LibreNmsApiException(DescribeHttpFailure(response.StatusCode, relativeUrl), response.StatusCode, ErrorMessageOf(content));
            }

            return content;
        }
    }

    public Task<WebFile?> GetWebFileAsync(string webPath, int maxBytes, CancellationToken cancellationToken = default)
    {
        if (!IsPlainWebPath(webPath))
        {
            throw new ArgumentException("Expected a plain path under the web root.", nameof(webPath));
        }

        return TrackReachabilityAsync(() => GetWithRetriesAsync(webPath, () => GetWebFileOnceAsync(webPath, maxBytes, cancellationToken), cancellationToken));
    }

    /// <summary>Relative segments of letters, digits, dots, dashes and underscores only: the path can't climb out of the web root or name another host.</summary>
    internal static bool IsPlainWebPath(string? webPath)
        => !string.IsNullOrEmpty(webPath)
            && webPath.Split('/').All(segment => segment.Length > 0
                && segment != "." && segment != ".."
                && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));

    private async Task<WebFile?> GetWebFileOnceAsync(string webPath, int maxBytes, CancellationToken cancellationToken)
    {
        // Before the client is picked up: it can be replaced (and disposed)
        // while this attempt waits its turn.
        using var turn = await RequestGate.EnterOrPassAsync(cancellationToken).ConfigureAwait(false);

        HttpClient http;
        Uri webBase;
        lock (_sync)
        {
            http = _http ?? throw new LibreNmsApiException("Not connected to a LibreNMS server.");
            webBase = _webBase!;
        }

        // An absolute address from the web root: the client's base is the API's.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(webBase, webPath));
        request.Headers.Accept.ParseAdd("image/svg+xml, image/png, image/*;q=0.8");
        request.Options.Set(SameServerRedirectHandler.DontFollow, true);
        var requestTimeout = RequestTimeout(webPath, Connection?.TimeoutSeconds ?? 30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return null;
            }

            if (!IsSuccess(response.StatusCode))
            {
                throw new LibreNmsApiException(DescribeHttpFailure(response.StatusCode, webPath), response.StatusCode);
            }

            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is not null
                && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return null;
            }

            // Read one byte past the limit, so a body without a length that
            // runs over is seen to and dropped rather than buffered whole.
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes)
                {
                    return null;
                }
            }

            return new WebFile(buffer.ToArray(), contentType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LibreNmsApiException(
                $"The request to LibreNMS timed out after {requestTimeout.TotalSeconds:0} seconds.",
                innerException: ex,
                looksLikeStaleConnection: !timeout.IsCancellationRequested && IsStaleConnectionFailure(ex))
            { IsTimeout = timeout.IsCancellationRequested || !IsStaleConnectionFailure(ex) };
        }
        catch (HttpRequestException ex)
        {
            throw TransportFailure(ex);
        }
    }

    public Task<IReadOnlyList<T>> GetCollectionAsync<T>(
        string relativeUrl,
        string collectionProperty,
        CancellationToken cancellationToken = default)
        => ApiRequestObservation.Observe(relativeUrl, RequestObserver,
            () => GetCollectionCoreAsync<T>(relativeUrl, collectionProperty, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<T>> GetCollectionCoreAsync<T>(string relativeUrl, string collectionProperty, CancellationToken cancellationToken)
    {
        using var document = await SendCoreAsync(HttpMethod.Get, relativeUrl, body: null, cancellationToken)
            .ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty(collectionProperty, out var collection)
            || collection.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<T>();
        }

        if (collection.ValueKind != JsonValueKind.Array)
        {
            throw new LibreNmsApiException(
                $"Expected a list in the '{collectionProperty}' field of the response from {relativeUrl}.");
        }

        try
        {
            var items = collection.Deserialize<List<T>>(LibreNmsJson.Options);
            return items ?? (IReadOnlyList<T>)Array.Empty<T>();
        }
        catch (JsonException ex)
        {
            throw new LibreNmsApiException(
                $"Could not read the '{collectionProperty}' data returned by LibreNMS.",
                innerException: ex);
        }
    }

    /// <summary>The "message" of a JSON error envelope, or null for any other body (an SVG, an HTML error page).</summary>
    private static string? ErrorMessageOf(string content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.TrimStart()[0] != '{')
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("message", out var message)
                   && message.ValueKind == JsonValueKind.String
                ? message.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A message, or the ones a failed validation lists by field:
    /// <c>{"name":["The name has already been taken."]}</c> (#220).
    /// </summary>
    private static string? MessageText(JsonElement message)
    {
        if (message.ValueKind == JsonValueKind.String)
        {
            return message.GetString();
        }

        if (message.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var texts = message.EnumerateObject()
            .SelectMany(field => field.Value.ValueKind == JsonValueKind.Array ? field.Value.EnumerateArray() : Enumerable.Repeat(field.Value, 1))
            .Where(text => text.ValueKind == JsonValueKind.String)
            .Select(text => text.GetString());
        var joined = string.Join(' ', texts);
        return joined.Length > 0 ? joined : null;
    }

    private static JsonDocument ParseEnvelope(HttpStatusCode statusCode, string content, string relativeUrl)
    {
        JsonDocument? document = null;
        string? serverMessage = null;
        string? envelopeStatus = null;

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                document = JsonDocument.Parse(content);

                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (document.RootElement.TryGetProperty("message", out var messageElement))
                    {
                        serverMessage = MessageText(messageElement);
                    }

                    if (document.RootElement.TryGetProperty("status", out var statusElement)
                        && statusElement.ValueKind == JsonValueKind.String)
                    {
                        envelopeStatus = statusElement.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                document?.Dispose();
                document = null;
            }
        }

        if (!IsSuccess(statusCode))
        {
            document?.Dispose();
            throw new LibreNmsApiException(
                DescribeHttpFailure(statusCode, relativeUrl),
                statusCode,
                serverMessage);
        }

        if (document is null)
        {
            throw new LibreNmsApiException(
                $"LibreNMS returned a response that was not JSON for {relativeUrl}. Check that the address points at LibreNMS and not at a login or proxy page.",
                statusCode);
        }

        if (envelopeStatus is not null && !envelopeStatus.Equals("ok", StringComparison.OrdinalIgnoreCase))
        {
            document.Dispose();
            throw new LibreNmsApiException(
                serverMessage ?? $"LibreNMS reported an error for {relativeUrl}.",
                statusCode,
                serverMessage);
        }

        return document;
    }

    private static bool IsSuccess(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 200 && code < 300;
    }

    private static string DescribeHttpFailure(HttpStatusCode statusCode, string relativeUrl) => statusCode switch
    {
        HttpStatusCode.Unauthorized => "LibreNMS rejected the API token.",
        HttpStatusCode.Forbidden => LibreNmsApiException.PermissionDeniedMessage,
        HttpStatusCode.NotFound => $"LibreNMS has no endpoint at '{relativeUrl}'. Check the server address and that the API is enabled.",
        HttpStatusCode.BadGateway => "The LibreNMS server is not responding (bad gateway).",
        HttpStatusCode.ServiceUnavailable => "The LibreNMS server is unavailable.",
        _ => $"LibreNMS returned HTTP {(int)statusCode} for '{relativeUrl}'.",
    };

    /// <summary>The exception for a request that never got an HTTP response - carrying the rejected certificate, when that was why.</summary>
    private LibreNmsApiException TransportFailure(HttpRequestException ex)
    {
        var rejected = IsCertificateRejection(ex) ? Interlocked.Exchange(ref _rejectedCertificate, null) : null;
        if (rejected is not null)
        {
            CertificateRejected?.Invoke(this, rejected);
            return new LibreNmsApiException(CertificateTrust.DescribeRejection(rejected, "LibreNMS"), innerException: ex)
            {
                UntrustedCertificate = rejected,
            };
        }

        return new LibreNmsApiException(DescribeTransportFailure(ex), innerException: ex, looksLikeStaleConnection: IsStaleConnectionFailure(ex));
    }

    private string DescribeTransportFailure(HttpRequestException ex)
    {
        var allowUntrusted = Connection?.AllowUntrustedCertificate == true;

        // Our side rejecting the server's certificate - the one case ticking
        // "Allow untrusted" helps, so only then (and only if it isn't ticked).
        if (IsCertificateRejection(ex) && !allowUntrusted)
        {
            return "The server's TLS certificate was not trusted. Tick 'Allow untrusted certificate' if this is an internal CA or self-signed host.";
        }

        // The far end refusing the handshake (a TLS alert) is something else:
        // whatever answered at that address won't talk TLS for this name -
        // alert 112 is "unrecognised name". A certificate setting won't fix it.
        if (ex.HttpRequestError == HttpRequestError.SecureConnectionError || FindInner<System.Security.Authentication.AuthenticationException>(ex) is not null)
        {
            var alert = System.Text.RegularExpressions.Regex.Match(ex.ToString(), @"TLS alert: '(\d+)'");
            var detail = alert.Success
                ? alert.Groups[1].Value switch
                {
                    "112" => " (TLS alert 112: it doesn't recognise this server name)",
                    "40" => " (TLS alert 40: handshake failure)",
                    "70" => " (TLS alert 70: protocol version)",
                    var code => $" (TLS alert {code})",
                }
                : string.Empty;
            return $"The secure connection couldn't be set up{detail}. Something answered at this address, but not as this LibreNMS server - check the address, or that the server is reachable from here.";
        }

        return ex.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "The server name could not be resolved. Check the address.",
            HttpRequestError.ConnectionError => "Could not connect to the server. Check the address, port and that it is reachable from this machine.",
            _ => $"Could not reach LibreNMS: {ex.Message}",
        };
    }

    /// <summary>This machine rejected the server's certificate (untrusted issuer, wrong name, expired) - as opposed to the server refusing the handshake.</summary>
    /// <remarks>
    /// Every inner exception is read, not only the first: on Linux, .NET 11 wraps
    /// the refusal in another <see cref="System.Security.Authentication.AuthenticationException"/>
    /// that says only "Authentication failed, see inner exception".
    /// </remarks>
    private static bool IsCertificateRejection(Exception ex)
    {
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is System.Security.Authentication.AuthenticationException
                && current.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static T? FindInner<T>(Exception ex) where T : Exception
    {
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _failover.Changed -= OnFailoverChanged;
        Clear();
    }
}
