using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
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

    [Fact]
    public async Task LogoutKeepsLinkedCharacterProfileForSameCharacter()
    {
        RawCharacterCapture? current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();
        Assert.Contains("Warrior OfLight", coordinator.GetSyncView().VerifiedProfileText, StringComparison.Ordinal);
        Assert.NotNull(coordinator.GetSyncView().LastSyncedAt);

        coordinator.OnLogout();
        Assert.Equal(string.Empty, coordinator.GetSyncView().VerifiedProfileText);

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        CoordinatorSyncView view = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", view.VerifiedProfileText, StringComparison.Ordinal);
        Assert.NotNull(view.LastSyncedAt);
        Assert.Equal("Progression synced successfully.", view.StatusMessage);
    }

    [Fact]
    public async Task VerifyOnAlternateCharacterShowsMessageAndMainIsRecognizedByName()
    {
        string alternateCharacterHash = CharacterIdentity.ComputeContentIdHash(999UL);
        RawCharacterCapture? current = CreateCaptureFor(
            alternateCharacterHash, "Alt Character", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();

        CoordinatorSyncView alternateView = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", alternateView.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("separate website account", alternateView.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, alternateView.VerifiedProfileText);
        Assert.Null(alternateView.LastSyncedAt);

        current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);

        CoordinatorSyncView mainView = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", mainView.VerifiedProfileText, StringComparison.Ordinal);
        Assert.False(mainView.StatusMessage.StartsWith("This website account tracks ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SuccessfulSyncKeepsCharacterLinkedAfterRename()
    {
        RawCharacterCapture? current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();

        current = CreateCaptureFor(
            SampleHash, "Renamed Main", "Behemoth",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);

        CoordinatorSyncView view = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", view.VerifiedProfileText, StringComparison.Ordinal);
        Assert.False(view.StatusMessage.StartsWith("This website account tracks ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlternateCharacterConflictDoesNotEraseLinkedCharacterProfile()
    {
        string alternateCharacterHash = CharacterIdentity.ComputeContentIdHash(999UL);
        HttpStatusCode nextStatus = HttpStatusCode.OK;
        RawCharacterCapture? current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(nextStatus);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();

        current = CreateCaptureFor(
            alternateCharacterHash, "Alt Character", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        nextStatus = HttpStatusCode.Conflict;
        await coordinator.SyncNowAsync();

        CoordinatorSyncView alternateView = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", alternateView.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("auto-sync paused", alternateView.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, alternateView.VerifiedProfileText);

        // Verifying on the alt must not erase the 409 message or the pause.
        await coordinator.VerifyConnectionAsync();
        alternateView = coordinator.GetSyncView();
        Assert.Contains("auto-sync paused", alternateView.StatusMessage, StringComparison.Ordinal);

        current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);

        CoordinatorSyncView mainView = coordinator.GetSyncView();
        Assert.Contains("Warrior OfLight", mainView.VerifiedProfileText, StringComparison.Ordinal);
        Assert.DoesNotContain("auto-sync paused", mainView.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void LoggedOutTrySaveConnectionSettingsSurfacesValidationAndSuccessStatus()
    {
        FakeSnapshotSource snapshotSource = new(() => null);
        InMemorySettingsStore settingsStore = new();

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)),
                    delayAsync: NoDelayAsync)));

        Assert.False(coordinator.TrySaveConnectionSettings(string.Empty, "bare_login_token_without_prefix"));
        CoordinatorSyncView invalidView = coordinator.GetSyncView();
        Assert.Contains("ff14bs_sync_", invalidView.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, invalidView.VerifiedProfileText);

        Assert.True(coordinator.TrySaveConnectionSettings(string.Empty, "ff14bs_sync_valid_token"));
        CoordinatorSyncView savedView = coordinator.GetSyncView();
        Assert.Equal("Settings saved.", savedView.StatusMessage);
        Assert.Equal(string.Empty, savedView.VerifiedProfileText);
    }

    [Fact]
    public async Task LoggedOutVerifyConnectionSurfacesBusyAndStatusWithoutLeakingPreviousCharacterProfile()
    {
        RawCharacterCapture? current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        TaskCompletionSource<bool> requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HttpResponseMessage> releaseResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockNextVerify = false;

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new AsyncStubHttpMessageHandler(async request =>
                    {
                        if (request.Method == HttpMethod.Get && blockNextVerify)
                        {
                            requestStarted.TrySetResult(true);
                            return await releaseResponse.Task.ConfigureAwait(false);
                        }

                        if (request.Method == HttpMethod.Get)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();
        Assert.Contains("Warrior OfLight", coordinator.GetSyncView().VerifiedProfileText, StringComparison.Ordinal);

        // Logout hides the previous character's profile, last sync time, and status.
        coordinator.OnLogout();
        current = null;
        CoordinatorSyncView afterLogout = coordinator.GetSyncView();
        Assert.Equal(string.Empty, afterLogout.VerifiedProfileText);
        Assert.Null(afterLogout.LastSyncedAt);
        Assert.Equal(string.Empty, afterLogout.StatusMessage);

        // Verify while logged out surfaces IsBusy and StatusMessage, without showing VerifiedProfileText until login.
        blockNextVerify = true;
        Task verifyTask = coordinator.VerifyConnectionAsync();
        await requestStarted.Task;

        CoordinatorSyncView inFlight = coordinator.GetSyncView();
        Assert.True(inFlight.IsBusy);
        Assert.Equal("Verifying connection...", inFlight.StatusMessage);
        Assert.Equal(string.Empty, inFlight.VerifiedProfileText);
        Assert.Null(inFlight.LastSyncedAt);

        releaseResponse.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"lodestone_id":42,"character_name":"Warrior OfLight","home_world":"Gilgamesh","bound":true}""",
                Encoding.UTF8,
                "application/json"),
        });
        await verifyTask;

        CoordinatorSyncView completedLoggedOut = coordinator.GetSyncView();
        Assert.False(completedLoggedOut.IsBusy);
        Assert.Contains("Warrior OfLight", completedLoggedOut.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, completedLoggedOut.VerifiedProfileText);
        Assert.Null(completedLoggedOut.LastSyncedAt);
    }

    [Fact]
    public async Task ReVerifyingDifferentCharacterOnAccountClearsPreviousBoundHash()
    {
        string secondCharacterHash = CharacterIdentity.ComputeContentIdHash(777UL);
        long serverLodestoneId = 42;
        string serverCharacterName = "Warrior OfLight";
        string serverHomeWorld = "Gilgamesh";
        bool serverBound = true;

        RawCharacterCapture? current = CreateCaptureFor(
            SampleHash, "Warrior OfLight", "Gilgamesh",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        FakeSnapshotSource snapshotSource = new(() => current);
        InMemorySettingsStore settingsStore = CreateConfiguredStore(autoSyncEnabled: false);

        using SyncCoordinator coordinator = new(
            snapshotSource,
            settingsStore,
            baseUri => new SyncClientLease(
                new TrackerSyncClient(
                    baseUri,
                    new StubHttpMessageHandler(request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            string boundJson = serverBound ? "true" : "false";
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    $$"""{"lodestone_id":{{serverLodestoneId}},"character_name":"{{serverCharacterName}}","home_world":"{{serverHomeWorld}}","bound":{{boundJson}}}""",
                                    Encoding.UTF8,
                                    "application/json"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }),
                    delayAsync: NoDelayAsync)));

        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        await coordinator.VerifyConnectionAsync();
        await coordinator.SyncNowAsync();

        // Owner unlinks Warrior OfLight on /account and verifies New Main without replacing the sync token.
        serverLodestoneId = 99;
        serverCharacterName = "New Main";
        serverHomeWorld = "Cactuar";
        serverBound = false;

        await coordinator.VerifyConnectionAsync();

        // Old character is now recognized as non-linked instead of staying linked by its old hash.
        CoordinatorSyncView oldCharView = coordinator.GetSyncView();
        Assert.Equal(string.Empty, oldCharView.VerifiedProfileText);
        Assert.Contains("New Main", oldCharView.StatusMessage, StringComparison.Ordinal);

        // Logging into New Main shows the verified profile cleanly.
        current = CreateCaptureFor(
            secondCharacterHash, "New Main", "Cactuar",
            CategoryReadResult.Loaded(ProgressionCategories.Duties, [1u], [1u]));
        await coordinator.RefreshSnapshotAsync(allowAutoSync: false);
        Assert.Contains("New Main", coordinator.GetSyncView().VerifiedProfileText, StringComparison.Ordinal);
    }

    private static RawCharacterCapture CreateCaptureFor(
        string characterHash,
        string characterName,
        string homeWorld,
        params CategoryReadResult[] categories) => new()
        {
            CapturedAt = DateTimeOffset.UtcNow,
            GameVersion = "2026.11.10",
            CharacterHash = characterHash,
            CharacterName = characterName,
            HomeWorld = homeWorld,
            Categories = categories,
        };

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

    private sealed class AsyncStubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return responder(request);
        }
    }
}
