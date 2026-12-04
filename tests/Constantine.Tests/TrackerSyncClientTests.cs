using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class TrackerSyncClientTests
{
    private static readonly Uri TestBaseUri = new("https://tracker.example.com/");

    [Theory]
    [InlineData("https://tracker.example.com", false, true)]
    [InlineData("https://www.tracker.example.com/", false, true)]
    [InlineData("http://tracker.example.com", false, false)]
    [InlineData("http://localhost:8080", false, false)]
    [InlineData("http://localhost:8080", true, true)]
    [InlineData("http://127.0.0.1:8080", true, true)]
    [InlineData("https://user:pass@tracker.example.com", false, false)]
    [InlineData("https://tracker.example.com/?token=abc", false, false)]
    [InlineData("not-a-url", false, false)]
    public void TryValidateBaseUrlEnforcesHttpsRules(string rawUrl, bool allowLocalDebugHttp, bool expectedValid)
    {
        bool isValid = SyncUrlValidator.TryValidateBaseUrl(rawUrl, allowLocalDebugHttp, out Uri? normalized, out _);

        Assert.Equal(expectedValid, isValid);
        if (expectedValid)
        {
            Assert.NotNull(normalized);
            Assert.EndsWith("/", normalized.AbsolutePath, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ff14bs_sync_abcdefghijklmnopqrstuvwxyz0123456789ABCDEF", true)]
    [InlineData("  ff14bs_sync_valid_body  ", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("ff14bs_sync_", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData("ff14bs_sync_has space", false)]
    public void TryValidateSyncTokenEnforcesPrefixAndRejectsLoginTokens(string rawToken, bool expectedValid)
    {
        bool isValid = SyncTokenValidator.TryValidateSyncToken(rawToken, out string? normalized, out string? errorMessage);

        Assert.Equal(expectedValid, isValid);
        if (expectedValid)
        {
            Assert.NotNull(normalized);
            Assert.Null(errorMessage);
        }
        else
        {
            Assert.Null(normalized);
            Assert.False(string.IsNullOrWhiteSpace(errorMessage));
        }
    }

    [Fact]
    public async Task VerifyConnectionAsyncRejectsBareLoginTokenWithoutNetworkCall()
    {
        int callCount = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        string bareLoginToken = new('a', 64);

        VerifyConnectionResult result = await client.VerifyConnectionAsync(bareLoginToken, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.ShouldPauseAutoSync);
        Assert.Equal(0, callCount);
        Assert.DoesNotContain(bareLoginToken, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncSnapshotAsyncRejectsBareLoginTokenWithoutNetworkCall()
    {
        int callCount = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        string bareLoginToken = new('b', 64);

        SyncSnapshotResult result = await client.SyncSnapshotAsync(bareLoginToken, CreateSampleSnapshot(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.ShouldPauseAutoSync);
        Assert.Equal(0, callCount);
        Assert.DoesNotContain(bareLoginToken, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyConnectionAsyncRefusesOversizedResponseBody()
    {
        // A gzip body that expands far past the cap must not be buffered.
        byte[] huge = new byte[TrackerSyncClient.MaxResponseBodyBytes * 16];
        Array.Fill(huge, (byte)' ');
        using MemoryStream compressed = new();
        using (GZipStream gzip = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(huge, 0, huge.Length);
        }

        using TrackerSyncClient client = new(
            TestBaseUri,
            new DecompressingStub(compressed.ToArray()),
            delayAsync: (_, _) => Task.CompletedTask);

        VerifyConnectionResult result = await client.VerifyConnectionAsync("ff14bs_sync_abcdefghijklmnopqrstuvwxyz0123456789ABCDEF", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Profile);
    }

    [Fact]
    public void SyncTokenProtectionRoundTripsAndHidesTheToken()
    {
        const string token = "ff14bs_sync_abcdefghijklmnopqrstuvwxyz0123456789ABCDEF";

        string stored = SyncTokenProtection.Protect(token);

        Assert.DoesNotContain("ff14bs_sync_", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("ff14bs_sync_", Encoding.UTF8.GetString(Convert.FromBase64String(stored)), StringComparison.Ordinal);
        Assert.True(SyncTokenProtection.TryUnprotect(stored, out string readBack));
        Assert.Equal(token, readBack);
        Assert.True(SyncTokenProtection.TryUnprotect(string.Empty, out string empty));
        Assert.Equal(string.Empty, empty);
        Assert.False(SyncTokenProtection.TryUnprotect("bm90IGEgZHBhcGkgYmxvYg==", out _));
        Assert.False(SyncTokenProtection.TryUnprotect("%%%not-base64%%%", out _));
    }

    [Fact]
    public async Task VerifyConnectionAsyncSendsBearerTokenToPluginMe()
    {
        string? capturedPath = null;
        string? capturedAuthorization = null;

        using StubHttpMessageHandler handler = new(request =>
        {
            capturedPath = request.RequestUri?.AbsolutePath;
            capturedAuthorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":false}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);

        VerifyConnectionResult result = await client.VerifyConnectionAsync("ff14bs_sync_secret_token", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(result.ShouldPauseAutoSync);
        Assert.Equal("/plugin/me", capturedPath);
        Assert.Equal("Bearer ff14bs_sync_secret_token", capturedAuthorization);
        Assert.NotNull(result.Profile);
        Assert.Equal("Warrior OfLight", result.Profile.CharacterName);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task SyncSnapshotAsyncNeverRetriesClientErrorsAndPausesAutoSync(HttpStatusCode statusCode)
    {
        int callCount = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            callCount++;
            return new HttpResponseMessage(statusCode);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        CharacterSyncSnapshot snapshot = CreateSampleSnapshot();

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", snapshot, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.ShouldPauseAutoSync);
        Assert.Equal(statusCode, result.StatusCode);
        Assert.Equal(1, callCount);
        Assert.DoesNotContain("ff14bs_sync_secret_token", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Warrior OfLight", "This website account tracks Warrior OfLight only.")]
    [InlineData(null, "This website account tracks another character only.")]
    [InlineData("   ", "This website account tracks another character only.")]
    public async Task SyncSnapshotAsyncConflictMessageUsesLinkedCharacterWhenKnown(
        string? linkedCharacterName,
        string expectedMessage)
    {
        using StubHttpMessageHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.Conflict));
        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);

        SyncSnapshotResult result = await client.SyncSnapshotAsync(
            "ff14bs_sync_secret_token",
            CreateSampleSnapshot(),
            CancellationToken.None,
            linkedCharacterName);

        Assert.False(result.IsSuccess);
        Assert.True(result.ShouldPauseAutoSync);
        Assert.Contains(expectedMessage, result.Message, StringComparison.Ordinal);
        Assert.Contains("use a separate website account", result.Message, StringComparison.Ordinal);
        Assert.Contains("auto-sync paused", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncSnapshotAsyncRetriesOnceOnServiceUnavailable()
    {
        int callCount = 0;
        long? capturedContentLength = null;

        using StubHttpMessageHandler handler = new(request =>
        {
            callCount++;
            capturedContentLength = request.Content?.Headers.ContentLength;
            return callCount == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        CharacterSyncSnapshot snapshot = CreateSampleSnapshot();

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", snapshot, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(result.ShouldPauseAutoSync);
        Assert.Equal(2, callCount);
        Assert.NotNull(capturedContentLength);
        Assert.True(capturedContentLength > 0);
    }

    [Fact]
    public async Task SyncSnapshotAsyncStopsAfterSingleRetryOnRepeatedServiceUnavailable()
    {
        int callCount = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        CharacterSyncSnapshot snapshot = CreateSampleSnapshot();

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", snapshot, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(result.ShouldPauseAutoSync);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task SyncSnapshotAsyncSendsUncompressedJsonBelowFourKilobytes()
    {
        string[]? capturedEncodings = null;
        byte[]? capturedBody = null;

        using StubHttpMessageHandler handler = new(request =>
        {
            capturedEncodings = request.Content?.Headers.ContentEncoding.ToArray();
            capturedBody = request.Content?.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);
        CharacterSyncSnapshot snapshot = CreateSampleSnapshot();

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", snapshot, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(capturedEncodings);
        Assert.Empty(capturedEncodings);
        Assert.NotNull(capturedBody);
        Assert.True(capturedBody.Length < TrackerSyncClient.GzipThresholdBytes);

        CharacterSyncSnapshot? parsed = CharacterSyncJsonSerializer.DeserializeSnapshot(Encoding.UTF8.GetString(capturedBody));
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.SchemaVersion);
    }

    [Fact]
    public async Task SyncSnapshotAsyncCompressesWithGzipAtOrAboveFourKilobytes()
    {
        string[]? capturedEncodings = null;
        byte[]? capturedBody = null;

        using StubHttpMessageHandler handler = new(request =>
        {
            capturedEncodings = request.Content?.Headers.ContentEncoding.ToArray();
            capturedBody = request.Content?.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        uint[] manyIds = Enumerable.Range(1, 2000).Select(value => (uint)value).ToArray();
        CharacterSyncSnapshot largeSnapshot = new()
        {
            SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
            ExportedAt = DateTimeOffset.UtcNow,
            GameVersion = "2026.11.10",
            CharacterHash = CharacterIdentity.ComputeContentIdHash(12345UL),
            CharacterName = "Warrior OfLight",
            HomeWorld = "Gilgamesh",
            Categories = new Dictionary<string, CategoryProgressPayload>(StringComparer.Ordinal)
            {
                [ProgressionCategories.Duties] = new CategoryProgressPayload
                {
                    Unlocked = manyIds,
                    Completed = manyIds,
                },
            },
        };

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", largeSnapshot, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(capturedEncodings);
        Assert.Equal(["gzip"], capturedEncodings);
        Assert.NotNull(capturedBody);

        using MemoryStream inputStream = new(capturedBody);
        using GZipStream gzipStream = new(inputStream, CompressionMode.Decompress);
        using StreamReader reader = new(gzipStream, Encoding.UTF8);
        string decompressedJson = await reader.ReadToEndAsync();

        CharacterSyncSnapshot? parsed = CharacterSyncJsonSerializer.DeserializeSnapshot(decompressedJson);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed.Categories[ProgressionCategories.Duties].Unlocked);
        Assert.Equal(2000, parsed.Categories[ProgressionCategories.Duties].Unlocked!.Length);
    }

    [Fact]
    public async Task SyncSnapshotAsyncRejectsWirePayloadAboveSixtyFourKilobytesWithoutNetworkCall()
    {
        int callCount = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // High-entropy character name/world values won't compress below 64 KB when repeated across many unique category keys.
        Dictionary<string, CategoryProgressPayload> oversizedCategories = new(StringComparer.Ordinal);
        Random random = new(42);
        byte[] randomBytes = new byte[48];
        for (int index = 0; index < 1500; index++)
        {
            random.NextBytes(randomBytes);
            string key = Convert.ToHexStringLower(randomBytes);
            oversizedCategories[key] = new CategoryProgressPayload
            {
                Unlocked = [(uint)(index + 1)],
            };
        }

        CharacterSyncSnapshot oversizedSnapshot = new()
        {
            SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
            ExportedAt = DateTimeOffset.UtcNow,
            GameVersion = "2026.11.10",
            CharacterHash = CharacterIdentity.ComputeContentIdHash(12345UL),
            CharacterName = "Warrior OfLight",
            HomeWorld = "Gilgamesh",
            Categories = oversizedCategories,
        };

        using TrackerSyncClient client = new(TestBaseUri, handler, delayAsync: NoDelayAsync);

        SyncSnapshotResult result = await client.SyncSnapshotAsync("ff14bs_sync_secret_token", oversizedSnapshot, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.ShouldPauseAutoSync);
        Assert.Equal(0, callCount);
    }

    private static Task NoDelayAsync(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static CharacterSyncSnapshot CreateSampleSnapshot() => new()
    {
        SchemaVersion = CharacterSyncSnapshot.CurrentSchemaVersion,
        ExportedAt = DateTimeOffset.UtcNow,
        GameVersion = "2026.11.10",
        CharacterHash = CharacterIdentity.ComputeContentIdHash(12345UL),
        CharacterName = "Warrior OfLight",
        HomeWorld = "Gilgamesh",
        Categories = new Dictionary<string, CategoryProgressPayload>(StringComparer.Ordinal)
        {
            [ProgressionCategories.Duties] = new CategoryProgressPayload
            {
                Unlocked = [4u],
                Completed = [4u],
            },
        },
    };

    /// <summary>Serves a gzip body through the real decompression of SocketsHttpHandler's path (GZipStream).</summary>
    private sealed class DecompressingStub(byte[] gzipBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StreamContent(new GZipStream(new MemoryStream(gzipBody), CompressionMode.Decompress)),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
