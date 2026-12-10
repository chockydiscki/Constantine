using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Constantine.Core;

public interface IGameSnapshotSource
{
    Task<RawCharacterCapture?> CaptureOnMainThreadAsync(CancellationToken cancellationToken);
}

public interface ISyncSettingsStore
{
    string ServerUrl { get; }
    string SyncToken { get; }
    bool IsAutoSyncEnabledForCharacter(string characterHash);
    bool SetAutoSyncEnabledForCharacter(string characterHash, bool enabled);
    bool SaveConnectionSettings(string serverUrl, string syncToken);
    IReadOnlyDictionary<string, string>? GetLastSyncedDigests(string characterHash);
    void MergeSyncedDigests(string characterHash, IReadOnlyDictionary<string, string> updatedDigests);
}

public sealed record CoordinatorSnapshotView
{
    public bool IsReady { get; init; }
    public string CharacterHash { get; init; } = string.Empty;
    public string CharacterHashPrefix { get; init; } = string.Empty;
    public string CharacterName { get; init; } = string.Empty;
    public string HomeWorld { get; init; } = string.Empty;
    public int DutiesUnlockedCount { get; init; }
    public int DutiesCompletedCount { get; init; }
    public int QuestsCompletedCount { get; init; }
    /// <summary>Owned rows per collectible category key (ProgressionCategories.Collectibles).</summary>
    public IReadOnlyDictionary<string, int> OwnedCounts { get; init; } = new Dictionary<string, int>();
    public int LoadedCategoryCount { get; init; }
    public DateTimeOffset? LastRefreshedAt { get; init; }
}

public sealed record CoordinatorSyncView
{
    public bool IsBusy { get; init; }
    public bool IsAutoSyncPaused { get; init; }
    public DateTimeOffset? CooldownEndsAt { get; init; }
    public DateTimeOffset? LastSyncedAt { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public string VerifiedProfileText { get; init; } = string.Empty;
    /// <summary>The capture this view belongs to; empty before the first capture.</summary>
    public string CharacterHash { get; init; } = string.Empty;
}

public sealed class SyncClientLease : IDisposable
{
    private readonly IDisposable? _ownedResource;
    private bool _disposed;

    public SyncClientLease(TrackerSyncClient client, IDisposable? ownedResource = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        Client = client;
        _ownedResource = ownedResource;
    }

    public TrackerSyncClient Client { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Client.Dispose();
        _ownedResource?.Dispose();
    }
}

public sealed class SyncCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan DefaultManualSyncCooldown = TimeSpan.FromSeconds(10);

    private static readonly CoordinatorSyncView EmptySyncView = new();

    private readonly IGameSnapshotSource _snapshotSource;
    private readonly ISyncSettingsStore _settingsStore;
    private readonly Func<Uri, SyncClientLease> _clientFactory;
    private readonly bool _allowLocalDebugHttp;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _manualSyncCooldown;
    private readonly Action<string, Exception?>? _logError;
    private readonly Action<string>? _logInformation;

    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private readonly Lock _stateLock = new();

    private CancellationTokenSource? _debounceCancellation;
    private SyncClientLease? _clientLease;
    private Uri? _clientBaseUri;
    private CharacterSyncSnapshot? _latestSnapshot;
    private CoordinatorSnapshotView _snapshotView = new();
    private CoordinatorSyncView _syncView = new();
    private readonly Dictionary<string, CoordinatorSyncView> _syncViews = new(StringComparer.Ordinal);
    private string _activeCharacterHash = string.Empty;
    private long _linkedLodestoneId;
    private string _linkedCharacterName = string.Empty;
    private string _linkedHomeWorld = string.Empty;
    private string _verifiedProfileText = string.Empty;
    private bool _linkedCharacterKnown;
    private readonly HashSet<string> _linkedCharacterHashes = new(StringComparer.Ordinal);
    private bool _isAutoSyncPaused;
    private bool _disposed;

