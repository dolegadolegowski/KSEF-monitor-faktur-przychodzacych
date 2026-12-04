using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Granica automatycznej synchronizacji zamienia każdy błąd na bezpieczny komunikat i zachowuje ostatni poprawny wynik.")]
internal sealed class MyDrSynchronizationService : IDisposable
{
    private static readonly TimeSpan BusyRetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UnexpectedFailureRetryInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumTimerDue = TimeSpan.FromDays(30);
    private const int CacheCheckpointServiceRequests = 25;
    // Codzienna synchronizacja przelicza bieżący i trzy poprzednie miesiące.
    // Starsze miesiące pozostają w archiwum podsumowań, więc raporty mogą
    // pokazywać dłuższą historię bez ponownego, kosztownego odpytywania MyDR.
    public const int ComputedMonthsBack = 3;
    public const int ExtendedHistoryMonthsBack = 11;
    public const int ArchivedMonthsRetention = 24;
    private readonly AppStore _store;
    private readonly ApplicationLog _log;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private readonly object _configurationGate = new();
    private readonly object _stateGate = new();
    private readonly object _scheduleGate = new();
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource _configurationChanged = new();
    private CancellationTokenSource? _activeSyncCancellation;
    private MyDrCredentials? _credentials;
    private MyDrCredentials? _unsavedRotatedCredentials;
    // Zawartość pliku poświadczeń w chwili nieudanego zapisu odnowionego
    // tokena. Odłożony token zapisujemy tylko wtedy, gdy plik nadal ją zawiera.
    private MyDrCredentials? _unsavedRotationBase;
    private MyDrApiClient? _activeApiClient;
    // Ponowienia automatycznej próby w tym samym dniu po chwilowym błędzie
    // (brak sieci po wybudzeniu, 5xx, przekroczony czas). Bez nich nieudana
    // próba o 00:05 zostawiała brak danych aż do następnego dnia.
    private static readonly TimeSpan[] SameDayRetryDelays =
        [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(3)];
    private DateTimeOffset? _sameDayRetryAtUtc;
    private int _sameDayRetryCount;
    private DateOnly? _sameDayRetryDate;
    // Podmieniany wyłącznie pod _stateGate, gdy nieczytelny przy starcie plik
    // historii uda się odczytać przy kolejnej próbie synchronizacji.
    private MyDrState _state;
    private int _stateUnreadable;
    // Wymianę tokena ogranicza tylko jej własny limit czasu, więc przy zamykaniu
    // czekamy na nią dłużej niż ten limit. Razem z krótkim oczekiwaniem na
    // zakończenie synchronizacji to wciąż mniej niż 60 s pomocnika aktualizacji.
    private static readonly TimeSpan ShutdownOAuthExchangeWait = MyDrApiClient.OAuthExchangeTimeout + TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownSynchronizationWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnreadableStateRetryInterval = TimeSpan.FromMinutes(30);
    private Timer? _timer;
    private DateTimeOffset? _nextScheduledSyncUtc;
    private int _configurationVersion;
    private int _isConfigured;
    private int _isSynchronizing;
    private int _activeOperations;
    private long _timerGeneration;
    private int _disposed;
    private int _disposeSetupCompleted;
    private int _primitivesDisposed;

    public MyDrSynchronizationService(AppStore store)
    {
        _shutdownToken = _shutdown.Token;
        _store = store;
        _log = store.Log;
        _credentials = store.LoadMyDrCredentials();
        Volatile.Write(ref _isConfigured, _credentials is { IsConfigured: true } ? 1 : 0);
        _state = store.LoadMyDrState(out var stateUnreadable);
        if (stateUnreadable)
        {
            // Pusty stan zastępczy nie może zostać przypięty do konta ani
            // zapisany: nadpisałby całą historię obrotu i jej kopię .bak.
            Volatile.Write(ref _stateUnreadable, 1);
            _state.LastError = "Nie udało się odczytać historii MyDR. Dane nie zostały usunięte; aplikacja ponowi odczyt przy następnym odświeżeniu.";
            _log.Warning("MyDR", "Plik historii MyDR istnieje, ale nie został odczytany. Wstrzymano zapis stanu MyDR.");
            return;
        }

        var connectionId = _credentials is { IsConfigured: true }
            ? _credentials.ConnectionId
            : Guid.Empty;
        // Plik poświadczeń istnieje, ale chwilowo nie dał się odczytać (blokada
        // antywirusa, błąd DPAPI). Nie wolno wtedy kasować historii MyDR, jakby
        // użytkownik usunął konfigurację — wystarczy pominąć tę sesję.
        var credentialsUnreadable = _credentials is null && store.HasStoredMyDrCredentials();
        if (credentialsUnreadable)
        {
            _state.LastError = "Nie udało się odczytać zapisanych danych MyDR. Uruchom aplikację ponownie; dane nie zostały usunięte.";
            _log.Warning("MyDR", "Plik danych dostępowych MyDR istnieje, ale nie został odczytany. Pozostawiono historię bez zmian.");
            return;
        }
        var connectionChanged = _state.BindToConnection(connectionId);
        var schemaUpgraded = _state.UpgradeDoctorTurnoverSchema();
        // Brak poświadczeń zawsze czyści też historyczny .bak. W wersji 0.6
        // pusty plik główny mógł nadal mieć kopię danych poprzedniego konta.
        var recoveryCopiesMustBeScrubbed = connectionId == Guid.Empty;
        if (connectionChanged || schemaUpgraded || recoveryCopiesMustBeScrubbed)
        {
            try
            {
                if (connectionChanged || recoveryCopiesMustBeScrubbed) _store.ReplaceMyDrState(_state);
                else _store.SaveMyDrState(_state);
            }
            catch (Exception exception)
            {
                _state.LastError = UserFacingErrors.ForMyDrSynchronization(exception);
                _log.Error("MyDR", "Nie udało się przygotować lokalnego stanu MyDR. Monitor KSeF będzie działał dalej.", exception);
            }
        }
    }

