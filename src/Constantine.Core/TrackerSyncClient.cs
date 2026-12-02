using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Constantine.Core;

public sealed record VerifyConnectionResult
{
    public bool IsSuccess { get; init; }
    public HttpStatusCode? StatusCode { get; init; }
    public MeResponse? Profile { get; init; }
    public bool ShouldPauseAutoSync { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed record SyncSnapshotResult
{
    public bool IsSuccess { get; init; }
    public HttpStatusCode? StatusCode { get; init; }
    public bool ShouldPauseAutoSync { get; init; }
    public string Message { get; init; } = string.Empty;
}

public static class TrackerEndpoints
{
    /// <summary>
    /// The only server a Release build talks to, so a sync token can never be
    /// sent to a server someone talked the player into typing.
    /// </summary>
    public const string OfficialServerUrl = "https://www.basicff14dungeontracker.quest/";
}

public static class SyncUrlValidator
{
    public static bool TryValidateBaseUrl(
        string? rawUrl,
        bool allowLocalDebugHttp,
        [NotNullWhen(true)] out Uri? normalizedBaseUri,
        out string? errorMessage)
    {
        normalizedBaseUri = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorMessage = "Server URL is required.";
            return false;
        }

        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed))
        {
            errorMessage = "Server URL is not a valid absolute URL.";
            return false;
        }

        bool isHttps = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLoopbackHttp = string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && (parsed.IsLoopback || string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        bool isAllowedLocalHttp = allowLocalDebugHttp && isLoopbackHttp;

        if (!isHttps && !isAllowedLocalHttp)
        {
            errorMessage = isLoopbackHttp
                ? "Server URL uses http://localhost, which is only enabled in Debug builds (use https:// in Release)."
                : "Server URL must use https://.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            errorMessage = "Server URL must include a host name.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            errorMessage = "Server URL must not contain credentials, query strings, or fragments.";
            return false;
        }

        UriBuilder builder = new(parsed)
        {
            Path = parsed.AbsolutePath.EndsWith('/') ? parsed.AbsolutePath : parsed.AbsolutePath + "/",
        };

        normalizedBaseUri = builder.Uri;
        return true;
    }
}

public static class SyncTokenValidator
{
    public const string RequiredPrefix = "ff14bs_sync_";

    public static bool TryValidateSyncToken(
        string? rawToken,
        [NotNullWhen(true)] out string? normalizedToken,
        out string? errorMessage)
    {
        normalizedToken = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawToken))
        {
            errorMessage = "Sync token is empty.";
            return false;
        }

        string trimmed = rawToken.Trim();
        if (!trimmed.StartsWith(RequiredPrefix, StringComparison.Ordinal))
        {
            errorMessage = "Sync token must start with 'ff14bs_sync_' (do not paste your website login token).";
            return false;
        }

        if (trimmed.Length <= RequiredPrefix.Length)
        {
            errorMessage = "Sync token is incomplete.";
            return false;
        }

        foreach (char character in trimmed)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                errorMessage = "Sync token must not contain whitespace or control characters.";
                return false;
            }
        }

        normalizedToken = trimmed;
        return true;
    }
}

public sealed class TrackerSyncClient : IDisposable
{
    public const string DefaultUserAgent = "Constantine/1.1.0";
    public const int GzipThresholdBytes = 4096;
    public const int MaxWireBodyBytes = 65536;

    /// <summary>
    /// Largest response body the client buffers, after decompression. The
    /// server's answers are a few hundred bytes; the cap stops a hostile or
    /// broken server from exhausting the game's memory (a decompression bomb).
    /// </summary>
    public const int MaxResponseBodyBytes = 65536;

    private const string MeEndpointPath = "plugin/me";
    private const string SyncEndpointPath = "plugin/sync";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private bool _disposed;

    public TrackerSyncClient(
        Uri baseUri,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? timeout = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        string? userAgent = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);