    public SyncCoordinator(
        IGameSnapshotSource snapshotSource,
        ISyncSettingsStore settingsStore,
        Func<Uri, SyncClientLease> clientFactory,
        bool allowLocalDebugHttp = false,
        TimeSpan? debounceDelay = null,
        TimeSpan? manualSyncCooldown = null,
        Action<string, Exception?>? logError = null,
        Action<string>? logInformation = null)
    {
        ArgumentNullException.ThrowIfNull(snapshotSource);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(clientFactory);

        _snapshotSource = snapshotSource;
        _settingsStore = settingsStore;
        _clientFactory = clientFactory;
        _allowLocalDebugHttp = allowLocalDebugHttp;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _manualSyncCooldown = manualSyncCooldown ?? DefaultManualSyncCooldown;
        _logError = logError;
        _logInformation = logInformation;
    }

    public CoordinatorSnapshotView GetSnapshotView() => Volatile.Read(ref _snapshotView);

    public CoordinatorSyncView GetSyncView()
    {
        lock (_stateLock)
        {
            CoordinatorSnapshotView snapshot = Volatile.Read(ref _snapshotView);
            if (!snapshot.IsReady || string.IsNullOrEmpty(snapshot.CharacterHash))
            {
                if (string.IsNullOrEmpty(_activeCharacterHash)
                    && string.IsNullOrEmpty(_syncView.CharacterHash)
                    && (_syncView.IsBusy || _syncView.IsAutoSyncPaused || !string.IsNullOrEmpty(_syncView.StatusMessage)))
                {
                    return _syncView with
                    {
                        VerifiedProfileText = string.Empty,
                        LastSyncedAt = null,
                    };
                }

                return EmptySyncView;
            }

            if (_activeCharacterHash != snapshot.CharacterHash
                || _syncView.CharacterHash != snapshot.CharacterHash)
            {
                return EmptySyncView;
            }

            return _syncView;
        }
    }

    public CharacterSyncSnapshot? GetLatestSnapshot() => Volatile.Read(ref _latestSnapshot);

    public bool IsAutoSyncEnabledForCharacter(string characterHash)
    {
        return _settingsStore.IsAutoSyncEnabledForCharacter(characterHash);
    }

    public void SetAutoSyncEnabledForCharacter(string characterHash, bool enabled)
    {
        bool changed = _settingsStore.SetAutoSyncEnabledForCharacter(characterHash, enabled);
        if (!changed)
        {
            return;
        }

        bool isPaused;
        lock (_stateLock)
        {
            if (enabled)
            {
                _isAutoSyncPaused = false;
            }

            isPaused = _isAutoSyncPaused;
        }

        UpdateSyncView(current => current with
        {
            IsAutoSyncPaused = isPaused,
            StatusMessage = enabled
                ? "Automatic sync enabled for this character."
                : "Automatic sync disabled for this character.",
        });
    }

    /// <summary>
    /// The server this build talks to: always <see cref="TrackerEndpoints.OfficialServerUrl"/>
    /// in Release; Debug builds may use the saved URL (local testing).
    /// </summary>
    public string EffectiveServerUrl
    {
        get
        {
            string saved = _settingsStore.ServerUrl;
            return _allowLocalDebugHttp && !string.IsNullOrWhiteSpace(saved) ? saved : TrackerEndpoints.OfficialServerUrl;
        }
    }

    public bool TrySaveConnectionSettings(string serverUrl, string syncToken)
    {
        // Release builds ignore any typed URL and store none.
        string trimmedUrl = _allowLocalDebugHttp ? serverUrl.Trim() : string.Empty;
        string trimmedToken = syncToken.Trim();

        if (!string.IsNullOrEmpty(trimmedUrl)
            && !SyncUrlValidator.TryValidateBaseUrl(trimmedUrl, _allowLocalDebugHttp, out _, out string? urlError))
        {
            UpdateSyncView(current => current with
            {
                StatusMessage = urlError ?? "Invalid Server URL.",
            });
            return false;
        }

        if (!string.IsNullOrEmpty(trimmedToken)
            && !SyncTokenValidator.TryValidateSyncToken(trimmedToken, out _, out string? tokenError))
        {
            UpdateSyncView(current => current with
            {
                StatusMessage = tokenError ?? "Invalid sync token.",
            });
            return false;
        }

        bool changed = _settingsStore.SaveConnectionSettings(trimmedUrl, trimmedToken);
        if (!changed)
        {
            UpdateSyncView(current => current with
            {
                StatusMessage = "Settings saved.",
            });
            return true;
        }

        lock (_stateLock)
        {
            _isAutoSyncPaused = false;
            _linkedLodestoneId = 0;
            _linkedCharacterKnown = false;
            _linkedCharacterName = string.Empty;
            _linkedHomeWorld = string.Empty;
            _verifiedProfileText = string.Empty;
            _linkedCharacterHashes.Clear();
            _syncViews.Clear();
            _syncView = new CoordinatorSyncView
            {
                CharacterHash = _activeCharacterHash,
                IsAutoSyncPaused = false,
            };
        }

        UpdateSyncView(current => current with
        {
            IsAutoSyncPaused = false,
            StatusMessage = "Settings saved.",
        });
        return true;
    }