    public bool IsSynchronizing => Volatile.Read(ref _isSynchronizing) != 0;

    public bool IsConfigured => Volatile.Read(ref _isConfigured) != 0;

    public event EventHandler<AppStatusMessage>? StatusChanged;
    public event EventHandler? StateChanged;

    public void Start()
    {
        if (IsDisposed) return;
        if (!IsConfigured)
        {
            CancelScheduledSync();
            return;
        }

        ScheduleNextAutomaticCheck();
    }

    public MyDrMonthSummary? GetMonthSummary(int year, int month)
    {
        var key = MyDrMonthKey.Create(year, month);
        lock (_stateGate)
            return _state.Months.TryGetValue(key, out var summary) ? summary.Snapshot() : null;
    }

    public MyDrSyncStatus GetStatusSnapshot()
    {
        bool configured;
        lock (_configurationGate) configured = _credentials is { IsConfigured: true };

        DateTimeOffset? next;
        lock (_scheduleGate) next = _nextScheduledSyncUtc;

        lock (_stateGate)
            return new MyDrSyncStatus(
                configured,
                IsSynchronizing,
                _state.LastCheckLocalDate,
                _state.LastAttemptUtc,
                _state.LastSuccessfulSyncUtc,
                next,
                _state.LastError);
    }

    // Identyfikator połączenia, do którego należy bieżąca historia MyDR
    // (Guid.Empty, gdy historii nie ma). Okno ustawień używa go, gdy plik
    // poświadczeń nie daje się odczytać: nowy identyfikator skasowałby historię.
    // knownClientId = Client ID wczytany wcześniej w tej sesji (null, gdy
    // nieznany). false = nie da się tego ustalić, bo historia jest nieczytelna.
    public bool TryGetHistoryConnectionId(out Guid connectionId, out string? knownClientId)
    {
        lock (_configurationGate)
        {
            if (_credentials is { IsConfigured: true } current)
            {
                connectionId = current.ConnectionId;
                knownClientId = current.ClientId;
                return true;
            }

            knownClientId = null;
            lock (_stateGate)
            {
                var stateReadable = Volatile.Read(ref _stateUnreadable) == 0;
                connectionId = stateReadable ? _state.ConnectionId : Guid.Empty;
                return stateReadable;
            }
        }
    }

    public bool TryApplyConfigurationChange(
        Func<bool> persistChange,
        bool restartScheduler,
        out bool changed)
    {
        ArgumentNullException.ThrowIfNull(persistChange);
        changed = false;

        var entered = false;
        lock (_lifecycleGate)
        {
            if (IsDisposed) return false;
            entered = _syncGate.Wait(0);
            if (entered) _activeOperations++;
        }

        if (!entered) return false;

        CancelTimerWithoutNotification();
        var completed = false;
        try
        {
            changed = persistChange();
            if (changed) ReloadConfigurationFromStore();
            completed = true;
            return true;
        }
        finally
        {
            lock (_lifecycleGate) _syncGate.Release();
            CompleteOperation();
            RaiseStateChanged();
            if (!IsDisposed && (restartScheduler || !completed)) Start();
        }
    }

    private void ReloadConfigurationFromStore()
    {
        var loaded = _store.LoadMyDrCredentials();
        if (loaded is null && _store.HasStoredMyDrCredentials())
        {
            _log.Warning("MyDR", "Nie odczytano zapisanych danych MyDR po zmianie ustawień. Zachowano bieżącą konfigurację.");
            return;
        }
        CancellationTokenSource? obsoleteConfiguration = null;
        lock (_configurationGate)
        {
            loaded = ReconcileUnsavedRotatedCredentials(loaded);
            if (!CredentialsEqual(_credentials, loaded))
            {
                _credentials = loaded;
                Volatile.Write(ref _isConfigured, loaded is { IsConfigured: true } ? 1 : 0);
                Interlocked.Increment(ref _configurationVersion);
                obsoleteConfiguration = _configurationChanged;
                _configurationChanged = new CancellationTokenSource();

                var connectionId = loaded is { IsConfigured: true } ? loaded.ConnectionId : Guid.Empty;
                lock (_stateGate)
                {
                    // Historii, której nie udało się odczytać, nie wolno podmieniać.
                    // Powiązanie z kontem nastąpi po jej poprawnym odczycie.
                    if (Volatile.Read(ref _stateUnreadable) == 0 && _state.BindToConnection(connectionId))
                        _store.ReplaceMyDrState(_state);
                }
            }
        }

        obsoleteConfiguration?.Cancel();
        obsoleteConfiguration?.Dispose();
    }

