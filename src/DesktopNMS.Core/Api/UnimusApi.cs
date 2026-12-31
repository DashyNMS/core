using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Security;
using Microsoft.Extensions.Logging;

namespace DesktopNMS.Core.Api;

/// <summary>
/// HTTP implementation of <see cref="IUnimusApi"/>. A single long-lived
/// instance registered in DI, reconfigured via <see cref="Configure"/>/
/// <see cref="Clear"/> as the user sets up or disables the integration in
/// Settings - the same lifetime shape as <see cref="LibreNmsTransport"/>,
/// so nothing else has to know when Unimus becomes available or not.
/// </summary>
/// <remarks>
/// Unimus returns plain, well-typed JSON (unlike LibreNMS's MySQL-string
/// quirks), so this uses ordinary <see cref="JsonSerializerOptions"/> rather
/// than <c>LibreNmsJson.Options</c>.
///
/// Deliberately simpler than <see cref="LibreNmsTransport"/> otherwise: no
/// stale-pooled-connection or transient-failure retry loop. That machinery
/// exists there because LibreNMS is polled continuously in the background,
/// so a once-in-a-while dropped connection is expected and worth absorbing
/// silently. Every Unimus call is user-initiated (opening the Config tab,
/// clicking Diff or Backup now) - a single clear failure the user can retry
/// by clicking again is the right shape here, not silent background retries.
/// </remarks>
public sealed class UnimusApi : IUnimusApi, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Skips <see cref="UnimusBackup.Bytes"/>, so its text is never made into a string.</summary>
    private static readonly JsonSerializerOptions WithoutContent = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static type =>
                {
                    if (type.Type == typeof(UnimusBackup) && type.Properties.FirstOrDefault(p => p.Name == "bytes") is { } bytes)
                    {
                        type.Properties.Remove(bytes);
                    }
                },
            },
        },
    };

    private readonly ILogger<UnimusApi> _logger;
    private readonly object _sync = new();

    private HttpClient? _http;
    private HttpMessageHandler? _handler;

    /// <summary>The last certificate turned down under "Allow untrusted certificate", picked up by the request that failed on it (#189).</summary>
    private CertificateDetails? _rejectedCertificate;
    private UnimusConnection? _connection;

    public UnimusApi(ILogger<UnimusApi> logger)
    {
        _logger = logger;
    }

    private IRequestGate? _requestGate;

    /// <summary>Optional host limit on requests in flight, as <see cref="LibreNmsTransport.RequestGate"/> (#99), except that a connection test takes a turn too. Null by default.</summary>
    public IRequestGate? RequestGate
    {
        get => Volatile.Read(ref _requestGate);
        set => Volatile.Write(ref _requestGate, value);
    }

    public bool IsConfigured
    {
        get
        {
            lock (_sync)
            {
                return _http is not null;
            }
        }
    }

    public event EventHandler? ConfigurationChanged;

    /// <summary>Points this client at a Unimus instance. Safe to call repeatedly; the previous client and handler are disposed.</summary>
    public void Configure(UnimusConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var sockets = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            UseCookies = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        _rejectedCertificate = null;
        if (connection.AllowUntrustedCertificate)
        {
            sockets.SslOptions.RemoteCertificateValidationCallback = CertificateTrust.CreateCallback(
                connection.WebRoot.Host,
                allowUntrusted: true,
                connection.TrustedCertificates,
                details => _rejectedCertificate = details);
        }

        HttpMessageHandler handler = sockets;
        if (connection.Handler is { } create)
        {
            sockets.Dispose();
            handler = create();
        }

        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = connection.ApiBase,
            Timeout = TimeSpan.FromSeconds(connection.TimeoutSeconds),
        };

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiToken);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DashyNMS/1.1 (+https://librenms.org)");

        HttpClient? oldHttp;
        HttpMessageHandler? oldHandler;

        lock (_sync)
        {
            oldHttp = _http;
            oldHandler = _handler;
            _http = http;
            _handler = handler;
            _connection = connection;
        }

        oldHttp?.Dispose();
        oldHandler?.Dispose();

        _logger.LogInformation("Unimus client configured for {ApiBase}", connection.ApiBase);
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Disables the integration; subsequent calls fail as "not configured".</summary>
    public void Clear()
    {
        HttpClient? oldHttp;
        HttpMessageHandler? oldHandler;

        lock (_sync)
        {
            oldHttp = _http;
            oldHandler = _handler;
            _http = null;
            _handler = null;
            _connection = null;
        }

        oldHttp?.Dispose();
        oldHandler?.Dispose();
        if (oldHttp is not null)
        {
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<UnimusDevice?> FindDeviceAsync(string address, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);

        using var response = await SendAsync(HttpMethod.Get, $"devices/findByAddress/{Uri.EscapeDataString(address)}", cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var envelope = await response.Content.ReadFromJsonAsync<UnimusEnvelope<UnimusDevice>>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Data;
    }

    public async Task<IReadOnlyList<UnimusDevice>> ListAllDevicesAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 500;
        var devices = new List<UnimusDevice>();
        var page = 0;
        int totalPages;

        do
        {
            using var response = await SendAsync(HttpMethod.Get, $"devices?page={page}&size={pageSize}", cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

            var envelope = await ReadAsync<UnimusPagedEnvelope<UnimusDevice>>(response, JsonOptions, cancellationToken).ConfigureAwait(false);
            devices.AddRange(envelope?.Data ?? new List<UnimusDevice>());
            totalPages = envelope?.Paginator?.TotalPages ?? 1;
            page++;
        }
        while (page < totalPages);

        return devices;
    }

    public async Task<IReadOnlyList<UnimusLatestBackup>> ListLatestBackupsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await ReadPagesAsync<UnimusLatestBackup>("devices/backups/latest?", cancellationToken).ConfigureAwait(false);

        // A device added or removed part-way moves the rest between pages, so one can come twice.
        return rows.DistinctBy(r => r.DeviceId).ToList();
    }

    public async Task<IReadOnlyList<UnimusChangedDevice>> ListChangedDevicesAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken cancellationToken = default)
    {
        var since = new DateTimeOffset(DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var until = new DateTimeOffset(DateTime.SpecifyKind(untilUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var rows = await ReadPagesAsync<UnimusChangedDevice>($"devices/findByChangedBackup?since={since}&until={until}&", cancellationToken).ConfigureAwait(false);
        return rows.DistinctBy(r => r.Id).ToList();
    }

    /// <summary>Every page of a list whose rows can carry configurations: read with them left out, and never quoted in an error.</summary>
    private async Task<List<T>> ReadPagesAsync<T>(string pathAndQuery, CancellationToken cancellationToken)
    {
        // The most Unimus documents for a page.
        const int pageSize = 50;
        var rows = new List<T>();
        var page = 0;
        int totalPages;
        do
        {
            using var response = await SendAsync(HttpMethod.Get, $"{pathAndQuery}page={page}&size={pageSize}", cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken, quoteBody: false).ConfigureAwait(false);
            var envelope = await ReadAsync<UnimusPagedEnvelope<T>>(response, WithoutContent, cancellationToken).ConfigureAwait(false);
            rows.AddRange(envelope?.Data ?? []);
            totalPages = envelope?.Paginator?.TotalPages ?? 1;
            page++;
        }
        while (page < totalPages);

        return rows;
    }

    /// <summary>An answer that isn't Unimus's JSON - a proxy's page, say - as this client's own error.</summary>
    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(options, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new UnimusApiException("Unimus sent an answer that couldn't be read.");
        }
    }

    public async Task<UnimusBackup?> GetLatestBackupAsync(int unimusDeviceId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"devices/{unimusDeviceId}/backups/latest", cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken, quoteBody: false).ConfigureAwait(false);

        var envelope = await ReadAsync<UnimusEnvelope<UnimusBackup>>(response, JsonOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Data;
    }

    public async Task<UnimusBackupPage> GetBackupsAsync(int unimusDeviceId, int page = 0, int size = 50, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"devices/{unimusDeviceId}/backups?page={page}&size={size}", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken, quoteBody: false).ConfigureAwait(false);

        var envelope = await ReadAsync<UnimusPagedEnvelope<UnimusBackup>>(response, JsonOptions, cancellationToken).ConfigureAwait(false);

        return new UnimusBackupPage
        {
            Backups = envelope?.Data ?? new List<UnimusBackup>(),
            TotalCount = envelope?.Paginator?.TotalCount ?? 0,
            TotalPages = envelope?.Paginator?.TotalPages ?? 1,
            Page = envelope?.Paginator?.Page ?? page,
        };
    }

    public async Task<string?> GetBackupContentAsync(int unimusDeviceId, int backupId, int page = 0, int size = 50, CancellationToken cancellationToken = default)
    {
        var result = await GetBackupsAsync(unimusDeviceId, page, size, cancellationToken).ConfigureAwait(false);
        return result.Backups.FirstOrDefault(b => b.Id == backupId)?.Content;
    }

    public async Task<UnimusBackupDiff?> GetDiffAsync(int origBackupId, int revBackupId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"backups/diff?origId={origBackupId}&revId={revBackupId}", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken, quoteBody: false).ConfigureAwait(false);

        var envelope = await ReadAsync<UnimusEnvelope<UnimusBackupDiff>>(response, JsonOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Data;
    }

    public async Task<UnimusBackupJobResult> TriggerBackupAsync(int unimusDeviceId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Patch, $"jobs/backup?id={unimusDeviceId}", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var envelope = await response.Content.ReadFromJsonAsync<UnimusEnvelope<UnimusBackupJobResult>>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Data ?? new UnimusBackupJobResult();
    }

    public async Task<UnimusBackupJobResult> TriggerBackupsAsync(IReadOnlyCollection<int> unimusDeviceIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(unimusDeviceIds);
        if (unimusDeviceIds.Count == 0 || unimusDeviceIds.Any(id => id <= 0))
        {
            throw new ArgumentException("Name the devices to back up: without an id, Unimus backs up every device it has.", nameof(unimusDeviceIds));
        }

        using var response = await SendAsync(HttpMethod.Patch, $"jobs/backup?id={string.Join(',', unimusDeviceIds.Distinct())}", cancellationToken).ConfigureAwait(false);

        // Unimus answers 403 with a 404 inside when it doesn't have one of the devices, which isn't the token's fault.
        if (response.StatusCode == HttpStatusCode.Forbidden && await IsNotFoundInsideAsync(response, cancellationToken).ConfigureAwait(false))
        {
            throw new UnimusApiException("Unimus no longer has one of these devices, so it started none of their backups. Refresh and try again.", HttpStatusCode.NotFound);
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var envelope = await ReadAsync<UnimusEnvelope<UnimusBackupJobResult>>(response, JsonOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Data ?? throw new UnimusApiException("Unimus didn't say which backups it started.");
    }

    private static async Task<bool> IsNotFoundInsideAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() == 404;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "devices/findByAddress/dashynms-connection-test", cancellationToken).ConfigureAwait(false);

        // 404 (no such device) is exactly what a working, authenticated
        // connection returns for a made-up address - success for this purpose.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativeUrl, CancellationToken cancellationToken)
    {
        // Before the client is picked up: it can be replaced (and disposed)
        // while this attempt waits its turn.
        using var turn = await RequestGate.EnterOrPassAsync(cancellationToken).ConfigureAwait(false);

        HttpClient http;
        lock (_sync)
        {
            http = _http ?? throw new UnimusApiException("Unimus is not configured.");
        }

        using var request = new HttpRequestMessage(method, relativeUrl);

        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new UnimusApiException($"The request to Unimus timed out after {http.Timeout.TotalSeconds:0} seconds.", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Could not reach Unimus at {BaseAddress}", http.BaseAddress);
            var rejected = Interlocked.Exchange(ref _rejectedCertificate, null);
            throw new UnimusApiException(rejected is null ? DescribeTransportFailure(ex) : CertificateTrust.DescribeRejection(rejected, "Unimus"), innerException: ex)
            {
                UntrustedCertificate = rejected,
            };
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken, bool quoteBody = true)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnimusApiException("Unimus rejected the API token.", response.StatusCode);
        }

        // The requests that carry configurations don't quote the answer: messages end up in logs.
        if (!quoteBody)
        {
            throw new UnimusApiException("Unimus couldn't answer the request.", response.StatusCode);
        }

        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort only - fall through with no extra detail.
        }

        var detail = string.IsNullOrWhiteSpace(body) ? string.Empty : $": {body.Trim()}";
        throw new UnimusApiException($"Unimus returned {(int)response.StatusCode} {response.ReasonPhrase}{detail}", response.StatusCode);
    }

    private static string DescribeTransportFailure(HttpRequestException ex) => ex.InnerException switch
    {
        System.Security.Authentication.AuthenticationException => "Could not verify Unimus's TLS certificate. If it uses a self-signed or internal certificate, enable \"Allow an untrusted or self-signed certificate\" in Settings.",
        _ => $"Could not reach Unimus: {ex.Message}",
    };

    public void Dispose()
    {
        _http?.Dispose();
        _handler?.Dispose();
    }
}

/// <summary>Unimus's standard single-object envelope: <c>{"data": {...}}</c>.</summary>
internal sealed class UnimusEnvelope<T>
{
    public T? Data { get; set; }
}

/// <summary>Unimus's paginated-list envelope: <c>{"data": [...], "paginator": {...}}</c>.</summary>
internal sealed class UnimusPagedEnvelope<T>
{
    public List<T>? Data { get; set; }

    public UnimusPaginator? Paginator { get; set; }
}

internal sealed class UnimusPaginator
{
    public int TotalCount { get; set; }

    public int TotalPages { get; set; }

    public int Page { get; set; }
}