        HttpMessageHandler handler = messageHandler ?? CreateDefaultHandler();
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = baseUri,
            Timeout = timeout ?? DefaultTimeout,
            MaxResponseContentBufferSize = MaxResponseBodyBytes,
        };

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _delayAsync = delayAsync ?? Task.Delay;
    }

    public static SocketsHttpHandler CreateDefaultHandler()
    {
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            },
        };
    }

    public async Task<VerifyConnectionResult> VerifyConnectionAsync(
        string syncToken,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!SyncTokenValidator.TryValidateSyncToken(syncToken, out string? trimmedToken, out string? tokenError))
        {
            return new VerifyConnectionResult
            {
                IsSuccess = false,
                ShouldPauseAutoSync = true,
                Message = tokenError ?? "Sync token is invalid.",
            };
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, MeEndpointPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedToken);

            try
            {
                using HttpResponseMessage response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    MeResponse? profile;
                    try
                    {
                        profile = CharacterSyncJsonSerializer.DeserializeMeResponse(body);
                    }
                    catch (JsonException)
                    {
                        return new VerifyConnectionResult
                        {
                            IsSuccess = false,
                            StatusCode = response.StatusCode,
                            ShouldPauseAutoSync = false,
                            Message = "Server returned an invalid JSON response.",
                        };
                    }

                    if (profile is null)
                    {
                        return new VerifyConnectionResult
                        {
                            IsSuccess = false,
                            StatusCode = response.StatusCode,
                            ShouldPauseAutoSync = false,
                            Message = "Server returned an empty profile response.",
                        };
                    }

                    return new VerifyConnectionResult
                    {
                        IsSuccess = true,
                        StatusCode = response.StatusCode,
                        Profile = profile,
                        ShouldPauseAutoSync = false,
                        Message = profile.Bound
                            ? $"Connected to {profile.CharacterName} ({profile.HomeWorld})."
                            : $"Connected to {profile.CharacterName} ({profile.HomeWorld}) — ready to bind on first sync.",
                    };
                }

                if (IsRetryableStatusCode(response.StatusCode) && attempt == 0)
                {
                    TimeSpan delay = ComputeRetryDelay(response);
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                bool isClientError = IsNonRetryableClientError(response.StatusCode);
                return new VerifyConnectionResult
                {
                    IsSuccess = false,
                    StatusCode = response.StatusCode,
                    ShouldPauseAutoSync = isClientError,
                    Message = DescribeErrorStatus(response.StatusCode),
                };
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 0)
                {
                    await _delayAsync(ComputeDefaultRetryDelay(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return new VerifyConnectionResult
                {
                    IsSuccess = false,
                    ShouldPauseAutoSync = false,
                    Message = "Request timed out while contacting the tracker.",
                };
            }
            catch (HttpRequestException)
            {
                if (attempt == 0)
                {
                    await _delayAsync(ComputeDefaultRetryDelay(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return new VerifyConnectionResult
                {
                    IsSuccess = false,
                    ShouldPauseAutoSync = false,
                    Message = "Network error while contacting the tracker.",
                };
            }
        }

        return new VerifyConnectionResult
        {
            IsSuccess = false,
            ShouldPauseAutoSync = false,
            Message = "Unable to verify connection.",
        };
    }

    public async Task<SyncSnapshotResult> SyncSnapshotAsync(
        string syncToken,
        CharacterSyncSnapshot snapshot,
        CancellationToken cancellationToken,
        string? linkedCharacterName = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!SyncTokenValidator.TryValidateSyncToken(syncToken, out string? trimmedToken, out string? tokenError))
        {
            return new SyncSnapshotResult
            {
                IsSuccess = false,
                ShouldPauseAutoSync = true,
                Message = $"{tokenError ?? "Sync token is invalid."} Auto-sync paused.",
            };
        }

        byte[] payloadBytes = CharacterSyncJsonSerializer.SerializeCompactUtf8Bytes(snapshot);
        bool isCompressed = payloadBytes.Length >= GzipThresholdBytes;
        byte[] wireBytes = isCompressed ? CompressGzip(payloadBytes) : payloadBytes;

        if (wireBytes.Length > MaxWireBodyBytes)
        {
            return new SyncSnapshotResult
            {
                IsSuccess = false,
                ShouldPauseAutoSync = true,
                Message = "Snapshot payload exceeded the 64 KB wire size limit — auto-sync paused.",
            };
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, SyncEndpointPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedToken);

            ByteArrayContent content = new(wireBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8",
            };
            if (isCompressed)
            {
                content.Headers.ContentEncoding.Add("gzip");
            }

            content.Headers.ContentLength = wireBytes.Length;
            request.Content = content;

            try
            {
                using HttpResponseMessage response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return new SyncSnapshotResult
                    {
                        IsSuccess = true,
                        StatusCode = response.StatusCode,
                        ShouldPauseAutoSync = false,
                        Message = "Progression synced successfully.",
                    };
                }

                if (IsRetryableStatusCode(response.StatusCode) && attempt == 0)
                {
                    TimeSpan delay = ComputeRetryDelay(response);
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                bool isClientError = IsNonRetryableClientError(response.StatusCode);
                return new SyncSnapshotResult
                {
                    IsSuccess = false,
                    StatusCode = response.StatusCode,
                    ShouldPauseAutoSync = isClientError,
                    Message = DescribeErrorStatus(response.StatusCode, linkedCharacterName),
                };
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 0)
                {
                    await _delayAsync(ComputeDefaultRetryDelay(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return new SyncSnapshotResult
                {
                    IsSuccess = false,
                    ShouldPauseAutoSync = false,
                    Message = "Sync request timed out.",
                };
            }
            catch (HttpRequestException)
            {
                if (attempt == 0)
                {
                    await _delayAsync(ComputeDefaultRetryDelay(), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return new SyncSnapshotResult
                {
                    IsSuccess = false,
                    ShouldPauseAutoSync = false,
                    Message = "Network error while syncing progression.",
                };
            }
        }

        return new SyncSnapshotResult
        {
            IsSuccess = false,
            ShouldPauseAutoSync = false,
            Message = "Unable to sync progression.",
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    private static byte[] CompressGzip(byte[] uncompressedBytes)
    {
        using MemoryStream outputStream = new();
        using (GZipStream gzipStream = new(outputStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzipStream.Write(uncompressedBytes, 0, uncompressedBytes.Length);
        }

        return outputStream.ToArray();
    }

    private static bool IsNonRetryableClientError(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code is >= 400 and < 500 && statusCode != HttpStatusCode.TooManyRequests;
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan ComputeRetryDelay(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta > MaxRetryDelay ? MaxRetryDelay : delta;
            }

            if (retryAfter.Date is { } date)
            {
                TimeSpan wait = date - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    return wait > MaxRetryDelay ? MaxRetryDelay : wait;
                }
            }
        }

        return ComputeDefaultRetryDelay();
    }

    private static TimeSpan ComputeDefaultRetryDelay()
    {
        int milliseconds = Random.Shared.Next(10_000, 15_001);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    public static string CharacterMismatchMessage(string? linkedCharacterName, bool includePaused)
    {
        string name = (linkedCharacterName ?? string.Empty).Trim();
        string message = name.Length == 0
            ? "This website account tracks another character only. To track this character, use a separate website account"
            : $"This website account tracks {name} only. To track this character, use a separate website account";
        return includePaused ? message + " — auto-sync paused (409)." : message + ".";
    }

    private static string DescribeErrorStatus(HttpStatusCode statusCode, string? linkedCharacterName = null)
    {
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => "Sync token was rejected or revoked (401) — auto-sync paused.",
            HttpStatusCode.Forbidden => "Character is not claimed or Lodestone-verified on your account (403) — auto-sync paused.",
            HttpStatusCode.NotFound => "Sync endpoint not found (404) — check your Server URL; auto-sync paused.",
            HttpStatusCode.Conflict => CharacterMismatchMessage(linkedCharacterName, includePaused: true),
            HttpStatusCode.RequestEntityTooLarge => "Snapshot payload exceeded server size limit (413) — auto-sync paused.",
            HttpStatusCode.UnprocessableEntity => "Server rejected snapshot payload (422) — auto-sync paused.",
            HttpStatusCode.BadRequest => "Server rejected request format (400) — auto-sync paused.",
            HttpStatusCode.TooManyRequests => "Rate limited by tracker (429) — try again later.",
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                string.Create(CultureInfo.InvariantCulture, $"Tracker is temporarily unavailable ({(int)statusCode})."),
            _ when (int)statusCode is >= 400 and < 500 =>
                string.Create(CultureInfo.InvariantCulture, $"Tracker rejected request ({(int)statusCode}) — auto-sync paused."),
            _ => string.Create(CultureInfo.InvariantCulture, $"Tracker returned HTTP {(int)statusCode}."),
        };
    }
}