    // Wywoływane pod _configurationGate, gdy odnowiony token mógł jeszcze
    // czekać na zapis, a plik poświadczeń został zmieniony w ustawieniach.
    // Jeśli użytkownik nie wpisał nowego Refresh Tokena dla tego samego konta,
    // przenosimy do nowych danych ważny token z pamięci (token z pliku MyDR już
    // unieważnił). W każdym innym przypadku wygrywają dane zapisane przez użytkownika.
    private MyDrCredentials? ReconcileUnsavedRotatedCredentials(MyDrCredentials? loaded)
    {
        if (_unsavedRotatedCredentials is not { } pending || _unsavedRotationBase is not { } rotationBase)
            return loaded;
        if (loaded is not null && AppStore.MyDrCredentialsMatch(loaded, rotationBase))
            return pending.Snapshot();

        _unsavedRotatedCredentials = null;
        _unsavedRotationBase = null;
        if (loaded is not { IsConfigured: true } ||
            AppStore.MyDrCredentialsMatch(loaded, pending) ||
            loaded.ConnectionId != rotationBase.ConnectionId ||
            !string.Equals(loaded.ClientId, rotationBase.ClientId, StringComparison.Ordinal) ||
            !string.Equals(loaded.RefreshToken, rotationBase.RefreshToken, StringComparison.Ordinal))
        {
            if (loaded is not null && !AppStore.MyDrCredentialsMatch(loaded, pending))
                _log.Info("MyDR", "Pominięto niezapisany odnowiony Refresh Token, ponieważ zapisano nowe dane dostępowe.");
            return loaded;
        }

        var merged = new MyDrCredentials
        {
            ConnectionId = loaded.ConnectionId,
            ClientId = loaded.ClientId,
            ClientSecret = loaded.ClientSecret,
            RefreshToken = pending.RefreshToken
        };
        try
        {
            if (!_store.TryReplaceMyDrCredentials(loaded, merged)) return loaded;
            _log.Info("MyDR", "Zapisano odnowiony Refresh Token razem z nowymi ustawieniami MyDR.");
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _unsavedRotatedCredentials = merged.Snapshot();
            _unsavedRotationBase = loaded.Snapshot();
            _log.Error("MyDR", "Nie zapisano odnowionego Refresh Tokena na dysku. Zapis zostanie ponowiony.", exception);
        }
        return merged;
    }

    public Task RefreshNowAsync(CancellationToken cancellationToken = default) =>
        SynchronizeAsync(manual: true, includeHistory: false, cancellationToken);

    // Jednorazowe uzupełnienie historii dla raportów. Korzysta z cache wizyt,
    // więc ponownie pobiera tylko te wizyty, których jeszcze nie przeliczono.
    public Task RefreshHistoryAsync(CancellationToken cancellationToken = default) =>
        SynchronizeAsync(manual: true, includeHistory: true, cancellationToken);

    public IReadOnlyList<MyDrMonthSummary> GetAllMonthSummaries()
    {
        lock (_stateGate)
            return _state.Months.Values
                .OrderBy(summary => summary.Year)
                .ThenBy(summary => summary.Month)
                .Select(summary => summary.Snapshot())
                .ToList();
    }

    public Task CancelCurrentSynchronizationAsync()
    {
        lock (_lifecycleGate) return _activeSyncCancellation?.CancelAsync() ?? Task.CompletedTask;
    }

    private async void TimerElapsed(object? state)
    {
        if (state is not long generation || !TryConsumeTimer(generation)) return;
        try
        {
            bool sameDayRetry;
            lock (_scheduleGate)
                sameDayRetry = _sameDayRetryAtUtc is { } retryAt && retryAt <= DateTimeOffset.UtcNow.AddMinutes(1);
            await SynchronizeAsync(manual: false, includeHistory: false, _shutdownToken, sameDayRetry).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            // Zamykanie aplikacji.
        }
        catch (Exception exception)
        {
            _log.Error("MyDR", "Nieoczekiwany błąd automatycznej synchronizacji MyDR.", exception);
            SetStatus("Nie udało się odświeżyć MyDR. Aplikacja spróbuje ponownie później.", StatusSeverity.Error);
            if (!IsDisposed) Schedule(UnexpectedFailureRetryInterval);
        }
    }