    public void ReportStatusMessage(string statusMessage)
    {
        UpdateSyncView(current => current with { StatusMessage = statusMessage });
    }

    public void OnLogin()
    {
        lock (_stateLock)
        {
            _isAutoSyncPaused = false;
        }

        ScheduleDebouncedCapture(allowAutoSync: true);
    }

    public void OnLogout()
    {
        CancelDebounceTimer();

        lock (_stateLock)
        {
            _isAutoSyncPaused = false;
            if (!string.IsNullOrEmpty(_syncView.CharacterHash))
            {
                _syncViews[_syncView.CharacterHash] = _syncView;
            }

            _activeCharacterHash = string.Empty;
            _syncView = new CoordinatorSyncView();
        }

        Volatile.Write(ref _latestSnapshot, null);
        Volatile.Write(ref _snapshotView, new CoordinatorSnapshotView());
    }

    public void ScheduleDebouncedCapture(bool allowAutoSync)
    {
        if (_disposed)
        {
            return;
        }

        CancellationTokenSource linkedCancellation;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _debounceCancellation?.Cancel();
            _debounceCancellation?.Dispose();
            _debounceCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            linkedCancellation = _debounceCancellation;
        }

        _ = RunDebouncedCaptureAsync(allowAutoSync, linkedCancellation.Token);
    }

    public async Task RefreshSnapshotAsync(bool allowAutoSync, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        try
        {
            using CancellationTokenSource linkedCancellation = CreateLinkedTokenSource(cancellationToken);
            CancellationToken effectiveToken = linkedCancellation.Token;

            RawCharacterCapture? capture = await _snapshotSource
                .CaptureOnMainThreadAsync(effectiveToken)
                .ConfigureAwait(false);

            if (capture is null)
            {
                Volatile.Write(ref _latestSnapshot, null);
                Volatile.Write(ref _snapshotView, new CoordinatorSnapshotView());
                return;
            }

            CharacterSyncSnapshot fullSnapshot = SnapshotBuilder.BuildFullSnapshot(capture);
            PublishSnapshot(fullSnapshot);

            if (!allowAutoSync || !IsAutoSyncAllowedNow(capture.CharacterHash))
            {
                return;
            }

            await UploadCaptureAsync(capture, isManual: false, effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on unload, logout, or debounce cancellation.
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            // Coordinator was disposed concurrently during shutdown.
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Failed to read character progression snapshot.", exception);
        }
    }

    public async Task VerifyConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        bool acquired = false;
        try
        {
            using CancellationTokenSource linkedCancellation = CreateLinkedTokenSource(cancellationToken);
            CancellationToken effectiveToken = linkedCancellation.Token;

            await _operationSemaphore.WaitAsync(effectiveToken).ConfigureAwait(false);
            acquired = true;

            string serverUrl = EffectiveServerUrl;
            string syncToken = _settingsStore.SyncToken;

            if (!TryGetOrCreateSyncClient(serverUrl, out TrackerSyncClient? client, out string? errorMessage))
            {
                UpdateSyncView(current => current with { StatusMessage = errorMessage ?? "Invalid server configuration." });
                return;
            }

            UpdateSyncView(current => current with { IsBusy = true, StatusMessage = "Verifying connection..." });

            VerifyConnectionResult result = await client!
                .VerifyConnectionAsync(syncToken, effectiveToken)
                .ConfigureAwait(false);

            bool isPaused;
            lock (_stateLock)
            {
                if (result.ShouldPauseAutoSync)
                {
                    _isAutoSyncPaused = true;
                }

                isPaused = _isAutoSyncPaused;
            }

            string statusMessage = result.Message;
            bool linked = false;
            if (result.IsSuccess && result.Profile is not null)
            {
                string characterMismatchMessage;
                bool snapshotReady;
                lock (_stateLock)
                {
                    if ((_linkedLodestoneId != 0 && _linkedLodestoneId != result.Profile.LodestoneId)
                        || !result.Profile.Bound)
                    {
                        _linkedCharacterHashes.Clear();
                        _syncViews.Clear();
                    }

                    _linkedLodestoneId = result.Profile.LodestoneId;
                    _linkedCharacterKnown = true;
                    _linkedCharacterName = (result.Profile.CharacterName ?? string.Empty).Trim();
                    _linkedHomeWorld = (result.Profile.HomeWorld ?? string.Empty).Trim();
                    _verifiedProfileText = result.Message;
                    CoordinatorSnapshotView snapshot = Volatile.Read(ref _snapshotView);
                    snapshotReady = snapshot.IsReady;
                    linked = snapshotReady
                        && IsLinkedCharacterLocked(snapshot.CharacterHash, snapshot.CharacterName, snapshot.HomeWorld);
                    characterMismatchMessage = TrackerSyncClient.CharacterMismatchMessage(
                        _linkedCharacterName, includePaused: isPaused);
                }

                if (!linked && snapshotReady)
                {
                    statusMessage = characterMismatchMessage;
                }
            }

            UpdateSyncView(current => current with
            {
                IsBusy = false,
                IsAutoSyncPaused = isPaused,
                VerifiedProfileText = linked ? _verifiedProfileText : string.Empty,
                StatusMessage = statusMessage,
            });
        }
        catch (OperationCanceledException)
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Failed to verify tracker connection.", exception);
            UpdateSyncView(current => current with
            {
                IsBusy = false,
                StatusMessage = "Unexpected error while verifying connection.",
            });
        }
        finally
        {
            if (acquired)
            {
                ReleaseOperationSemaphore();
            }
        }
    }

    public async Task SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        try
        {
            using CancellationTokenSource linkedCancellation = CreateLinkedTokenSource(cancellationToken);
            CancellationToken effectiveToken = linkedCancellation.Token;

            RawCharacterCapture? capture = await _snapshotSource
                .CaptureOnMainThreadAsync(effectiveToken)
                .ConfigureAwait(false);

            if (capture is null)
            {
                UpdateSyncView(current => current with { StatusMessage = "Character is not ready yet." });
                return;
            }

            CharacterSyncSnapshot fullSnapshot = SnapshotBuilder.BuildFullSnapshot(capture);
            PublishSnapshot(fullSnapshot);

            lock (_stateLock)
            {
                _isAutoSyncPaused = false;
            }

            await UploadCaptureAsync(capture, isManual: true, effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Failed to perform manual progression sync.", exception);
            UpdateSyncView(current => current with
            {
                IsBusy = false,
                StatusMessage = "Unexpected error while syncing progression.",
            });
        }
    }

    public async Task SaveJsonFileAsync(string exportsDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportsDirectory);

        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        CharacterSyncSnapshot? snapshot = Volatile.Read(ref _latestSnapshot);
        if (snapshot is null)
        {
            UpdateSyncView(current => current with { StatusMessage = "No progression snapshot is ready yet." });
            return;
        }

        bool acquired = false;
        try
        {
            using CancellationTokenSource linkedCancellation = CreateLinkedTokenSource(cancellationToken);
            CancellationToken effectiveToken = linkedCancellation.Token;

            await _operationSemaphore.WaitAsync(effectiveToken).ConfigureAwait(false);
            acquired = true;

            UpdateSyncView(current => current with { IsBusy = true, StatusMessage = "Saving JSON file..." });

            string fileName = string.Create(
                CultureInfo.InvariantCulture,
                $"progression-{CharacterIdentity.GetShortPrefix(snapshot.CharacterHash)}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");
            string targetPath = Path.Combine(exportsDirectory, fileName);

            await AtomicFileExporter.WriteSnapshotAsync(targetPath, snapshot, effectiveToken).ConfigureAwait(false);

            _logInformation?.Invoke($"Exported progression snapshot JSON to {targetPath}.");
            UpdateSyncView(current => current with
            {
                IsBusy = false,
                StatusMessage = $"Saved JSON export to {targetPath}",
            });
        }
        catch (OperationCanceledException)
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Failed to write JSON export file.", exception);
            UpdateSyncView(current => current with
            {
                IsBusy = false,
                StatusMessage = "Failed to save JSON export file.",
            });
        }
        finally
        {
            if (acquired)
            {
                ReleaseOperationSemaphore();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _lifetimeCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        CancelDebounceTimer();

        lock (_stateLock)
        {
            _clientLease?.Dispose();
            _clientLease = null;
            _clientBaseUri = null;
        }

        _operationSemaphore.Dispose();
        _lifetimeCancellation.Dispose();
    }

    private async Task RunDebouncedCaptureAsync(bool allowAutoSync, CancellationToken cancellationToken)
    {
        try
        {
            if (_debounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(_debounceDelay, cancellationToken).ConfigureAwait(false);
            }

            await RefreshSnapshotAsync(allowAutoSync, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when coalescing events, logging out, or unloading.
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Unhandled error during debounced progression refresh.", exception);
        }
    }

    private async Task UploadCaptureAsync(
        RawCharacterCapture capture,
        bool isManual,
        CancellationToken cancellationToken)
    {
        bool acquired = false;
        try
        {
            await _operationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            if (!isManual && !IsAutoSyncAllowedNow(capture.CharacterHash))
            {
                return;
            }

            CharacterSyncSnapshot payloadSnapshot;
            Dictionary<string, string> digestsToMerge;

            if (isManual)
            {
                payloadSnapshot = SnapshotBuilder.BuildFullSnapshot(capture);
                digestsToMerge = ComputeLoadedCategoryDigests(capture);
            }
            else
            {
                IReadOnlyDictionary<string, string>? previousDigests = _settingsStore.GetLastSyncedDigests(capture.CharacterHash);
                payloadSnapshot = SnapshotBuilder.BuildDeltaSnapshot(capture, previousDigests, out digestsToMerge);
                if (payloadSnapshot.Categories.Count == 0)
                {
                    return;
                }
            }

            string serverUrl = EffectiveServerUrl;
            string syncToken = _settingsStore.SyncToken;

            if (!TryGetOrCreateSyncClient(serverUrl, out TrackerSyncClient? client, out string? errorMessage))
            {
                if (isManual)
                {
                    UpdateSyncView(current => current with { StatusMessage = errorMessage ?? "Invalid server configuration." });
                }

                return;
            }

            UpdateSyncView(current => current with { IsBusy = true, StatusMessage = "Syncing progression..." });

            string linkedCharacterName;
            lock (_stateLock)
            {
                linkedCharacterName = _linkedCharacterName;
            }

            SyncSnapshotResult result = await client!
                .SyncSnapshotAsync(syncToken, payloadSnapshot, cancellationToken, linkedCharacterName)
                .ConfigureAwait(false);

            if (result.IsSuccess)
            {
                if (digestsToMerge.Count > 0)
                {
                    _settingsStore.MergeSyncedDigests(capture.CharacterHash, digestsToMerge);
                }

                _logInformation?.Invoke(
                    $"Synced {payloadSnapshot.Categories.Count} category(s) for character prefix {CharacterIdentity.GetShortPrefix(capture.CharacterHash)}.");

                DateTimeOffset now = DateTimeOffset.UtcNow;
                lock (_stateLock)
                {
                    _isAutoSyncPaused = false;
                    _linkedCharacterKnown = true;
                    _linkedCharacterHashes.Add(capture.CharacterHash);
                    _linkedCharacterName = (capture.CharacterName ?? string.Empty).Trim();
                    _linkedHomeWorld = (capture.HomeWorld ?? string.Empty).Trim();
                    _syncView = _syncView with
                    {
                        CharacterHash = string.IsNullOrEmpty(_syncView.CharacterHash) ? capture.CharacterHash : _syncView.CharacterHash,
                        IsBusy = false,
                        IsAutoSyncPaused = false,
                        VerifiedProfileText = _verifiedProfileText,
                        LastSyncedAt = now,
                        CooldownEndsAt = isManual ? now.Add(_manualSyncCooldown) : _syncView.CooldownEndsAt,
                        StatusMessage = result.Message,
                    };
                }

                return;
            }

            bool isPaused;
            lock (_stateLock)
            {
                if (result.ShouldPauseAutoSync)
                {
                    _isAutoSyncPaused = true;
                }

                isPaused = _isAutoSyncPaused;
            }

            UpdateSyncView(current => current with
            {
                IsBusy = false,
                IsAutoSyncPaused = isPaused,
                CooldownEndsAt = isManual ? DateTimeOffset.UtcNow.Add(_manualSyncCooldown) : current.CooldownEndsAt,
                StatusMessage = result.Message,
            });
        }
        catch (OperationCanceledException)
        {
            UpdateSyncView(current => current with { IsBusy = false });
        }
        catch (Exception exception)
        {
            _logError?.Invoke("Failed to upload progression snapshot.", exception);
            UpdateSyncView(current => current with
            {
                IsBusy = false,
                StatusMessage = "Unexpected error while syncing progression.",
            });
        }
        finally
        {
            if (acquired)
            {
                ReleaseOperationSemaphore();
            }
        }
    }

    private static int OwnedCount(CharacterSyncSnapshot snapshot, string categoryKey) =>
        snapshot.Categories.TryGetValue(categoryKey, out CategoryProgressPayload? payload) ? payload.Unlocked?.Length ?? 0 : 0;

    private void PublishSnapshot(CharacterSyncSnapshot fullSnapshot)
    {
        Volatile.Write(ref _latestSnapshot, fullSnapshot);

        int dutiesUnlocked = 0;
        int dutiesCompleted = 0;
        if (fullSnapshot.Categories.TryGetValue(ProgressionCategories.Duties, out CategoryProgressPayload? dutiesPayload))
        {
            dutiesUnlocked = dutiesPayload.Unlocked?.Length ?? 0;
            dutiesCompleted = dutiesPayload.Completed?.Length ?? 0;
        }

        int questsCompleted = fullSnapshot.Categories.TryGetValue(ProgressionCategories.Quests, out CategoryProgressPayload? questsPayload)
            ? questsPayload.Completed?.Length ?? 0
            : 0;

        Volatile.Write(ref _snapshotView, new CoordinatorSnapshotView
        {
            IsReady = true,
            CharacterHash = fullSnapshot.CharacterHash,
            CharacterHashPrefix = CharacterIdentity.GetShortPrefix(fullSnapshot.CharacterHash),
            CharacterName = fullSnapshot.CharacterName,
            HomeWorld = fullSnapshot.HomeWorld,
            DutiesUnlockedCount = dutiesUnlocked,
            DutiesCompletedCount = dutiesCompleted,
            QuestsCompletedCount = questsCompleted,
            OwnedCounts = ProgressionCategories.Collectibles.Concat(ProgressionCategories.Logs).ToDictionary(c => c.Key, c => OwnedCount(fullSnapshot, c.Key)),
            LoadedCategoryCount = fullSnapshot.Categories.Count,
            LastRefreshedAt = DateTimeOffset.UtcNow,
        });
        SwitchSyncView(fullSnapshot.CharacterHash);
        UpdateCharacterMismatchMessageForCurrentCharacter();
    }

    private void SwitchSyncView(string characterHash)
    {
        lock (_stateLock)
        {
            _activeCharacterHash = characterHash;
            if (!string.IsNullOrEmpty(_syncView.CharacterHash)
                && _syncView.CharacterHash != characterHash)
            {
                _syncViews[_syncView.CharacterHash] = _syncView;
            }

            CoordinatorSyncView next = new();
            if (_syncView.CharacterHash == characterHash)
            {
                next = _syncView;
            }
            else if (_syncViews.TryGetValue(characterHash, out CoordinatorSyncView? stored))
            {
                next = stored;
            }

            _syncView = WithCharacterState(next, characterHash);
        }
    }

    private CoordinatorSyncView WithCharacterState(CoordinatorSyncView view, string characterHash)
    {
        CoordinatorSnapshotView snapshot = Volatile.Read(ref _snapshotView);
        bool linked = snapshot.IsReady
            && snapshot.CharacterHash == characterHash
            && IsLinkedCharacterLocked(characterHash, snapshot.CharacterName, snapshot.HomeWorld);
        return view with
        {
            CharacterHash = characterHash,
            IsAutoSyncPaused = _isAutoSyncPaused,
            VerifiedProfileText = linked ? _verifiedProfileText : string.Empty,
            LastSyncedAt = linked ? view.LastSyncedAt : null,
        };
    }

    private void UpdateCharacterMismatchMessageForCurrentCharacter()
    {
        lock (_stateLock)
        {
            if (!_linkedCharacterKnown)
            {
                return;
            }

            CoordinatorSnapshotView snapshot = Volatile.Read(ref _snapshotView);
            if (!snapshot.IsReady)
            {
                return;
            }

            bool linked = IsLinkedCharacterLocked(
                snapshot.CharacterHash, snapshot.CharacterName, snapshot.HomeWorld);
            if (linked)
            {
                if (IsCharacterMismatchMessage(_syncView.StatusMessage))
                {
                    _syncView = _syncView with { StatusMessage = string.Empty };
                }

                return;
            }

            if (!IsCharacterMismatchMessage(_syncView.StatusMessage))
            {
                _syncView = _syncView with
                {
                    StatusMessage = TrackerSyncClient.CharacterMismatchMessage(
                        _linkedCharacterName, includePaused: false),
                };
            }
        }
    }

    private bool IsLinkedCharacterLocked(string characterHash, string characterName, string homeWorld)
    {
        if (!_linkedCharacterKnown)
        {
            return false;
        }

        if (_linkedCharacterHashes.Contains(characterHash))
        {
            return true;
        }

        return string.Equals(characterName?.Trim(), _linkedCharacterName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(homeWorld?.Trim(), _linkedHomeWorld, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCharacterMismatchMessage(string message) =>
        message.StartsWith("This website account tracks ", StringComparison.Ordinal);

    private bool IsAutoSyncAllowedNow(string characterHash)
    {
        lock (_stateLock)
        {
            if (_isAutoSyncPaused)
            {
                return false;
            }
        }

        return _settingsStore.IsAutoSyncEnabledForCharacter(characterHash);
    }

    private static Dictionary<string, string> ComputeLoadedCategoryDigests(RawCharacterCapture capture)
    {
        Dictionary<string, string> digests = new(StringComparer.Ordinal);
        foreach (CategoryReadResult category in capture.Categories)
        {
            if (!category.IsLoaded)
            {
                continue;
            }

            digests[category.CategoryKey] = SnapshotBuilder.ComputeCategoryDigest(capture.CharacterHash, category);
        }

        return digests;
    }

    private bool TryGetOrCreateSyncClient(
        string serverUrl,
        out TrackerSyncClient? client,
        out string? errorMessage)
    {
        client = null;
        if (!SyncUrlValidator.TryValidateBaseUrl(serverUrl, _allowLocalDebugHttp, out Uri? baseUri, out errorMessage))
        {
            return false;
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                errorMessage = "Plugin is unloading.";
                return false;
            }

            if (_clientLease is not null && _clientBaseUri is not null && _clientBaseUri.Equals(baseUri))
            {
                client = _clientLease.Client;
                return true;
            }

            _clientLease?.Dispose();
            _clientLease = _clientFactory(baseUri);
            _clientBaseUri = baseUri;
            client = _clientLease.Client;
            return true;
        }
    }

    private void CancelDebounceTimer()
    {
        lock (_stateLock)
        {
            _debounceCancellation?.Cancel();
            _debounceCancellation?.Dispose();
            _debounceCancellation = null;
        }
    }

    private CancellationTokenSource CreateLinkedTokenSource(CancellationToken cancellationToken)
    {
        return cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
    }

    private void ReleaseOperationSemaphore()
    {
        try
        {
            _operationSemaphore.Release();
        }
        catch (ObjectDisposedException)
        {
            // Expected if the coordinator was disposed while an operation was finishing.
        }
    }

    private void UpdateSyncView(Func<CoordinatorSyncView, CoordinatorSyncView> updater)
    {
        lock (_stateLock)
        {
            CoordinatorSyncView updated = updater(_syncView);
            if (string.IsNullOrEmpty(updated.CharacterHash))
            {
                string characterHash = _activeCharacterHash;
                if (string.IsNullOrEmpty(characterHash))
                {
                    CoordinatorSnapshotView snapshot = Volatile.Read(ref _snapshotView);
                    if (snapshot.IsReady)
                    {
                        characterHash = snapshot.CharacterHash;
                    }
                }

                if (!string.IsNullOrEmpty(characterHash))
                {
                    updated = updated with { CharacterHash = characterHash };
                }
            }

            _syncView = updated;
        }
    }
}
