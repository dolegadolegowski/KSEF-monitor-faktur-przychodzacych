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
    // Codzienna i ręczna synchronizacja przeliczają tylko bieżący i poprzedni
    // miesiąc (limit ok. 5000 zapytań/mies.). Starsze miesiące są zamrożone w
    // archiwum podsumowań; raporty czytają je bez ponownego odpytywania MyDR.
    public const int ComputedMonthsBack = 1;
    // Uzupełnianie historii raportów: bieżący + 5 poprzednich = 6 miesięcy,
    // zgodnie z najdłuższym okresem raportu (ReportSettings.AllowedPeriods).
    public const int ExtendedHistoryMonthsBack = 5;
    public const int ArchivedMonthsRetention = 24;
    private const int AutomaticListingAttempts = 2;
    // Access Token MyDR jest ważny 10 h (expires_in); nie używamy go ponownie
    // w ostatnich minutach ważności, aby operacja nie trafiła na jego wygaśnięcie.
    private static readonly TimeSpan AccessTokenReuseSafetyMargin = TimeSpan.FromMinutes(10);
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
    // Licznik zapytań MyDR w bieżącym miesiącu (mydr-usage.json). _usageGate
    // chroni wyłącznie pamięć i jest brany krótko, także z wątku UI. Odczyt i
    // zapis pliku (z ponowieniami do ok. 1,5 s) odbywają się pod _usageIoGate,
    // poza _usageGate. Kolejność blokad: _usageIoGate → _usageGate.
    private readonly object _usageGate = new();
    private readonly object _usageIoGate = new();
    private MyDrRequestUsage? _requestUsage;
    // Ostatni zapis licznika się nie powiódł (np. plik tylko do odczytu). Do
    // udanego zapisu nie wysyłamy zapytań: po restarcie odczyt starszego pliku
    // zaniżyłby licznik i progi 4500/4800 przestałyby chronić limit MyDR.
    private bool _usageSaveFailed;
    private int _usageRecoveryScheduled;
    // Plik licznika istnieje, ale nie dał się odczytać. Do czasu poprawnego
    // odczytu nie wysyłamy zapytań ani nie zapisujemy licznika (jak przy
    // nieczytelnej historii, _stateUnreadable): zapis od zera skasowałby
    // prawdziwą wartość, a lokalne progi przestałyby chronić limit MyDR.
    private bool _usageUnreadable;
    private DateTimeOffset _usageReloadAfterUtc;
    private static readonly TimeSpan UnreadableUsageRetryInterval = TimeSpan.FromMinutes(1);
    // Access Token wyłącznie w pamięci, przypięty do wersji konfiguracji.
    // Blokada najbardziej wewnętrzna: pod nią nie bierzemy innych blokad.
    private readonly object _accessTokenGate = new();
    private MyDrAccessTokenLease? _reusableAccessToken;
    private int _reusableAccessTokenConfigurationVersion = -1;
    private Guid _reusableAccessTokenConnectionId;
    // Dzień (DayNumber, czas polski), w którym MyDR odrzucił stronę 500; 0 =
    // brak. Mniejsza strona obowiązuje tylko do końca tego dnia: aplikacja
    // działa tygodniami, a stałe 100 to ok. 5× więcej stron listy z limitu.
    private int _reducedPageSizeDay;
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
    // Błąd zapisany przez uzupełnianie historii lub przeliczenie bieżącego
    // miesiąca (pod _stateGate). Ich sukces kasuje tylko ten błąd, a nie np.
    // informację o wstrzymanym pobieraniu dziennym.
    private string? _sideOperationError;
    // Wymianę tokena ogranicza tylko jej własny limit czasu, więc przy zamykaniu
    // czekamy na nią dłużej niż ten limit. Razem z krótkim oczekiwaniem na
    // zakończenie synchronizacji to wciąż mniej niż 60 s pomocnika aktualizacji.
    private static readonly TimeSpan ShutdownOAuthExchangeWait = MyDrApiClient.OAuthExchangeTimeout + TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownSynchronizationWait = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan HigherCostConfirmationTimeout = TimeSpan.FromMinutes(15);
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
        _requestUsage = store.LoadMyDrRequestUsage(out _usageUnreadable);
        if (_usageUnreadable)
        {
            _usageReloadAfterUtc = DateTimeOffset.UtcNow.Add(UnreadableUsageRetryInterval);
            _log.Warning("MyDR", "Plik licznika zapytań MyDR istnieje, ale nie został odczytany. Zapytania do MyDR są wstrzymane do czasu poprawnego odczytu.");
        }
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
                ForgetAccessToken();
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

    // Ręczne „Odśwież teraz” jest przyrostowe: korzysta z cache wizyt tak jak
    // codzienna synchronizacja, więc kosztuje zwykle kilka–kilkadziesiąt
    // zapytań zamiast jednego na każdą wizytę z całego okna.
    public Task RefreshNowAsync(CancellationToken cancellationToken = default) =>
        SynchronizeAsync(MyDrSyncMode.ManualRefresh, cancellationToken);

    // Jednorazowe uzupełnienie historii dla raportów (maks. 6 miesięcy). Listuje
    // wyłącznie brakujące miesiące; gdy niczego nie brakuje, nie wysyła żadnego
    // zapytania (nawet logowania). Zwraca liczbę przeliczonych miesięcy.
    // confirmHigherCost(szacunek, dokładny koszt, token): wywoływane poza
    // wątkiem UI, gdy po liście wizyt koszt wyraźnie przekracza szacunek
    // potwierdzony przez użytkownika; false = przerwij przed zapytaniami o
    // usługi. Token anuluje się przy przerwaniu, zamknięciu aplikacji albo po
    // HigherCostConfirmationTimeout — pytanie musi się wtedy samo zamknąć.
    public Task<int> RefreshHistoryAsync(
        CancellationToken cancellationToken = default,
        Func<int, int, CancellationToken, Task<bool>>? confirmHigherCost = null) =>
        SynchronizeAsync(MyDrSyncMode.HistoryFill, cancellationToken, confirmHigherCost: confirmHigherCost);

    // Kontrolne, pełne przeliczenie WYŁĄCZNIE bieżącego miesiąca (z pominięciem
    // cache, poza wizytami archiwalnymi). Tylko na wyraźne żądanie użytkownika.
    public Task RecomputeCurrentMonthAsync(
        CancellationToken cancellationToken = default,
        Func<int, int, CancellationToken, Task<bool>>? confirmHigherCost = null) =>
        SynchronizeAsync(MyDrSyncMode.RecomputeCurrentMonth, cancellationToken, confirmHigherCost: confirmHigherCost);

    public IReadOnlyList<MyDrMonthSummary> GetAllMonthSummaries()
    {
        lock (_stateGate)
            return _state.Months.Values
                .OrderBy(summary => summary.Year)
                .ThenBy(summary => summary.Month)
                .Select(summary => summary.Snapshot())
                .ToList();
    }

    // Liczba żądań HTTP wysłanych przez tę aplikację do MyDR w bieżącym
    // miesiącu kalendarzowym (czas polski), łącznie z logowaniem i ponowieniami.
    // Gdy pliku licznika nie da się odczytać ani zapisać, zwraca próg ręcznych
    // operacji: automatyczne pobieranie i ręczne operacje są wtedy wstrzymane.
    // Czyta wyłącznie pamięć: okno ustawień wywołuje to co 2 s w wątku UI, a
    // ponowny odczyt/zapis zablokowanego pliku trwa do kilku sekund — ten
    // uruchamiamy w tle.
    public int GetRequestUsage()
    {
        ScheduleUsageRecoveryIfDue();
        lock (_usageGate) return CurrentUsageLocked(DateTimeOffset.UtcNow);
    }

    public MyDrUsageProblem RequestUsageProblem
    {
        get
        {
            lock (_usageGate) return UsageProblemLocked();
        }
    }

    private MyDrUsageProblem UsageProblemLocked() =>
        _usageUnreadable ? MyDrUsageProblem.Unreadable
        : _usageSaveFailed ? MyDrUsageProblem.NotSaved
        : MyDrUsageProblem.None;

    // Wątek synchronizacji przed pierwszym zapytaniem: wymuszona próba
    // odczytu (nieczytelny plik) albo zapisu (nieudany zapis) licznika.
    private int GetRequestUsageWithRecovery()
    {
        RecoverUsage(force: true);
        lock (_usageGate) return CurrentUsageLocked(DateTimeOffset.UtcNow);
    }

    private void ScheduleUsageRecoveryIfDue()
    {
        lock (_usageGate)
            if (UsageProblemLocked() == MyDrUsageProblem.None || DateTimeOffset.UtcNow < _usageReloadAfterUtc) return;
        if (IsDisposed || Interlocked.Exchange(ref _usageRecoveryScheduled, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                RecoverUsage(force: false);
            }
            catch (Exception exception)
            {
                _log.Warning("MyDR", "Ponowna próba odczytu lub zapisu licznika zapytań MyDR nie powiodła się.", exception);
            }
            finally
            {
                Volatile.Write(ref _usageRecoveryScheduled, 0);
            }
        });
    }

    private void RecoverUsage(bool force)
    {
        lock (_usageIoGate)
        {
            var now = DateTimeOffset.UtcNow;
            MyDrUsageProblem problem;
            MyDrRequestUsage? pending;
            lock (_usageGate)
            {
                problem = UsageProblemLocked();
                if (problem == MyDrUsageProblem.None || !force && now < _usageReloadAfterUtc) return;
                // Kolejna próba w tle najwcześniej za minutę, także po porażce.
                _usageReloadAfterUtc = now.Add(UnreadableUsageRetryInterval);
                pending = _requestUsage;
            }

            if (problem == MyDrUsageProblem.Unreadable)
            {
                var loaded = _store.LoadMyDrRequestUsage(out var unreadable);
                if (unreadable) return;
                lock (_usageGate)
                {
                    _requestUsage = MyDrRequestUsage.Newer(_requestUsage, loaded);
                    _usageUnreadable = false;
                }
                _log.Info("MyDR", "Odczytano licznik zapytań MyDR. Zapytania do MyDR zostały wznowione.");
                return;
            }

            try
            {
                if (pending is not null) _store.SaveMyDrRequestUsage(pending);
            }
            catch (Exception)
            {
                // Pierwszy błąd zapisu jest już w dzienniku; próbujemy dalej.
                return;
            }
            lock (_usageGate) _usageSaveFailed = false;
            _log.Info("MyDR", "Zapisano licznik zapytań MyDR. Zapytania do MyDR zostały wznowione.");
        }
    }

    public IReadOnlyList<DateOnly> GetMissingHistoryMonths()
    {
        var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
        lock (_stateGate) return MyDrHistoryPlanner.GetMissingMonths(_state.Months, today, ExtendedHistoryMonthsBack);
    }

    public MyDrRequestEstimate EstimateHistoryFill() => EstimateForUi(MyDrSyncMode.HistoryFill);

    public MyDrRequestEstimate EstimateCurrentMonthRecompute() => EstimateForUi(MyDrSyncMode.RecomputeCurrentMonth);

    private MyDrRequestEstimate EstimateForUi(MyDrSyncMode mode)
    {
        var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
        var tokenCost = HasReusableAccessToken() ? 0 : 1;
        MyDrSyncPlan plan;
        int estimate;
        lock (_stateGate)
        {
            plan = CreatePlan(mode, today, _state);
            estimate = EstimatePlanCost(plan, _state, tokenCost, today);
        }
        var usage = GetRequestUsage();
        return new MyDrRequestEstimate(plan.Ranges.SelectMany(range => range.Months).ToList(), estimate, usage)
        {
            UsageProblem = RequestUsageProblem
        };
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
            await SynchronizeAsync(MyDrSyncMode.Automatic, _shutdownToken, sameDayRetry).ConfigureAwait(false);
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

    // Pytanie trzyma _syncGate, więc nie może wisieć bez końca (okno ukryte
    // w zasobniku blokowałoby codzienną synchronizację). Brak odpowiedzi w
    // limicie czasu = odmowa; przerwanie przez użytkownika lub zamknięcie
    // aplikacji kończy operację zwykłym anulowaniem.
    private static async Task<bool> AskHigherCostAsync(
        Func<int, int, CancellationToken, Task<bool>> confirmHigherCost,
        int estimatedRequests,
        int exactRequests,
        CancellationToken syncToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(syncToken);
        timeout.CancelAfter(HigherCostConfirmationTimeout);
        try
        {
            return await confirmHigherCost(estimatedRequests, exactRequests, timeout.Token)
                .WaitAsync(timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!syncToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<int> SynchronizeAsync(
        MyDrSyncMode mode,
        CancellationToken cancellationToken,
        bool sameDayRetry = false,
        Func<int, int, CancellationToken, Task<bool>>? confirmHigherCost = null)
    {
        var manual = mode != MyDrSyncMode.Automatic;
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var operationToken = operationCancellation.Token;
        bool entered;
        lock (_lifecycleGate)
        {
            operationToken.ThrowIfCancellationRequested();
            if (IsDisposed) return 0;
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
            return 0;
        }

        CancelTimerWithoutNotification();
        RaiseStateChanged();
        var configurationVersionAtStart = -1;
        var configurationToken = CancellationToken.None;
        CancellationTokenSource? linkedConfiguration = null;
        Dictionary<long, MyDrCachedVisit>? partialVisitCache = null;
        MyDrApiClient? client = null;
        var connectionId = Guid.Empty;
        var checkpointedVisitCount = 0;
        var finalSnapshotCommitted = false;
        var lastErrorCleared = false;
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
                connectionId = credentials.ConnectionId;
            }

            if (!TryRecoverUnreadableState(configurationVersionAtStart))
            {
                const string storageMessage = "Nie udało się odczytać zapisanej historii MyDR. Dane nie zostały usunięte; odświeżanie zostanie wznowione po poprawnym odczycie.";
                SetStatus(storageMessage, StatusSeverity.Error);
                if (manual) throw new InvalidOperationException(storageMessage);
                return 0;
            }

            linkedConfiguration = CancellationTokenSource.CreateLinkedTokenSource(operationToken, configurationToken);
            lock (_lifecycleGate) _activeSyncCancellation = linkedConfiguration;
            var syncToken = linkedConfiguration.Token;
            var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
            var currentMonth = new DateOnly(today.Year, today.Month, 1);
            // Dzienny limit jednej próby dotyczy tylko synchronizacji okna
            // bieżący + poprzedni miesiąc. Uzupełnianie historii i przeliczenie
            // bieżącego miesiąca jej nie zastępują, więc nie oznaczają dnia.
            var countsAsDailyCheck = mode is MyDrSyncMode.Automatic or MyDrSyncMode.ManualRefresh;
            var alreadyChecked = WithCurrentState(configurationVersionAtStart, () =>
                _state.LastCheckLocalDate == today, syncToken);
            if (!manual && alreadyChecked && !sameDayRetry)
            {
                _log.Info("MyDR", "Dzisiejsze automatyczne sprawdzenie zostało już wykonane.");
                return 0;
            }

            var tokenCost = HasReusableAccessToken() ? 0 : 1;
            var (plan, estimatedRequests) = WithCurrentState(configurationVersionAtStart, () =>
            {
                var created = CreatePlan(mode, today, _state);
                return (created, EstimatePlanCost(created, _state, tokenCost, today));
            }, syncToken);
            if (plan.Ranges.Count == 0)
            {
                // Nic do pobrania: żadnego zapytania, także o token.
                _log.Info("MyDR", "Historia MyDR jest kompletna. Nie wysłano żadnego zapytania.");
                SetStatus($"Historia MyDR z ostatnich {ExtendedHistoryMonthsBack + 1} miesięcy jest kompletna.");
                return 0;
            }

            var usageAtStart = GetRequestUsageWithRecovery();
            if (MyDrRequestBudget.UsageProblemMessage(RequestUsageProblem) is { } usageProblemMessage)
            {
                // Nieznany albo niezapisany licznik: nie wysyłamy nic, aż plik
                // da się odczytać i zapisać.
                _log.Warning("MyDR", "Pominięto operację MyDR: licznik zapytań nie został odczytany albo zapisany.");
                SetStatus(usageProblemMessage, StatusSeverity.Error);
                if (manual) throw new MyDrRequestBudgetException(usageProblemMessage, isAutomaticStop: false);
                TryRecordError(configurationVersionAtStart, usageProblemMessage);
                ScheduleUsageProblemRetry(today);
                return 0;
            }
            if (mode == MyDrSyncMode.Automatic && usageAtStart >= MyDrRequestBudget.AutomaticLimit)
            {
                // Dzień oznaczamy jako sprawdzony, aby harmonogram nie ponawiał
                // próby w pętli. Nowy miesiąc odnawia pulę i zeruje licznik.
                var stopMessage = MyDrRequestBudget.AutomaticStopMessage(usageAtStart);
                WithCurrentState(configurationVersionAtStart, () =>
                {
                    _state.LastCheckLocalDate = today;
                    _state.LastAttemptUtc = DateTimeOffset.UtcNow;
                    _state.LastError = stopMessage;
                    _store.SaveMyDrState(_state);
                }, syncToken);
                _log.Warning("MyDR", $"Pominięto automatyczną synchronizację: licznik zapytań MyDR {usageAtStart}/{MyDrRequestBudget.MonthlyQuota}.");
                SetStatus(stopMessage, StatusSeverity.Error);
                return 0;
            }
            if (manual && MyDrRequestBudget.WouldExceedManualLimit(usageAtStart, estimatedRequests))
                throw new MyDrRequestBudgetException(
                    MyDrRequestBudget.ManualRefusalMessage(usageAtStart, estimatedRequests), isAutomaticStop: false);

            // Status „Ostatnia próba/sukces/błąd” opisuje okno dzienne (bieżący +
            // poprzedni miesiąc). Uzupełnianie historii i przeliczenie bieżącego
            // miesiąca go nie zmieniają: inaczej np. komunikat o wstrzymaniu
            // dziennego pobierania zniknąłby, choć bieżące kwoty są nieaktualne.
            if (countsAsDailyCheck)
            {
                WithCurrentState(configurationVersionAtStart, () =>
                {
                    _state.LastCheckLocalDate = today;
                    _state.LastAttemptUtc = DateTimeOffset.UtcNow;
                    _state.LastError = string.Empty;
                    _store.SaveMyDrState(_state);
                }, syncToken);
                lastErrorCleared = true;
            }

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
                TryRecordError(configurationVersionAtStart, message, !countsAsDailyCheck);
                SetStatus(message, StatusSeverity.Error);
                if (manual)
                    throw new MyDrApiException(
                        message,
                        HttpStatusCode.TooManyRequests,
                        retryAfter: retryAt - DateTimeOffset.UtcNow);
                return 0;
            }

            _log.Info("MyDR", mode switch
            {
                MyDrSyncMode.ManualRefresh => "Rozpoczęto ręczne (przyrostowe) odświeżanie obrotu MyDR.",
                MyDrSyncMode.HistoryFill => $"Rozpoczęto uzupełnianie historii MyDR: brakujące miesiące {plan.Ranges.Sum(range => range.Months.Count)}, szacunek {estimatedRequests} zapytań.",
                MyDrSyncMode.RecomputeCurrentMonth => $"Rozpoczęto pełne przeliczenie bieżącego miesiąca MyDR, szacunek {estimatedRequests} zapytań.",
                _ => "Rozpoczęto dzienne odświeżanie obrotu MyDR."
            });
            SetStatus("Pobieranie miesięcznego obrotu z MyDR…");

            var requestLimit = manual ? MyDrRequestBudget.ManualLimit : MyDrRequestBudget.AutomaticLimit;
            client = new MyDrApiClient(
                credentials,
                rotatedRefreshTokenHandler: token => credentials = PersistRotatedRefreshToken(
                    configurationVersionAtStart,
                    credentials,
                    token,
                    syncToken),
                reusableAccessToken: TakeReusableAccessToken(configurationVersionAtStart, connectionId),
                beforeRequest: () => ConsumeRequest(requestLimit, isAutomatic: !manual))
            {
                ListingPageSize = ListingPageSizeFor(today)
            };
            lock (_lifecycleGate) _activeApiClient = client;
            // Bez jawnego logowania: klient wymienia Refresh Token leniwie, tylko
            // gdy nie ma ważnego Access Tokena z poprzedniej operacji (lub po 401).

            var allVisits = new Dictionary<long, MyDrVisit>();
            // Automatyczna synchronizacja ma mniej prób spójnej listy: kolejna
            // okazja będzie jutro, a każda próba to ponownie wszystkie strony.
            var listingAttempts = manual ? MyDrApiClient.DefaultMaximumListingAttempts : AutomaticListingAttempts;
            foreach (var range in plan.Ranges)
            {
                SetStatus($"Pobieranie obrotu MyDR: {range.From:MM.yyyy}–{range.Months[^1]:MM.yyyy}…");
                var visits = await client.GetPrivateVisitsAsync(range.From, range.ListTo, syncToken, listingAttempts)
                    .ConfigureAwait(false);
                foreach (var visit in visits)
                    if (!allVisits.TryAdd(visit.Id, visit))
                        throw new MyDrApiException("MyDR zwrócił tę samą wizytę więcej niż jeden raz.");
            }
            RememberListingPageSize(today, client.ListingPageSize);

            var oldCache = WithCurrentState(configurationVersionAtStart, () =>
                _state.Visits.ToDictionary(pair => pair.Key, pair => pair.Value.Snapshot()), syncToken);
            var newCache = new Dictionary<long, MyDrCachedVisit>();
            partialVisitCache = newCache;
            var performedVisits = allVisits.Values
                .Where(visit => visit.IsPerformed)
                .Select(visit => (Visit: visit, Date: visit.GetDate()))
                .Where(item => plan.Ranges.Any(range => range.Contains(item.Date)))
                .OrderBy(item => item.Date)
                .ThenBy(item => item.Visit.Id)
                .ToList();
            if (performedVisits.Any(item => item.Visit.DoctorId is null or <= 0))
                throw new MyDrApiException("MyDR zwrócił wykonaną wizytę bez przypisanej osoby realizującej.");
            var reusable = performedVisits
                .Select(item => MyDrVisitCachePolicy.TryReuse(
                    item.Visit,
                    item.Date,
                    oldCache.GetValueOrDefault(item.Visit.Id),
                    currentMonth,
                    plan.ForceRefresh))
                .ToList();
            if (manual)
            {
                // Dokładny koszt znamy dopiero po liście wizyt. Odmowa przed
                // pierwszym zapytaniem o usługi nie zmienia zapisanych kwot.
                var requiredServiceRequests = reusable.Count(item => item is null);
                var usageAfterListing = GetRequestUsage();
                if (MyDrRequestBudget.WouldExceedManualLimit(usageAfterListing, requiredServiceRequests))
                    throw new MyDrRequestBudgetException(
                        MyDrRequestBudget.ManualRefusalMessage(usageAfterListing, requiredServiceRequests), isAutomaticStop: false);

                // Szacunek z dialogu opiera się na średniej; gdy dokładny koszt
                // jest wyraźnie wyższy, użytkownik musi potwierdzić go ponownie.
                var exactRequests = Math.Max(0, usageAfterListing - usageAtStart) + requiredServiceRequests;
                if (plan.ServicesPredictable && confirmHigherCost is not null &&
                    MyDrRequestEstimator.ExceedsConfirmedEstimate(estimatedRequests, exactRequests) &&
                    !await AskHigherCostAsync(confirmHigherCost, estimatedRequests, exactRequests, syncToken).ConfigureAwait(false))
                    throw new MyDrRequestBudgetException(
                        MyDrRequestBudget.HigherCostDeclinedMessage(exactRequests), isAutomaticStop: false);
            }

            var serviceRequestCount = 0;
            var serviceCacheHitCount = 0;
            var lastCheckpointRequestCount = 0;

            for (var index = 0; index < performedVisits.Count; index++)
            {
                syncToken.ThrowIfCancellationRequested();
                var item = performedVisits[index];
                var state = item.Visit.State?.Trim() ?? string.Empty;
                MyDrCachedVisit cached;
                if (reusable[index] is { } reused)
                {
                    cached = reused;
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
            foreach (var month in plan.Ranges.SelectMany(range => range.Months))
            {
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
                if (mode == MyDrSyncMode.Automatic)
                    MyDrMonthArchive.KeepCurrentMonthComputedToday(candidate.Months, summaries, today);
                candidate.Visits = MyDrVisitCacheMerge.Merge(candidate.Visits, newCache, plan.Ranges, retentionStart);
                candidate.Months = MyDrMonthArchive.Merge(candidate.Months, summaries, retentionStart);
                candidate.ApiBlockedUntilUtc = null;
                if (countsAsDailyCheck)
                {
                    candidate.LastSuccessfulSyncUtc = completedAtUtc;
                    candidate.LastError = string.Empty;
                }
                else if (_sideOperationError is { } ownError &&
                         string.Equals(candidate.LastError, ownError, StringComparison.Ordinal))
                {
                    // Operacja poboczna kasuje wyłącznie błąd, który sama zapisała.
                    candidate.LastError = string.Empty;
                }
                _store.SaveMyDrState(candidate);
                _sideOperationError = null;

                // Stan widoczny dla UI zmieniamy dopiero po trwałym zapisie
                // kompletnej migawki. Błąd dysku zachowuje poprzednie kwoty.
                _state.Visits = candidate.Visits;
                _state.Months = candidate.Months;
                _state.LastSuccessfulSyncUtc = candidate.LastSuccessfulSyncUtc;
                _state.ApiBlockedUntilUtc = candidate.ApiBlockedUntilUtc;
                _state.LastError = candidate.LastError;
            }, syncToken);
            finalSnapshotCommitted = true;

            if (countsAsDailyCheck) ClearSameDayRetry();
            var usageAtEnd = GetRequestUsage();
            _log.Info("MyDR", $"Zakończono odświeżanie obrotu. Wizyty: {newCache.Count}; miesiące: {summaries.Count}; zapytania o usługi: {serviceRequestCount}; trafienia cache: {serviceCacheHitCount}; zapytania MyDR w tej operacji: {usageAtEnd - usageAtStart}; w miesiącu: {usageAtEnd}/{MyDrRequestBudget.MonthlyQuota}.");
            SetStatus($"Obrót MyDR odświeżono o {DateTime.Now:HH:mm}.");
            return summaries.Count;
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                                               linkedConfiguration?.IsCancellationRequested == true)
        {
            _log.Info("MyDR", "Odświeżanie MyDR zostało zatrzymane.");
            SetStatus("Odświeżanie MyDR zostało przerwane. Ostatnie poprawne kwoty pozostają bez zmian.");
            if (manual && !_shutdownToken.IsCancellationRequested) throw;
            return 0;
        }
        catch (OperationCanceledException) when (
            configurationToken.IsCancellationRequested || ConfigurationHasChanged(configurationVersionAtStart))
        {
            _log.Info("MyDR", "Odświeżanie MyDR przerwano z powodu zmiany danych dostępowych.");
            return 0;
        }
        catch (MyDrRequestBudgetException exception)
        {
            // Lokalny limit zapytań: łagodne zatrzymanie. Postęp cache zapisuje
            // blok finally, ostatnie kompletne kwoty pozostają bez zmian, a
            // automatyczna próba nie jest ponawiana tego samego dnia — chyba że
            // przyczyną jest nieczytelny/niezapisany licznik (ponowienie za 30 min).
            var usageProblem = RequestUsageProblem;
            _log.Warning("MyDR", usageProblem != MyDrUsageProblem.None
                ? "Zatrzymano operację MyDR: licznik zapytań nie został odczytany albo zapisany."
                : $"Zatrzymano operację MyDR ze względu na limit zapytań albo niepotwierdzony koszt ({GetRequestUsage()}/{MyDrRequestBudget.MonthlyQuota}).");
            // Ręczne odświeżenie wyczyściło już „Ostatni błąd” (np. informację
            // o wstrzymanym pobieraniu dziennym), a kwoty są nadal nieaktualne.
            if (!manual || lastErrorCleared) TryRecordError(configurationVersionAtStart, exception.Message);
            SetStatus(exception.Message, StatusSeverity.Error);
            if (manual) throw;
            if (usageProblem != MyDrUsageProblem.None)
                ScheduleUsageProblemRetry(MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow));
            return 0;
        }
        catch (Exception exception)
        {
            var message = UserFacingErrors.ForMyDrSynchronization(exception);
            _log.Error("MyDR", "Nie udało się odświeżyć miesięcznego obrotu.", exception);
            if (exception is MyDrApiException apiException &&
                (apiException.StatusCode == HttpStatusCode.TooManyRequests ||
                 apiException.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero))
                RecordApiBlock(configurationVersionAtStart, apiException.RetryAfter);
            TryRecordError(configurationVersionAtStart, message, sideOperation: mode is MyDrSyncMode.HistoryFill or MyDrSyncMode.RecomputeCurrentMonth);
            SetStatus(message, StatusSeverity.Error);
            if (manual) throw;
            PlanSameDayRetry(exception);
            return 0;
        }
        finally
        {
            lock (_lifecycleGate) _activeSyncCancellation = null;
            if (!finalSnapshotCommitted && partialVisitCache is { Count: > 0 } partial &&
                partial.Count > checkpointedVisitCount)
                TrySaveVisitCacheCheckpoint(configurationVersionAtStart, partial);
            if (client is not null)
            {
                // Access Token zostaje wyłącznie w pamięci, do ponownego użycia
                // przez kolejną operację w ramach jego ważności.
                RememberAccessToken(configurationVersionAtStart, connectionId, client.ExportAccessToken());
                client.Dispose();
            }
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

    // Zakresy listowania i miesiące przeliczane przez daną operację.
    private static MyDrSyncPlan CreatePlan(MyDrSyncMode mode, DateOnly today, MyDrState state)
    {
        var currentMonth = new DateOnly(today.Year, today.Month, 1);
        switch (mode)
        {
            case MyDrSyncMode.HistoryFill:
                var missing = MyDrHistoryPlanner.GetMissingMonths(state.Months, today, ExtendedHistoryMonthsBack);
                return new MyDrSyncPlan(MyDrHistoryPlanner.ToListingRanges(missing, today), ForceRefresh: false, ServicesPredictable: true);
            case MyDrSyncMode.RecomputeCurrentMonth:
                return new MyDrSyncPlan([new MyDrListingRange(currentMonth, today, [currentMonth])], ForceRefresh: true, ServicesPredictable: true);
            default:
                var firstMonth = currentMonth.AddMonths(-ComputedMonthsBack);
                var months = Enumerable.Range(0, ComputedMonthsBack + 1).Select(firstMonth.AddMonths).ToList();
                // Automatyczna synchronizacja listuje tylko do wczoraj: dzisiejsze
                // wizyty zwykle nie są jeszcze zamknięte (każda zmiana stanu to
                // ponowne zapytanie o usługi), a zakończone dni nie zmieniają
                // liczby wizyt w trakcie stronicowania. Ręczne operacje — do dziś.
                var listTo = mode == MyDrSyncMode.Automatic ? today.AddDays(-1) : today;
                return new MyDrSyncPlan([new MyDrListingRange(firstMonth, listTo, months)], ForceRefresh: false, ServicesPredictable: false);
        }
    }

    // Szacunek przed wysłaniem pierwszego zapytania: token + strony listy +
    // zapytania o usługi tam, gdzie da się je przewidzieć z cache i archiwum.
    // Dla odświeżenia dziennego/ręcznego liczba nowych wizyt nie jest znana —
    // dokładne sprawdzenie następuje po liście, przed zapytaniami o usługi.
    private int EstimatePlanCost(MyDrSyncPlan plan, MyDrState state, int tokenCost, DateOnly today)
    {
        if (plan.Ranges.Count == 0) return 0;
        var averageVisits = MyDrRequestEstimator.AverageVisitsPerMonth(state.Months.Values, today);
        var pageSize = ListingPageSizeFor(today);
        var estimate = tokenCost;
        foreach (var range in plan.Ranges)
        {
            estimate += MyDrRequestEstimator.ListingPages(averageVisits * range.Months.Count, pageSize);
            if (!plan.ServicesPredictable) continue;
            foreach (var month in range.Months)
            {
                var cachedInMonth = state.Visits.Values
                    .Where(visit => visit.VisitDate.Year == month.Year && visit.VisitDate.Month == month.Month)
                    .ToList();
                var archived = cachedInMonth.Count(visit => MyDrVisitStateClassifier.IsArchived(visit.State));
                var summaryCount = state.Months.TryGetValue(MyDrMonthKey.Create(month.Year, month.Month), out var summary)
                    ? summary.VisitCount
                    : 0;
                estimate += MyDrRequestEstimator.ServiceRequestsForMonth(
                    month, today, averageVisits, cachedInMonth.Count, archived, summaryCount, plan.ForceRefresh);
            }
        }
        return estimate;
    }

    private int ListingPageSizeFor(DateOnly today) =>
        Volatile.Read(ref _reducedPageSizeDay) == today.DayNumber
            ? MyDrApiClient.LegacyPageSize
            : MyDrApiClient.PreferredPageSize;

    private void RememberListingPageSize(DateOnly today, int usedPageSize)
    {
        if (usedPageSize >= MyDrApiClient.PreferredPageSize)
        {
            Volatile.Write(ref _reducedPageSizeDay, 0);
            return;
        }
        if (Interlocked.Exchange(ref _reducedPageSizeDay, today.DayNumber) != today.DayNumber)
            _log.Warning("MyDR", FormattableString.Invariant(
                $"MyDR odrzucił stronę listy wizyt o rozmiarze {MyDrApiClient.PreferredPageSize}. Do końca dnia lista jest pobierana stronami po {usedPageSize}; jutro aplikacja ponowi próbę z {MyDrApiClient.PreferredPageSize}."));
    }

    private int CurrentUsageLocked(DateTimeOffset utcNow) =>
        UsageProblemLocked() != MyDrUsageProblem.None
            ? Math.Max(MyDrRequestBudget.ManualLimit, _requestUsage?.CountFor(MyDrRequestBudget.MonthKeyFor(utcNow)) ?? 0)
            : _requestUsage?.CountFor(MyDrRequestBudget.MonthKeyFor(utcNow)) ?? 0;

    // Jak przy nieczytelnej historii: bez oznaczenia dnia harmonogram
    // ponawiałby automatyczną próbę w pętli. Kolejna próba za pół godziny.
    private void ScheduleUsageProblemRetry(DateOnly today)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_stateGate) _state.LastCheckLocalDate = today;
        lock (_scheduleGate)
        {
            _sameDayRetryAtUtc = now + UnreadableStateRetryInterval;
            _sameDayRetryDate = today;
        }
    }

    // Wywoływane przez klienta tuż przed każdym żądaniem HTTP do MyDR. Licznik
    // jest zapisywany od razu (atomowo), aby restart aplikacji go nie zerował.
    // Żądanie wychodzi dopiero po udanym zapisie: inaczej licznik na dysku
    // byłby niższy niż liczba faktycznie wysłanych zapytań.
    private void ConsumeRequest(int limit, bool isAutomatic)
    {
        lock (_usageIoGate)
        {
            RecoverUsage(force: true);
            MyDrRequestUsage next;
            lock (_usageGate)
            {
                if (MyDrRequestBudget.UsageProblemMessage(UsageProblemLocked()) is { } problemMessage)
                    throw new MyDrRequestBudgetException(problemMessage, isAutomatic);
                var month = MyDrRequestBudget.MonthKeyFor(DateTimeOffset.UtcNow);
                var current = _requestUsage?.CountFor(month) ?? 0;
                if (current >= limit)
                    throw new MyDrRequestBudgetException(
                        isAutomatic
                            ? MyDrRequestBudget.AutomaticStopMessage(current)
                            : FormattableString.Invariant(
                                $"Przerwano: aplikacja wysłała w tym miesiącu {current} z {MyDrRequestBudget.MonthlyQuota} zapytań do MyDR (próg ręcznych operacji {MyDrRequestBudget.ManualLimit}). Już przeliczone wizyty zostały zapisane; ostatnie kompletne kwoty pozostają bez zmian."),
                        isAutomatic);

                next = (_requestUsage ?? MyDrRequestUsage.Empty(month)).Increment(month);
                _requestUsage = next;
            }

            try
            {
                _store.SaveMyDrRequestUsage(next);
            }
            catch (Exception exception)
            {
                // Licznik w pamięci obejmuje to niewysłane żądanie — bezpieczny
                // zapas o jedno zapytanie. Zapis ponowi kolejna operacja lub tło.
                lock (_usageGate)
                {
                    _usageSaveFailed = true;
                    _usageReloadAfterUtc = DateTimeOffset.UtcNow.Add(UnreadableUsageRetryInterval);
                }
                _log.Warning("MyDR", "Nie zapisano licznika zapytań MyDR. Zapytania do MyDR są wstrzymane do czasu poprawnego zapisu.", exception);
                throw new MyDrRequestBudgetException(MyDrRequestBudget.UsageNotSavedMessage, isAutomatic);
            }
        }
    }

    private bool HasReusableAccessToken()
    {
        int version;
        Guid connectionId;
        lock (_configurationGate)
        {
            version = _configurationVersion;
            connectionId = _credentials is { IsConfigured: true } current ? current.ConnectionId : Guid.Empty;
        }
        lock (_accessTokenGate)
            return IsReusableAccessTokenLocked(version, connectionId, DateTimeOffset.UtcNow);
    }

    private bool IsReusableAccessTokenLocked(int configurationVersion, Guid connectionId, DateTimeOffset utcNow) =>
        _reusableAccessToken is { } lease &&
        connectionId != Guid.Empty &&
        _reusableAccessTokenConfigurationVersion == configurationVersion &&
        _reusableAccessTokenConnectionId == connectionId &&
        lease.IsUsableAt(utcNow, AccessTokenReuseSafetyMargin);

    private MyDrAccessTokenLease? TakeReusableAccessToken(int configurationVersion, Guid connectionId)
    {
        lock (_accessTokenGate)
            return IsReusableAccessTokenLocked(configurationVersion, connectionId, DateTimeOffset.UtcNow)
                ? _reusableAccessToken
                : null;
    }

    private void RememberAccessToken(int configurationVersion, Guid connectionId, MyDrAccessTokenLease? lease)
    {
        lock (_configurationGate)
        {
            // Po zmianie danych dostępowych token poprzedniej konfiguracji
            // nie może zostać użyty ponownie.
            var current = configurationVersion == _configurationVersion && !IsDisposed;
            lock (_accessTokenGate)
            {
                _reusableAccessToken = current ? lease : null;
                _reusableAccessTokenConfigurationVersion = current ? configurationVersion : -1;
                _reusableAccessTokenConnectionId = current ? connectionId : Guid.Empty;
            }
        }
    }

    private void ForgetAccessToken()
    {
        lock (_accessTokenGate)
        {
            _reusableAccessToken = null;
            _reusableAccessTokenConfigurationVersion = -1;
            _reusableAccessTokenConnectionId = Guid.Empty;
        }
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

    private void TryRecordError(int configurationVersion, string message, bool sideOperation = false)
    {
        if (configurationVersion < 0) return;
        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion) return;
            lock (_stateGate)
            {
                _state.LastError = message;
                _sideOperationError = sideOperation ? message : null;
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
        ForgetAccessToken();

        bool disposePrimitivesNow;
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _disposeSetupCompleted, 1);
            disposePrimitivesNow = _activeOperations == 0;
        }
        if (disposePrimitivesNow) DisposeSynchronizationPrimitives();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private enum MyDrSyncMode
    {
        Automatic,
        ManualRefresh,
        HistoryFill,
        RecomputeCurrentMonth
    }

    // ServicesPredictable: koszt zapytań o usługi da się oszacować przed listą
    // (brakujące miesiące, przeliczenie miesiąca); w oknie dziennym — nie.
    private sealed record MyDrSyncPlan(IReadOnlyList<MyDrListingRange> Ranges, bool ForceRefresh, bool ServicesPredictable);

    private void DisposeSynchronizationPrimitives()
    {
        if (Interlocked.Exchange(ref _primitivesDisposed, 1) != 0) return;
        lock (_configurationGate) _configurationChanged.Dispose();
        _shutdown.Dispose();
        _syncGate.Dispose();
    }
}