    private async Task SynchronizeAsync(bool manual, bool includeHistory, CancellationToken cancellationToken, bool sameDayRetry = false)
    {
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var operationToken = operationCancellation.Token;
        bool entered;
        lock (_lifecycleGate)
        {
            operationToken.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            entered = _syncGate.Wait(0, operationToken);
            if (entered)
            {
                _activeOperations++;
                Volatile.Write(ref _isSynchronizing, 1);
            }
        }

        if (!entered)
        {
            if (manual)
            {
                SetStatus("Odświeżanie MyDR już trwa.");
                throw new InvalidOperationException("Odświeżanie MyDR już trwa.");
            }
            if (IsSynchronizing) Schedule(BusyRetryInterval);
            return;
        }

        CancelTimerWithoutNotification();
        RaiseStateChanged();
        var configurationVersionAtStart = -1;
        var configurationToken = CancellationToken.None;
        CancellationTokenSource? linkedConfiguration = null;
        Dictionary<long, MyDrCachedVisit>? partialVisitCache = null;
        var checkpointedVisitCount = 0;
        var finalSnapshotCommitted = false;
        try
        {
            MyDrCredentials credentials;
            lock (_configurationGate)
            {
                if (_credentials is not { IsConfigured: true })
                    throw new InvalidOperationException("Brakuje kompletnych danych dostępowych MyDR.");
                configurationVersionAtStart = _configurationVersion;
                configurationToken = _configurationChanged.Token;
                credentials = _credentials.Snapshot();
            }

            if (!TryRecoverUnreadableState(configurationVersionAtStart))
            {
                const string storageMessage = "Nie udało się odczytać zapisanej historii MyDR. Dane nie zostały usunięte; odświeżanie zostanie wznowione po poprawnym odczycie.";
                SetStatus(storageMessage, StatusSeverity.Error);
                if (manual) throw new InvalidOperationException(storageMessage);
                return;
            }

            linkedConfiguration = CancellationTokenSource.CreateLinkedTokenSource(operationToken, configurationToken);
            lock (_lifecycleGate) _activeSyncCancellation = linkedConfiguration;
            var syncToken = linkedConfiguration.Token;
            var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
            var alreadyChecked = WithCurrentState(configurationVersionAtStart, () =>
                _state.LastCheckLocalDate == today, syncToken);
            if (!manual && alreadyChecked && !sameDayRetry)
            {
                _log.Info("MyDR", "Dzisiejsze automatyczne sprawdzenie zostało już wykonane.");
                return;
            }

            WithCurrentState(configurationVersionAtStart, () =>
            {
                _state.LastCheckLocalDate = today;
                _state.LastAttemptUtc = DateTimeOffset.UtcNow;
                _state.LastError = string.Empty;
                _store.SaveMyDrState(_state);
            }, syncToken);

            var apiRetryAt = WithCurrentState(configurationVersionAtStart, () =>
            {
                var now = DateTimeOffset.UtcNow;
                if (_state.ApiBlockedUntilUtc is not { } blockedUntil) return (DateTimeOffset?)null;
                if (blockedUntil > now) return blockedUntil;
                _state.ApiBlockedUntilUtc = null;
                _store.SaveMyDrState(_state);
                return null;
            }, syncToken);
            if (apiRetryAt is { } retryAt)
            {
                var message = $"MyDR poprosił o przerwę w wysyłaniu zapytań. Spróbuj ponownie po {retryAt.ToLocalTime():HH:mm}.";
                TryRecordError(configurationVersionAtStart, message);
                SetStatus(message, StatusSeverity.Error);
                if (manual)
                    throw new MyDrApiException(
                        message,
                        HttpStatusCode.TooManyRequests,
                        retryAfter: retryAt - DateTimeOffset.UtcNow);
                return;
            }

            _log.Info("MyDR", manual
                ? "Rozpoczęto wymuszone odświeżanie obrotu MyDR."
                : "Rozpoczęto dzienne odświeżanie obrotu MyDR.");
            SetStatus("Pobieranie miesięcznego obrotu z MyDR…");

            using var client = new MyDrApiClient(
                credentials,
                rotatedRefreshTokenHandler: token => credentials = PersistRotatedRefreshToken(
                    configurationVersionAtStart,
                    credentials,
                    token,
                    syncToken));
            lock (_lifecycleGate) _activeApiClient = client;
            await client.AuthenticateAsync(syncToken).ConfigureAwait(false);

            var currentMonth = new DateOnly(today.Year, today.Month, 1);
            var monthsBack = includeHistory ? ExtendedHistoryMonthsBack : ComputedMonthsBack;
            var firstVisibleMonth = currentMonth.AddMonths(-monthsBack);
            var lastVisibleDate = currentMonth.AddMonths(1).AddDays(-1);
            var allVisits = new Dictionary<long, MyDrVisit>();
            SetStatus($"Pobieranie obrotu MyDR: {firstVisibleMonth:MM.yyyy}–{lastVisibleDate:MM.yyyy}…");
            // Wykonane wizyty nie mogą mieć daty z przyszłości. Pomijamy więc
            // przyszłe rezerwacje bieżącego miesiąca: mniej stron i mniej zmian
            // listy w trakcie stronicowania.
            var listTo = today < lastVisibleDate ? today : lastVisibleDate;
            var visits = await client.GetPrivateVisitsAsync(firstVisibleMonth, listTo, syncToken)
                .ConfigureAwait(false);
            foreach (var visit in visits)
                if (!allVisits.TryAdd(visit.Id, visit))
                    throw new MyDrApiException("MyDR zwrócił tę samą wizytę więcej niż jeden raz.");

            var oldCache = WithCurrentState(configurationVersionAtStart, () =>
                _state.Visits.ToDictionary(pair => pair.Key, pair => pair.Value.Snapshot()), syncToken);
            var newCache = new Dictionary<long, MyDrCachedVisit>();
            partialVisitCache = newCache;
            var performedVisits = allVisits.Values
                .Where(visit => visit.IsPerformed)
                .Select(visit => (Visit: visit, Date: visit.GetDate()))
                .Where(item => item.Date >= firstVisibleMonth && item.Date <= lastVisibleDate)
                .OrderBy(item => item.Date)
                .ThenBy(item => item.Visit.Id)
                .ToList();
            if (performedVisits.Any(item => item.Visit.DoctorId is null or <= 0))
                throw new MyDrApiException("MyDR zwrócił wykonaną wizytę bez przypisanej osoby realizującej.");
            var serviceRequestCount = 0;
            var serviceCacheHitCount = 0;
            var lastCheckpointRequestCount = 0;

            for (var index = 0; index < performedVisits.Count; index++)
            {
                syncToken.ThrowIfCancellationRequested();
                var item = performedVisits[index];
                var state = item.Visit.State?.Trim() ?? string.Empty;
                MyDrCachedVisit cached;
                oldCache.TryGetValue(item.Visit.Id, out var existing);
                // Ręczne odświeżenie przelicza kontrolnie tylko zwykły zakres.
                // Uzupełnianie historii ma ograniczyć liczbę zapytań, dlatego
                // korzysta z cache również dla ostatnich miesięcy.
                if (MyDrVisitCachePolicy.CanReuse(item.Visit, item.Date, existing, forceRefresh: manual && !includeHistory))
                {
                    cached = existing!.Snapshot();
                    serviceCacheHitCount++;
                }
                else
                {
                    SetStatus($"Obliczanie obrotu MyDR: {index + 1}/{performedVisits.Count}…");
                    var services = await client.GetVisitServicesAsync(item.Visit.Id, syncToken).ConfigureAwait(false);
                    serviceRequestCount++;
                    decimal gross = 0;
                    checked
                    {
                        foreach (var service in services) gross += MyDrApiClient.GetServiceGrossValue(service);
                    }

                    cached = new MyDrCachedVisit
                    {
                        VisitId = item.Visit.Id,
                        VisitDate = item.Date,
                        State = state,
                        LatestModification = item.Visit.LatestModification,
                        GrossAmount = gross,
                        ServiceCount = services.Count
                    };
                }

                newCache[item.Visit.Id] = cached;
                if (serviceRequestCount - lastCheckpointRequestCount >= CacheCheckpointServiceRequests)
                {
                    SaveVisitCacheCheckpoint(configurationVersionAtStart, newCache, syncToken);
                    lastCheckpointRequestCount = serviceRequestCount;
                    checkpointedVisitCount = newCache.Count;
                }
            }

            var completedAtUtc = DateTimeOffset.UtcNow;
            var summaries = new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal);
            var turnoverSources = performedVisits.Select(item => new MyDrPerformedVisitTurnover(
                    item.Visit,
                    item.Date,
                    newCache[item.Visit.Id]))
                .ToList();
            for (var offset = 0; offset <= monthsBack; offset++)
            {
                var month = firstVisibleMonth.AddMonths(offset);
                summaries[MyDrMonthKey.Create(month.Year, month.Month)] =
                    MyDrMonthSummaryCalculator.Calculate(
                        month.Year,
                        month.Month,
                        completedAtUtc,
                        turnoverSources);
            }

            WithCurrentState(configurationVersionAtStart, () =>
            {
                var candidate = _state.Snapshot();
                var retentionStart = currentMonth.AddMonths(-(ArchivedMonthsRetention - 1));
                candidate.Visits = MergeVisitCache(candidate.Visits, newCache, firstVisibleMonth, retentionStart);
                candidate.Months = MyDrMonthArchive.Merge(candidate.Months, summaries, firstVisibleMonth,
                    retentionStart);
                candidate.LastSuccessfulSyncUtc = completedAtUtc;
                candidate.ApiBlockedUntilUtc = null;
                candidate.LastError = string.Empty;
                _store.SaveMyDrState(candidate);

                // Stan widoczny dla UI zmieniamy dopiero po trwałym zapisie
                // kompletnej migawki. Błąd dysku zachowuje poprzednie kwoty.
                _state.Visits = candidate.Visits;
                _state.Months = candidate.Months;
                _state.LastSuccessfulSyncUtc = candidate.LastSuccessfulSyncUtc;
                _state.ApiBlockedUntilUtc = candidate.ApiBlockedUntilUtc;
                _state.LastError = candidate.LastError;
            }, syncToken);
            finalSnapshotCommitted = true;

            ClearSameDayRetry();
            _log.Info("MyDR", $"Zakończono odświeżanie obrotu. Wizyty: {newCache.Count}; miesiące: {summaries.Count}; zapytania o usługi: {serviceRequestCount}; trafienia cache: {serviceCacheHitCount}.");
            SetStatus($"Obrót MyDR odświeżono o {DateTime.Now:HH:mm}.");
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                                               linkedConfiguration?.IsCancellationRequested == true)
        {
            _log.Info("MyDR", "Odświeżanie MyDR zostało zatrzymane.");
            SetStatus("Odświeżanie MyDR zostało przerwane. Ostatnie poprawne kwoty pozostają bez zmian.");
            if (manual && !_shutdownToken.IsCancellationRequested) throw;
        }
        catch (OperationCanceledException) when (
            configurationToken.IsCancellationRequested || ConfigurationHasChanged(configurationVersionAtStart))
        {
            _log.Info("MyDR", "Odświeżanie MyDR przerwano z powodu zmiany danych dostępowych.");
        }
        catch (Exception exception)
        {
            var message = UserFacingErrors.ForMyDrSynchronization(exception);
            _log.Error("MyDR", "Nie udało się odświeżyć miesięcznego obrotu.", exception);
            if (exception is MyDrApiException apiException &&
                (apiException.StatusCode == HttpStatusCode.TooManyRequests ||
                 apiException.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero))
                RecordApiBlock(configurationVersionAtStart, apiException.RetryAfter);
            TryRecordError(configurationVersionAtStart, message);
            SetStatus(message, StatusSeverity.Error);
            if (manual) throw;
            PlanSameDayRetry(exception);
        }
        finally
        {
            lock (_lifecycleGate) _activeSyncCancellation = null;
            if (!finalSnapshotCommitted && partialVisitCache is { Count: > 0 } partial &&
                partial.Count > checkpointedVisitCount)
                TrySaveVisitCacheCheckpoint(configurationVersionAtStart, partial);
            linkedConfiguration?.Dispose();
            // Przed zwolnieniem blokady: zapis w oknie ustawień nie może się
            // wcisnąć między niego a ponowienie zapisu odnowionego tokena.
            TryPersistUnsavedRotatedCredentials();
            lock (_lifecycleGate)
            {
                _activeApiClient = null;
                Volatile.Write(ref _isSynchronizing, 0);
                _syncGate.Release();
            }

            CompleteOperation();
            RaiseStateChanged();
            if (!IsDisposed) Start();
        }
    }

    // Przeliczony zakres jest autorytatywny (wizyty usunięte lub już
    // niewykonane znikają), ale starsze wpisy zostają: codzienna synchronizacja
    // nie może kasować cache, z którego korzysta uzupełnianie historii.
    // Wpisy starsze niż archiwum podsumowań są usuwane.
    internal static Dictionary<long, MyDrCachedVisit> MergeVisitCache(
        IReadOnlyDictionary<long, MyDrCachedVisit> existing,
        IReadOnlyDictionary<long, MyDrCachedVisit> computed,
        DateOnly computedFrom,
        DateOnly retentionStart)
    {
        var merged = existing
            .Where(pair => pair.Value.VisitDate < computedFrom && pair.Value.VisitDate >= retentionStart)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var pair in computed) merged[pair.Key] = pair.Value;
        return merged;
    }

    // Ponawia odczyt historii MyDR, która przy starcie była nieczytelna
    // (np. zablokowana przez antywirusa lub kopię zapasową). Dopiero po udanym
    // odczycie stan może zostać przypięty do konta i zapisany.
    private bool TryRecoverUnreadableState(int configurationVersion)
    {
        if (Volatile.Read(ref _stateUnreadable) == 0) return true;
        var reloaded = _store.LoadMyDrState(out var unreadable);
        if (unreadable)
        {
            // Bez tego harmonogram uznałby dzień za niesprawdzony i ponawiał
            // próbę natychmiast w pętli. Kolejny odczyt za pół godziny.
            var now = DateTimeOffset.UtcNow;
            var today = MyDrDailySchedule.GetWarsawDate(now);
            lock (_stateGate) _state.LastCheckLocalDate = today;
            lock (_scheduleGate)
            {
                _sameDayRetryAtUtc = now + UnreadableStateRetryInterval;
                _sameDayRetryDate = today;
            }
            return false;
        }

        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion)
                throw new OperationCanceledException("Dane dostępowe MyDR zmieniły się podczas synchronizacji.");
            var connectionId = _credentials is { IsConfigured: true } current ? current.ConnectionId : Guid.Empty;
            lock (_stateGate)
            {
                var connectionChanged = reloaded.BindToConnection(connectionId);
                var schemaUpgraded = reloaded.UpgradeDoctorTurnoverSchema();
                if (connectionChanged) _store.ReplaceMyDrState(reloaded);
                else if (schemaUpgraded) _store.SaveMyDrState(reloaded);
                _state = reloaded;
                Volatile.Write(ref _stateUnreadable, 0);
            }
        }
        _log.Info("MyDR", "Ponownie odczytano zapisaną historię MyDR.");
        return true;
    }

    private MyDrCredentials PersistRotatedRefreshToken(
        int configurationVersion,
        MyDrCredentials credentials,
        string? rotatedRefreshToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rotatedRefreshToken) ||
            string.Equals(credentials.RefreshToken, rotatedRefreshToken, StringComparison.Ordinal))
            return credentials;

        // Bez sprawdzania anulowania: MyDR już unieważnił poprzedni token, więc
        // nowy musi zostać zapisany także podczas zamykania aplikacji (np. przed
        // instalacją aktualizacji). Zmianę konta wykrywa wersja konfiguracji.
        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion ||
                _credentials is null ||
                _credentials.ConnectionId != credentials.ConnectionId)
                throw new OperationCanceledException("Dane dostępowe MyDR zmieniły się podczas synchronizacji.", cancellationToken);

            var updated = new MyDrCredentials
            {
                ConnectionId = credentials.ConnectionId,
                ClientId = credentials.ClientId,
                ClientSecret = credentials.ClientSecret,
                RefreshToken = rotatedRefreshToken
            };
            bool replaced;
            try
            {
                replaced = _store.TryReplaceMyDrCredentials(credentials.ConnectionId, updated);
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // MyDR unieważnił już poprzedni Refresh Token. Zachowujemy nowy
                // w pamięci, aby nie stracić dostępu, i ponawiamy zapis później.
                // Przy kolejnej rotacji plik nadal zawiera dane sprzed pierwszej
                // nieudanej próby, więc punkt odniesienia pozostaje bez zmian.
                if (_unsavedRotatedCredentials is null || _unsavedRotationBase is null)
                    _unsavedRotationBase = credentials.Snapshot();
                _credentials = updated.Snapshot();
                _unsavedRotatedCredentials = updated.Snapshot();
                _log.Error("MyDR", "Nie zapisano odnowionego Refresh Tokena na dysku. Zapis zostanie ponowiony.", exception);
                return updated;
            }
            if (!replaced)
            {
                _log.Info("MyDR", "Pominięto zapis odnowionego Refresh Tokena, ponieważ ustawienia zostały zmienione.");
                ReloadConfigurationFromStore();
                throw new OperationCanceledException("Dane dostępowe MyDR zmieniły się podczas synchronizacji.", cancellationToken);
            }
            _credentials = updated.Snapshot();
            _unsavedRotatedCredentials = null;
            _unsavedRotationBase = null;
            _log.Info("MyDR", "Bezpiecznie zapisano odnowiony Refresh Token.");
            return updated;
        }
    }

    private void TryPersistUnsavedRotatedCredentials()
    {
        lock (_configurationGate)
        {
            if (_unsavedRotatedCredentials is not { } pending) return;
            try
            {
                // Porównanie z całą zawartością pliku sprzed rotacji: jeśli
                // użytkownik zapisał w międzyczasie nowe dane, wygrywają one.
                if (_unsavedRotationBase is { } rotationBase && _store.TryReplaceMyDrCredentials(rotationBase, pending))
                    _log.Info("MyDR", "Zapisano wcześniej niezapisany Refresh Token.");
                else
                    _log.Info("MyDR", "Pominięto zapis odłożonego Refresh Tokena, ponieważ dane dostępowe zostały zmienione.");
                _unsavedRotatedCredentials = null;
                _unsavedRotationBase = null;
            }
            catch (Exception exception)
            {
                _log.Error("MyDR", "Ponowny zapis odnowionego Refresh Tokena nie powiódł się.", exception);
            }
        }
    }

    private T WithCurrentState<T>(int configurationVersion, Func<T> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_configurationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (configurationVersion != _configurationVersion)
                throw new OperationCanceledException("Dane dostępowe MyDR zmieniły się podczas synchronizacji.", cancellationToken);
            lock (_stateGate) return action();
        }
    }

    private void WithCurrentState(int configurationVersion, Action action, CancellationToken cancellationToken) =>
        WithCurrentState(configurationVersion, () =>
        {
            action();
            return true;
        }, cancellationToken);

    private void TryRecordError(int configurationVersion, string message)
    {
        if (configurationVersion < 0) return;
        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion) return;
            lock (_stateGate)
            {
                _state.LastError = message;
                // Zastępczy pusty stan nie może nadpisać nieodczytanej historii.
                if (Volatile.Read(ref _stateUnreadable) != 0) return;
                try
                {
                    _store.SaveMyDrState(_state);
                }
                catch (Exception persistenceException)
                {
                    _log.Error("MyDR", "Nie udało się zapisać informacji o błędzie synchronizacji.", persistenceException);
                }
            }
        }
    }

    private void RecordApiBlock(int configurationVersion, TimeSpan? retryAfter)
    {
        try
        {
            if (configurationVersion < 0 || Volatile.Read(ref _stateUnreadable) != 0) return;
            var delay = retryAfter is { } serverDelay && serverDelay > TimeSpan.Zero
                ? serverDelay
                : TimeSpan.FromMinutes(15);
            var blockedUntilUtc = DateTimeOffset.UtcNow + delay;
            lock (_configurationGate)
            {
                if (configurationVersion != _configurationVersion) return;
                lock (_stateGate)
                {
                    if (_state.ApiBlockedUntilUtc is null || blockedUntilUtc > _state.ApiBlockedUntilUtc)
                    {
                        _state.ApiBlockedUntilUtc = blockedUntilUtc;
                        _store.SaveMyDrState(_state);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            _log.Error("MyDR", "Nie udało się zapisać czasu blokady API MyDR.", exception);
        }
    }

    private void SaveVisitCacheCheckpoint(
        int configurationVersion,
        IReadOnlyDictionary<long, MyDrCachedVisit> completedVisits,
        CancellationToken cancellationToken)
    {
        WithCurrentState(configurationVersion, () =>
        {
            var candidate = _state.Snapshot();
            foreach (var pair in completedVisits)
                candidate.Visits[pair.Key] = pair.Value.Snapshot();
            _store.SaveMyDrState(candidate);

            // Podsumowania pozostają ostatnią kompletną migawką. Aktualizujemy
            // wyłącznie techniczny cache, aby po 429, błędzie sieci lub zamknięciu
            // nie pobierać ponownie usług już poprawnie przeliczonych w tej próbie.
            foreach (var pair in completedVisits)
                _state.Visits[pair.Key] = pair.Value.Snapshot();
        }, cancellationToken);
    }

    private void TrySaveVisitCacheCheckpoint(
        int configurationVersion,
        IReadOnlyDictionary<long, MyDrCachedVisit> completedVisits)
    {
        try
        {
            SaveVisitCacheCheckpoint(configurationVersion, completedVisits, CancellationToken.None);
        }
        catch (OperationCanceledException) when (ConfigurationHasChanged(configurationVersion) || IsDisposed)
        {
            // Nie wolno zapisać cache poprzedniego konta po zmianie konfiguracji.
        }
        catch (Exception exception)
        {
            _log.Warning("MyDR", "Nie udało się zapisać częściowego postępu cache MyDR.", exception);
        }
    }

    private void ScheduleNextAutomaticCheck()
    {
        DateOnly? lastCheck;
        lock (_stateGate) lastCheck = _state.LastCheckLocalDate;
        var now = DateTimeOffset.UtcNow;
        var next = MyDrDailySchedule.GetNextCheckUtc(now, lastCheck);
        lock (_scheduleGate)
        {
            if (_sameDayRetryDate is { } retryDate && retryDate != MyDrDailySchedule.GetWarsawDate(now))
            {
                _sameDayRetryAtUtc = null;
                _sameDayRetryCount = 0;
                _sameDayRetryDate = null;
            }
            if (_sameDayRetryAtUtc is { } retryAt && retryAt < next) next = retryAt;
        }
        ScheduleAt(next);
    }

    // Po wybudzeniu komputera licznik System.Threading.Timer nie uwzględnia
    // czasu uśpienia, więc zaplanowane sprawdzenie mogłoby wykonać się wiele
    // godzin za późno. Przeliczamy termin od nowa według zegara ściennego.
    public void RescheduleAfterSystemResume()
    {
        if (IsDisposed || !IsConfigured || IsSynchronizing) return;
        DateTimeOffset? planned;
        lock (_scheduleGate) planned = _nextScheduledSyncUtc;
        if (planned is null) return;
        var now = DateTimeOffset.UtcNow;
        if (planned <= now) Schedule(TimeSpan.FromMinutes(1));
        else ScheduleNextAutomaticCheck();
    }

    private void PlanSameDayRetry(Exception exception)
    {
        var now = DateTimeOffset.UtcNow;
        var today = MyDrDailySchedule.GetWarsawDate(now);
        DateTimeOffset? retryAt = null;
        if (exception is MyDrApiException { StatusCode: HttpStatusCode.TooManyRequests, RetryAfter: { } retryAfter } &&
            retryAfter > TimeSpan.Zero)
            retryAt = now + retryAfter + TimeSpan.FromMinutes(1);
        else if (exception is MyDrApiException { IsTransient: true } or TimeoutException)
        {
            lock (_scheduleGate)
            {
                if (_sameDayRetryDate != today)
                {
                    _sameDayRetryDate = today;
                    _sameDayRetryCount = 0;
                }
                if (_sameDayRetryCount < SameDayRetryDelays.Length)
                    retryAt = now + SameDayRetryDelays[_sameDayRetryCount++];
            }
        }

        lock (_scheduleGate)
        {
            if (retryAt is { } at && MyDrDailySchedule.GetWarsawDate(at) == today)
            {
                _sameDayRetryAtUtc = at;
                _sameDayRetryDate = today;
                _log.Info("MyDR", $"Zaplanowano ponowną próbę o {at.ToLocalTime():HH:mm}.");
            }
            else
            {
                _sameDayRetryAtUtc = null;
            }
        }
    }

    private void ClearSameDayRetry()
    {
        lock (_scheduleGate)
        {
            _sameDayRetryAtUtc = null;
            _sameDayRetryCount = 0;
            _sameDayRetryDate = null;
        }
    }

    private void Schedule(TimeSpan due)
    {
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        ScheduleAt(DateTimeOffset.UtcNow + due);
    }

    private void ScheduleAt(DateTimeOffset nextUtc)
    {
        var configurationVersion = Volatile.Read(ref _configurationVersion);
        if (IsDisposed || _shutdownToken.IsCancellationRequested || !IsConfigured) return;
        var due = nextUtc - DateTimeOffset.UtcNow;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > MaximumTimerDue) due = MaximumTimerDue;
        lock (_scheduleGate)
        {
            if (IsDisposed ||
                _shutdownToken.IsCancellationRequested ||
                !IsConfigured ||
                configurationVersion != Volatile.Read(ref _configurationVersion))
                return;

            _nextScheduledSyncUtc = DateTimeOffset.UtcNow + due;
            _timer?.Dispose();
            var generation = ++_timerGeneration;
            _timer = new Timer(TimerElapsed, generation, due, Timeout.InfiniteTimeSpan);
        }
        RaiseStateChanged();
    }

    private void CancelScheduledSync()
    {
        CancelTimerWithoutNotification();
        RaiseStateChanged();
    }

    private void CancelTimerWithoutNotification()
    {
        lock (_scheduleGate)
        {
            _timerGeneration++;
            _nextScheduledSyncUtc = null;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private bool TryConsumeTimer(long generation)
    {
        lock (_scheduleGate)
        {
            if (generation != _timerGeneration || IsDisposed) return false;
            _timerGeneration++;
            _nextScheduledSyncUtc = null;
            _timer?.Dispose();
            _timer = null;
            return true;
        }
    }

    private static bool CredentialsEqual(MyDrCredentials? left, MyDrCredentials? right) =>
        left?.ConnectionId == right?.ConnectionId &&
        string.Equals(left?.ClientId, right?.ClientId, StringComparison.Ordinal) &&
        string.Equals(left?.ClientSecret, right?.ClientSecret, StringComparison.Ordinal) &&
        string.Equals(left?.RefreshToken, right?.RefreshToken, StringComparison.Ordinal);

    private bool ConfigurationHasChanged(int version)
    {
        if (version < 0) return false;
        lock (_configurationGate) return version != _configurationVersion;
    }

    private void RaiseStateChanged()
    {
        var handlers = StateChanged;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                _log.Warning("Interfejs", "Odbiorca zmiany stanu synchronizacji MyDR zgłosił błąd.", exception);
            }
        }
    }

    private void SetStatus(string text, StatusSeverity severity = StatusSeverity.Information)
    {
        var handlers = StatusChanged;
        if (handlers is null) return;
        var message = new AppStatusMessage(text, severity);
        foreach (EventHandler<AppStatusMessage> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, message);
            }
            catch (Exception exception)
            {
                _log.Warning("Interfejs", "Odbiorca komunikatu synchronizacji MyDR zgłosił błąd.", exception);
            }
        }
    }

    private void CompleteOperation()
    {
        var disposePrimitives = false;
        lock (_lifecycleGate)
        {
            _activeOperations--;
            disposePrimitives = IsDisposed && _disposeSetupCompleted != 0 && _activeOperations == 0;
        }
        if (disposePrimitives) DisposeSynchronizationPrimitives();
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        }

        _shutdown.Cancel();
        CancelTimerWithoutNotification();
        lock (_configurationGate) _configurationChanged.Cancel();
        // Zwykłe zapytania kończą się od razu po anulowaniu. Trwającej wymiany
        // Refresh Tokena nie przerywamy: czekamy na nią dłużej niż jej własny
        // limit czasu, aby nowy token zdążył trafić na dysk. Bez trwającej
        // wymiany czekamy tylko chwilę na zapis postępu synchronizacji. Łącznie
        // mniej niż 60 s, na które czeka pomocnik aktualizacji.
        // Kontynuacje używają ConfigureAwait(false), więc oczekiwanie w wątku UI
        // nie powoduje zakleszczenia.
        MyDrApiClient? activeClient;
        lock (_lifecycleGate) activeClient = _activeApiClient;
        if (activeClient is { IsOAuthExchangeInFlight: true } &&
            !SpinWait.SpinUntil(() => !activeClient.IsOAuthExchangeInFlight, ShutdownOAuthExchangeWait))
            _log.Warning("MyDR", "Wymiana Refresh Tokena MyDR nie zakończyła się przed zamknięciem aplikacji.");
        if (IsSynchronizing && !SpinWait.SpinUntil(() => !IsSynchronizing, ShutdownSynchronizationWait))
            _log.Warning("MyDR", "Odświeżanie MyDR nie zakończyło się przed zamknięciem aplikacji.");
        TryPersistUnsavedRotatedCredentials();

        bool disposePrimitivesNow;
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _disposeSetupCompleted, 1);
            disposePrimitivesNow = _activeOperations == 0;
        }
        if (disposePrimitivesNow) DisposeSynchronizationPrimitives();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private void DisposeSynchronizationPrimitives()
    {
        if (Interlocked.Exchange(ref _primitivesDisposed, 1) != 0) return;
        lock (_configurationGate) _configurationChanged.Dispose();
        _shutdown.Dispose();
        _syncGate.Dispose();
    }
}
