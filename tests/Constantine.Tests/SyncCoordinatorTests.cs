using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Constantine.Core;
using Xunit;

namespace Constantine.Tests;

public sealed class SyncCoordinatorTests
{
    private static readonly string SampleHash = CharacterIdentity.ComputeContentIdHash(987654321UL);

    [Fact]
    public async Task ScheduleDebouncedCaptureCoalescesRapidEventsIntoSingleUpload()
    {
        int captureCount = 0;
        int uploadCount = 0;
        TaskCompletionSource<bool> uploadCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeSnapshotSource snapshotSource = new(() =>
        {
            Interlocked.Increment(ref captureCount);
            return CreateCapture(
                CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u, 2u], [1u]));
        });

        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: true);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ =>
                    {
                        Interlocked.Increment(ref uploadCount);
                        uploadCompleted.TrySetResult(true);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)),
            debounceDelay: TimeSpan.FromMilliseconds(80));

        coordinator.ScheduleDebouncedCapture(allowAutoSync: true);
        coordinator.ScheduleDebouncedCapture(allowAutoSync: true);
        coordinator.ScheduleDebouncedCapture(allowAutoSync: true);

        Task completed = await Task.WhenAny(uploadCompleted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(uploadCompleted.Task, completed);

        await Task.Delay(TimeSpan.FromMilliseconds(120));
        Assert.Equal(1, captureCount);
        Assert.Equal(1, uploadCount);
    }

    [Fact]
    public async Task RefreshSnapshotAsyncSkipsNetworkCallWhenDeltaIsEmpty()
    {
        int uploadCount = 0;
        RawCharacterCapture capture = CreateCapture(
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u, 2u], [1u]));

        FakeSnapshotSource snapshotSource = new(() => capture);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: true);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ =>
                    {
                        Interlocked.Increment(ref uploadCount);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);

        Assert.Equal(1, uploadCount);
    }

    [Fact]
    public async Task ConflictResponsePausesAutoSyncAndManualSyncNowUnpauses()
    {
        int uploadCount = 0;
        HttpStatusCode nextStatusCode = HttpStatusCode.Conflict;

        FakeSnapshotSource snapshotSource = new(() =>
            CreateCapture(CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u, 2u], [1u])));
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: true);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ =>
                    {
                        Interlocked.Increment(ref uploadCount);
                        return new HttpResponseMessage(nextStatusCode);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        Assert.Equal(1, uploadCount);
        Assert.True(coordinator.GetSyncView().IsAutoSyncPaused);

        // Subsequent automatic refresh must not hit the network while paused.
        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        Assert.Equal(1, uploadCount);

        // Manual SyncNowAsync unpauses and uploads all loaded categories.
        nextStatusCode = HttpStatusCode.OK;
        await coordinator.SyncNowAsync();
        Assert.Equal(2, uploadCount);
        Assert.False(coordinator.GetSyncView().IsAutoSyncPaused);
    }

    [Fact]
    public async Task AutoSyncPreservesPreviouslySyncedUnloadedCategoryDigest()
    {
        int uploadCount = 0;
        CategoryReadResult initialAchievements = CategoryReadResult.Loaded("achievements", [10u, 20u]);
        string expectedAchievementsDigest = SnapshotBuilder.ComputeCategoryDigest(SampleHash, initialAchievements);

        RawCharacterCapture currentCapture = CreateCapture(
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]),
            initialAchievements);

        FakeSnapshotSource snapshotSource = new(() => currentCapture);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: true);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ =>
                    {
                        Interlocked.Increment(ref uploadCount);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        // First sync records both duties and achievements digests.
        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        Assert.Equal(1, uploadCount);

        // Next capture has updated duties, but achievements are not loaded in client memory.
        currentCapture = CreateCapture(
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u, 2u], [1u]),
            CategoryReadResult.NotLoaded("achievements"));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        Assert.Equal(2, uploadCount);

        IReadOnlyDictionary<string, string>? savedDigests = settingsStore.GetLastSyncedDigests(SampleHash);
        Assert.NotNull(savedDigests);
        Assert.True(savedDigests.TryGetValue("achievements", out string? preservedDigest));
        Assert.Equal(expectedAchievementsDigest, preservedDigest);
    }

    [Fact]
    public async Task OperationsAfterDisposeReturnCleanlyWithoutThrowing()
    {
        FakeSnapshotSource snapshotSource = new(() =>
            CreateCapture(CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u])));
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: true);

        SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)),
                    delayAsync: NoDelayAsync)));

        coordinator.Dispose();
        coordinator.Dispose();

        await coordinator.RefreshSnapshotAsync(allowAutoSync: true);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();
        await coordinator.SaveJsonFileAsync(System.IO.Path.GetTempPath());
    }

    [Fact]
    public async Task ReleaseBuildIgnoresTypedServerUrlAndUsesOfficialServer()
    {
        Uri? usedBaseUri = null;
        FakeSnapshotSource snapshotSource = new(() => null);
        InMemorySettingsStore settingsStore = new();

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri =>
            {
                usedBaseUri = baseUri;
                return new SyncClientLease(new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)),
                    delayAsync: NoDelayAsync));
            },
            allowLocalDebugHttp: false);

        bool saved = coordinator.TrySaveConnectionSettings("https://attacker.example.net", "ff14bs_sync_valid_token");
        await coordinator.VerifyConnectionAsync();

        Assert.True(saved);
        Assert.Equal(string.Empty, settingsStore.ServerUrl);
        Assert.Equal(TrackerEndpoints.OfficialServerUrl, coordinator.EffectiveServerUrl);
        Assert.Equal(new Uri(TrackerEndpoints.OfficialServerUrl), usedBaseUri);
    }

    [Fact]
    public void DebugBuildAcceptsLocalServerUrl()
    {
        FakeSnapshotSource snapshotSource = new(() => null);
        InMemorySettingsStore settingsStore = new();

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(new TrackerSyncClient(baseUri, new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))),
            allowLocalDebugHttp: true);

        Assert.True(coordinator.TrySaveConnectionSettings("http://localhost:8080", "ff14bs_sync_valid_token"));
        Assert.Equal("http://localhost:8080", coordinator.EffectiveServerUrl);
    }

    private static RawCharacterCapture CreateCapture(params CategoryReadResult[] categories) => new()
    {
        CapturedAt = DateTimeOffset.UtcNow,
        GameVersion = "2026.11.10",
        CharacterHash = SampleHash,
        CharacterName = "Warrior OfLight",
        HomeWorld = "Gilgamesh",
        Categories = categories,
    };

    private static InMemorySettingsStore CreateConfiguredStore(bool autoSyncEnabled)
    {
        InMemorySettingsStore store = new();
        store.SaveConnectionSettings("https://tracker.example.com", "ff14bs_sync_secret_token");
        if (autoSyncEnabled)
        {
            store.SetAutoSyncEnabledForCharacter(SampleHash, true);
        }

        return store;
    }

    private static Task NoDelayAsync(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private sealed class FakeSnapshotSource(Func<RawCharacterCapture?> captureFactory) : IGameSnapshotSource
    {
        public Task<RawCharacterCapture?> CaptureOnMainThreadAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(captureFactory());
        }
    }

    private sealed class InMemorySettingsStore : ISyncSettingsStore
    {
        private readonly HashSet<string> _autoSyncCharacters = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _digestsByCharacter = new(StringComparer.Ordinal);

        public string ServerUrl { get; private set; } = string.Empty;
        public string SyncToken { get; private set; } = string.Empty;

        public bool IsAutoSyncEnabledForCharacter(string characterHash) => _autoSyncCharacters.Contains(characterHash);

        public bool SetAutoSyncEnabledForCharacter(string characterHash, bool enabled)
        {
            return enabled
                ? _autoSyncCharacters.Add(characterHash)
                : _autoSyncCharacters.Remove(characterHash);
        }

        public bool SaveConnectionSettings(string serverUrl, string syncToken)
        {
            bool changed = !string.Equals(ServerUrl, serverUrl, StringComparison.Ordinal)
                || !string.Equals(SyncToken, syncToken, StringComparison.Ordinal);
            ServerUrl = serverUrl;
            SyncToken = syncToken;
            return changed;
        }

        public IReadOnlyDictionary<string, string>? GetLastSyncedDigests(string characterHash)
        {
            return _digestsByCharacter.TryGetValue(characterHash, out Dictionary<string, string>? stored)
                ? new Dictionary<string, string>(stored, StringComparer.Ordinal)
                : null;
        }

        public void MergeSyncedDigests(string characterHash, IReadOnlyDictionary<string, string> updatedDigests)
        {
            if (!_digestsByCharacter.TryGetValue(characterHash, out Dictionary<string, string>? stored))
            {
                stored = new Dictionary<string, string>(StringComparer.Ordinal);
                _digestsByCharacter[characterHash] = stored;
            }

            foreach (KeyValuePair<string, string> entry in updatedDigests)
            {
                stored[entry.Key] = entry.Value;
            }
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
