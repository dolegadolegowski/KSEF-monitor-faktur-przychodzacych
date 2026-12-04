using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

internal sealed class InvoiceContentPendingException : Exception
{
    public InvoiceContentPendingException(DateTimeOffset retryAtUtc)
        : base("Limit pobierania pełnej treści faktur zostanie odnowiony później.")
    {
        RetryAtUtc = retryAtUtc;
    }

    public DateTimeOffset RetryAtUtc { get; }
}

[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Zamykanie aplikacji nie może zostać przerwane przez błąd końcowego zapisu cache.")]
internal sealed class SynchronizationService : IDisposable
{
    public static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(15);
    // Bieżący miesiąc i 11 poprzednich: pełny rok faktur kosztowych do raportów.
    public const int VisibleHistoryMonthsBack = 11;
    // Zakres przechowywany przez wersje do 0.8.0. Po powrocie do takiej wersji
    // starsze miesiące mogły zostać przycięte, więc tylko ten zakres uznajemy
    // za na pewno znany użytkownikowi (bez oznaczania reszty jako NOWA).
    private const int LegacyVisibleHistoryMonthsBack = 3;
    // Przy pierwszym pobraniu (brak lokalnej historii) NOWA zostają tylko
    // dokumenty, które trafiły do KSeF w ostatniej dobie.
    private static readonly TimeSpan InitialLoadNewInvoiceWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan FailureRetryInterval = SyncInterval;
    private static readonly TimeSpan BusyRetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InvoiceDownloadInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MetadataRequestInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MaximumTimerDue = TimeSpan.FromDays(30);
    private const int MaxInvoiceDownloadsPerHour = 60;
    private const int MaxMetadataRequestsPerHour = 18;

    private readonly AppStore _store;
    private readonly ApplicationLog _log;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private readonly object _stateGate = new();
    private readonly object _configurationGate = new();
    private readonly object _scheduleGate = new();
    private readonly object _lifecycleGate = new();
    private readonly List<DateTimeOffset> _metadataRequestAttemptsUtc;
    private CancellationTokenSource _configurationChanged = new();
    private Timer? _timer;
    private KsefApiClient? _client;
    private AppSettings _settings;
    private string? _token;
    private int _configurationVersion;
    private int _clientConfigurationVersion = -1;
    private DateTimeOffset? _nextScheduledSyncUtc;
    private int _isSynchronizing;
    private int _activeOperations;
    private long _timerGeneration;
    private int _disposed;
    private int _disposeSetupCompleted;
    private int _primitivesDisposed;
    private int _lastSyncFailed;
    private bool _configurationUnreadable;
    // Najstarszy miesiąc pobrany w całości, potwierdzony znacznikiem zgodnym
    // z bieżącym invoices.dat. Dostęp wyłącznie pod _stateGate.
    private DateOnly? _historyCoverageFromMonth;

    public SynchronizationService(AppStore store)
    {
        _shutdownToken = _shutdown.Token;
        _store = store;
        _log = store.Log;
        _settings = store.LoadSettings(out var settingsUnreadable);
        _token = store.LoadToken(out var tokenUnreadable);
        _configurationUnreadable = settingsUnreadable || tokenUnreadable;
        State = store.LoadState(out var stateUnreadable);
        if (stateUnreadable)
            _log.Warning("Synchronizacja", "Lokalny cache faktur był nieczytelny. Lista zostanie pobrana od nowa bez oznaczania historii jako nowej.");
        var persistedAttempts = store.LoadDownloadAttempts();
        if (persistedAttempts is not null)
            State.InvoiceDownloadAttemptsUtc = persistedAttempts;
        else
            store.SaveDownloadAttempts(State.InvoiceDownloadAttemptsUtc);
        var persistedMetadataAttempts = store.LoadMetadataAttempts();
        _metadataRequestAttemptsUtc = persistedMetadataAttempts ?? new List<DateTimeOffset>();
        if (persistedMetadataAttempts is null) store.SaveMetadataAttempts(_metadataRequestAttemptsUtc);

        var normalizedNip = NipValidator.IsValid(_settings.Nip) ? NipValidator.Normalize(_settings.Nip) : string.Empty;
        var stateChanged = State.BindToContext(normalizedNip);
        var now = DateTimeOffset.UtcNow;
        // Znacznik zakresu jest ważny tylko dla tego samego zapisu stanu.
        // Starsza wersja po udanej synchronizacji zmienia LastSuccessfulSyncUtc
        // i przycina historię, więc po powrocie do nowej wersji trzeba ją uzupełnić.
        if (store.LoadKsefHistoryCoverage() is { } coverage &&
            State.LastSuccessfulSyncUtc is { } lastSync &&
            coverage.LastSuccessfulSyncUtc == lastSync)
            _historyCoverageFromMonth = coverage.FromMonth;

        var hasExistingBaseline = State.PermanentStorageHwmDate is not null
                                  || State.LastSuccessfulSyncUtc is not null
                                  || State.Invoices.Count > 0;
        var legacyUpgrade = State.HistoryMonthsBack < VisibleHistoryMonthsBack;
        var coverageMissing = _historyCoverageFromMonth is not { } coveredFrom ||
                              coveredFrom > KsefHistoryWindow.GetOldestVisibleMonth(now);
        if (legacyUpgrade || hasExistingBaseline && coverageMissing)
        {
            // Po rozszerzeniu zakresu historii cofamy HWM. Inaczej istniejący
            // cache pobierałby wyłącznie nowe dokumenty i starsze miesiące
            // pozostałyby puste mimo dostępnej nawigacji i raportów.
            if (hasExistingBaseline && State.HistoricalBackfillBeforeIssueDate is null)
            {
                // Dokumenty sprzed znanego dotąd zakresu są historią, nie
                // nowością: nie dostaną etykiety NOWA ani powiadomienia.
                var previousMonthsBack = legacyUpgrade
                    ? Math.Max(1, State.HistoryMonthsBack)
                    : LegacyVisibleHistoryMonthsBack;
                State.HistoricalBackfillBeforeIssueDate =
                    KsefHistoryWindow.GetCurrentMonth(now).AddMonths(-previousMonthsBack);
            }
            // Wznowienie zapytania z węższego zakresu pominęłoby starsze miesiące,
            // a zatwierdzenie i tak uznałoby uzupełnianie za zakończone.
            if (State.MetadataCheckpoint is { } checkpoint && checkpoint.From > KsefHistoryWindow.GetQueryStart(now))
                State.MetadataCheckpoint = null;
            State.HistoryMonthsBack = VisibleHistoryMonthsBack;
            State.LastSuccessfulSyncUtc = null;
            State.LastMetadataSyncAttemptUtc = null;
            State.PermanentStorageHwmDate = null;
            _historyCoverageFromMonth = null;
            stateChanged = true;
            if (hasExistingBaseline)
                _log.Info("Synchronizacja", "Uzupełnianie historii faktur KSeF do 12 miesięcy. Starsze dokumenty nie będą oznaczone jako nowe.");
        }
        if (!stateChanged) return;
        try
        {
            store.SaveState(State);
        }
        catch (Exception exception)
        {
            // Stan w pamięci jest poprawny i zostanie zapisany przy synchronizacji.
            _log.Error("Pamięć lokalna", "Nie udało się zapisać lokalnego cache faktur podczas uruchamiania.", exception);
        }
    }

    private AppState State { get; }
    public bool IsSynchronizing => Volatile.Read(ref _isSynchronizing) != 0;
    public bool IsConfigured
    {
        get
        {
            lock (_configurationGate) return _settings.IsConfigured && !string.IsNullOrWhiteSpace(_token);
        }
    }
    // Ostatnia zakończona synchronizacja listy faktur nie powiodła się.
    // Przerwanie (zamykanie, zmiana ustawień) i lokalny limit zapytań nie
    // zmieniają tej flagi; kasuje ją dopiero udana synchronizacja.
    public bool LastSyncFailed => Volatile.Read(ref _lastSyncFailed) != 0;

    public bool NotificationsEnabled
    {
        get
        {
            lock (_configurationGate) return _settings.NotificationsEnabled;
        }
    }

    // Zapisany NIP lub token istnieje na dysku, ale ostatni odczyt się nie
    // powiódł (blokada pliku, błąd DPAPI). To nie jest brak konfiguracji:
    // interfejs nie powinien prosić o ponowne wpisanie danych, tylko ponowić
    // odczyt przez UpdateConfiguration().
    public bool ConfigurationUnreadable
    {
        get
        {
            lock (_configurationGate) return _configurationUnreadable;
        }
    }

    public DateTimeOffset? NextScheduledSyncUtc
    {
        get
        {
            lock (_scheduleGate) return _nextScheduledSyncUtc;
        }
    }

    public event EventHandler<AppStatusMessage>? StatusChanged;
    public event EventHandler? StateChanged;
    public event EventHandler<IReadOnlyList<StoredInvoice>>? NewInvoicesDiscovered;

    public void Start()
    {
        if (IsDisposed) return;
        if (!IsConfigured)
        {
            CancelScheduledSync();
            SetStatus(ConfigurationUnreadable
                ? "Nie udało się odczytać zapisanego NIP-u lub tokena KSeF. Dane nie zostały usunięte."
                : "Skonfiguruj NIP i token KSeF.", ConfigurationUnreadable ? StatusSeverity.Error : StatusSeverity.Information);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var sinceLast = GetLastSuccessfulSyncUtc() is { } last ? now - last : SyncInterval;
        // Po cofnięciu zegara systemowego nie odkładamy synchronizacji na wiele godzin.
        var due = sinceLast < TimeSpan.Zero || sinceLast >= SyncInterval
            ? TimeSpan.Zero
            : SyncInterval - sinceLast;
        Schedule(due);
    }

    // Po uśpieniu lub hibernacji timer nie liczy czasu snu, więc kolejne
    // sprawdzenie mogłoby się opóźnić o wiele godzin. Planujemy je od nowa.
    public void RescheduleAfterSystemResume()
    {
        if (IsDisposed || !IsConfigured || IsSynchronizing) return;
        DateTimeOffset? planned;
        lock (_scheduleGate) planned = _nextScheduledSyncUtc;
        if (planned is null) return;
        var due = planned.Value - DateTimeOffset.UtcNow;
        // Chwila na zestawienie połączenia sieciowego po wybudzeniu.
        Schedule(due < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : due);
    }

    public IReadOnlyList<StoredInvoice> GetInvoicesSnapshot()
    {
        lock (_stateGate) return State.Invoices.Values.Select(invoice => invoice.Snapshot()).ToList();
    }

    public bool TryGetInvoice(string ksefNumber, out StoredInvoice? invoice)
    {
        lock (_stateGate)
        {
            if (!State.Invoices.TryGetValue(ksefNumber, out var stored))
            {
                invoice = null;
                return false;
            }
            invoice = stored.Snapshot();
            return true;
        }
    }

    public DateTimeOffset? GetLastSuccessfulSyncUtc()
    {
        lock (_stateGate) return State.LastSuccessfulSyncUtc;
    }

    public void UpdateConfiguration()
    {
        // Po Dispose (np. aktualizacja z okna ustawień) token konfiguracji jest
        // już zwolniony — jego Cancel() rzuciłby wyjątek przy zamykaniu.
        if (IsDisposed) return;
        var newSettings = _store.LoadSettings(out var settingsUnreadable);
        var newToken = _store.LoadToken(out var tokenUnreadable);
        CancellationTokenSource? obsoleteConfiguration = null;
        bool connectionChanged;
        bool contextChanged;
        bool synchronizing;
        Task persistence = Task.CompletedTask;
        lock (_configurationGate)
        {
            // Dispose ustawia flagę przed wejściem do tej blokady, więc tu
            // wykrywamy też zamykanie rozpoczęte w trakcie odczytu plików.
            if (IsDisposed) return;
            // Chwilowo nieczytelny plik nie oznacza usunięcia konfiguracji.
            // Zachowujemy wtedy ostatnio poprawnie odczytaną wartość.
            if (settingsUnreadable) newSettings = _settings;
            if (tokenUnreadable) newToken = _token;
            _configurationUnreadable = (settingsUnreadable || tokenUnreadable) &&
                                       !(newSettings.IsConfigured && !string.IsNullOrWhiteSpace(newToken));
            if (settingsUnreadable || tokenUnreadable)
                _log.Warning("Synchronizacja", "Nie odczytano zapisanych ustawień KSeF. Zachowano poprzednią konfigurację.");
            var oldNip = NipValidator.Normalize(_settings.Nip);
            var newNip = NipValidator.Normalize(newSettings.Nip);
            connectionChanged = !string.Equals(oldNip, newNip, StringComparison.Ordinal)
                                || !string.Equals(_token, newToken, StringComparison.Ordinal)
                                || _settings.RequiresProductionToken != newSettings.RequiresProductionToken;
            contextChanged = !string.Equals(oldNip, newNip, StringComparison.Ordinal);
            _settings = newSettings;
            _token = newToken;
            synchronizing = IsSynchronizing;

            if (connectionChanged)
            {
                _configurationVersion++;
                obsoleteConfiguration = _configurationChanged;
                _configurationChanged = new CancellationTokenSource();
                if (!synchronizing)
                {
                    _client?.Dispose();
                    _client = null;
                    _clientConfigurationVersion = -1;
                }
            }

            if (contextChanged && !string.IsNullOrWhiteSpace(newNip))
            {
                lock (_stateGate)
                {
                    if (State.BindToContext(newNip))
                    {
                        _historyCoverageFromMonth = null;
                        persistence = _store.SaveStateAsync(State);
                    }
                }
            }
        }

        ObserveBackgroundPersistence(persistence);
        obsoleteConfiguration?.Cancel();
        obsoleteConfiguration?.Dispose();
        if (contextChanged) RaiseStateChanged();

        if (connectionChanged && synchronizing)
        {
            SetStatus("Ustawienia zapisane. Zostaną użyte po zakończeniu bieżącej synchronizacji.");
            return;
        }

        if (connectionChanged) Start();
        else if (settingsUnreadable || tokenUnreadable)
            SetStatus("Nie udało się odczytać zapisanych ustawień KSeF. Dane nie zostały usunięte — spróbuj ponownie za chwilę.", StatusSeverity.Error);
        else SetStatus("Ustawienia zapisane.");
    }

    public async Task RefreshNowAsync()
    {
        await SynchronizeAsync(manual: true, _shutdownToken).ConfigureAwait(false);
    }

    public async Task<StoredInvoice?> EnsureInvoiceXmlAsync(string ksefNumber, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ksefNumber)) throw new ArgumentException("Numer KSeF nie może być pusty.", nameof(ksefNumber));
        if (TryGetInvoice(ksefNumber, out var cached) && cached is not null && !string.IsNullOrWhiteSpace(cached.Xml))
            return cached;

        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        var operationToken = operationCancellation.Token;
        RegisterOperation(operationToken);

        var gateEntered = false;
        var configurationVersionAtStart = -1;
        var configurationToken = CancellationToken.None;
        CancellationTokenSource? linkedConfiguration = null;
        try
        {
            await _syncGate.WaitAsync(operationToken).ConfigureAwait(false);
            gateEntered = true;
            Volatile.Write(ref _isSynchronizing, 1);
            RaiseStateChanged();

            KsefApiClient client;
            lock (_configurationGate)
            {
                if (!_settings.IsConfigured || string.IsNullOrWhiteSpace(_token))
                    throw new InvalidOperationException("Brak poprawnego NIP-u lub produkcyjnego tokena KSeF.");

                configurationVersionAtStart = _configurationVersion;
                configurationToken = _configurationChanged.Token;
                if (_client is null || _clientConfigurationVersion != configurationVersionAtStart)
                {
                    _client?.Dispose();
                    _client = new KsefApiClient(
                        _settings,
                        _token,
                        metadataRequestReservation: ReserveMetadataRequestAsync,
                        invoiceRequestReservation: ReservePhysicalInvoiceRequestAsync);
                    _clientConfigurationVersion = configurationVersionAtStart;
                }
                client = _client;
            }

            linkedConfiguration = CancellationTokenSource.CreateLinkedTokenSource(operationToken, configurationToken);
            var downloadToken = linkedConfiguration.Token;
            var prepared = WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                if (!State.Invoices.TryGetValue(ksefNumber, out var invoice))
                    return (Invoice: (StoredInvoice?)null, RetryAtUtc: (DateTimeOffset?)null, Exists: false);
                if (!string.IsNullOrWhiteSpace(invoice.Xml))
                    return (Invoice: invoice.Snapshot(), RetryAtUtc: (DateTimeOffset?)null, Exists: true);
                return (Invoice: (StoredInvoice?)null, RetryAtUtc: ReserveInvoiceDownloadLocked(invoice), Exists: true);
            }, downloadToken);

            if (!prepared.Exists) return null;
            if (prepared.Invoice is not null) return prepared.Invoice;
            if (prepared.RetryAtUtc is { } retryAtUtc)
            {
                // Dla krótkiego odstępu technicznego czekamy w tej samej operacji,
                // aby seria otwartych okien nie przekroczyła 16 pobrań XML/min.
                var pacingDelay = retryAtUtc - DateTimeOffset.UtcNow;
                if (pacingDelay > TimeSpan.Zero && pacingDelay <= InvoiceDownloadInterval)
                {
                    await Task.Delay(pacingDelay, downloadToken).ConfigureAwait(false);
                    prepared = WithCurrentConfiguration(configurationVersionAtStart, () =>
                    {
                        if (!State.Invoices.TryGetValue(ksefNumber, out var invoice))
                            return (Invoice: (StoredInvoice?)null, RetryAtUtc: (DateTimeOffset?)null, Exists: false);
                        if (!string.IsNullOrWhiteSpace(invoice.Xml))
                            return (Invoice: invoice.Snapshot(), RetryAtUtc: (DateTimeOffset?)null, Exists: true);
                        return (Invoice: (StoredInvoice?)null, RetryAtUtc: ReserveInvoiceDownloadLocked(invoice), Exists: true);
                    }, downloadToken);
                    if (!prepared.Exists) return null;
                    if (prepared.Invoice is not null) return prepared.Invoice;
                }
                if (prepared.RetryAtUtc is { } remainingRetryAt) throw new InvoiceContentPendingException(remainingRetryAt);
            }

            SetStatus("Pobieranie pełnej treści faktury…");
            _log.Info("Pobieranie faktur", $"Rozpoczęto priorytetowe pobieranie treści faktury {ksefNumber}.");
            var xml = await client.DownloadInvoiceXmlAsync(ksefNumber, downloadToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(xml)) throw new InvalidDataException("KSeF zwrócił pustą treść faktury.");
            downloadToken.ThrowIfCancellationRequested();

            Task persistence = Task.CompletedTask;
            var refreshed = WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                if (!State.Invoices.TryGetValue(ksefNumber, out var invoice)) return null;
                invoice.Xml = xml;
                invoice.XmlDownloadFailureCount = 0;
                invoice.NextXmlDownloadAttemptUtc = null;
                persistence = _store.SaveStateAsync(State);
                return invoice.Snapshot();
            }, downloadToken);
            await persistence.ConfigureAwait(false);
            _log.Info("Pobieranie faktur", $"Zapisano pełną treść faktury {ksefNumber} w lokalnej pamięci.");
            SetStatus("Pełna treść faktury jest gotowa.");
            RaiseStateChanged();
            return refreshed;
        }
        catch (InvoiceContentPendingException exception)
        {
            _log.Info("Pobieranie faktur", $"Pobieranie pełnej treści wstrzymane do {exception.RetryAtUtc:O} z powodu lokalnego limitu.");
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _shutdownToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (configurationToken.IsCancellationRequested)
        {
            _log.Info("Pobieranie faktur", "Pobieranie pełnej treści przerwano z powodu zmiany ustawień.");
            throw;
        }
        catch (KsefApiException exception)
        {
            _log.Warning("Pobieranie faktur", "Nie udało się priorytetowo pobrać pełnej treści faktury.", exception);
            SetStatus(UserFacingErrors.ForSynchronization(exception), StatusSeverity.Error);
            RecordInvoiceXmlFailure(configurationVersionAtStart, ksefNumber, exception);
            if (exception.StatusCode == HttpStatusCode.TooManyRequests ||
                exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
            {
                RecordInvoiceDownloadBlock(configurationVersionAtStart, exception.RetryAfter);
                RecordApiBlock(exception.RetryAfter);
                Schedule(MaxDelay(SyncInterval, exception.RetryAfter));
            }
            throw;
        }
        catch (Exception exception)
        {
            _log.Error("Pobieranie faktur", "Nie udało się priorytetowo pobrać pełnej treści faktury.", exception);
            SetStatus("Nie udało się pobrać pełnych danych faktury. Spróbuj ponownie.", StatusSeverity.Error);
            throw;
        }
        finally
        {
            linkedConfiguration?.Dispose();
            if (gateEntered)
            {
                Volatile.Write(ref _isSynchronizing, 0);
                _syncGate.Release();
            }

            var configurationChanged = false;
            lock (_configurationGate)
            {
                configurationChanged = configurationVersionAtStart >= 0 &&
                                       configurationVersionAtStart != _configurationVersion;
                if ((configurationChanged || IsDisposed) &&
                    _clientConfigurationVersion == configurationVersionAtStart)
                {
                    _client?.Dispose();
                    _client = null;
                    _clientConfigurationVersion = -1;
                }
            }
            CompleteOperation();
            if (configurationChanged && !IsDisposed)
            {
                SetStatus("Zastosowano nowe ustawienia. Rozpoczynanie synchronizacji…");
                Start();
            }
            RaiseStateChanged();
        }
    }

    public void MarkViewed(string ksefNumber)
    {
        Task persistence;
        lock (_stateGate)
        {
            if (!State.Invoices.TryGetValue(ksefNumber, out var invoice)) return;
            if (invoice.ViewedAtUtc is not null) return;
            invoice.ViewedAtUtc = DateTimeOffset.UtcNow;
            persistence = _store.SaveStateAsync(State);
        }
        ObserveBackgroundPersistence(persistence);
        RaiseStateChanged();
    }

    public void MarkNotified(IEnumerable<string> ksefNumbers)
    {
        Task persistence;
        lock (_stateGate)
        {
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            foreach (var number in ksefNumbers)
                if (State.Invoices.TryGetValue(number, out var invoice) && invoice.NotifiedAtUtc is null)
                {
                    invoice.NotifiedAtUtc = now;
                    changed = true;
                }
            if (!changed) return;
            persistence = _store.SaveStateAsync(State);
        }
        ObserveBackgroundPersistence(persistence);
    }

    private async void TimerElapsed(object? state)
    {
        if (state is not long generation || !TryConsumeTimer(generation)) return;
        try
        {
            await SynchronizeAsync(manual: false, _shutdownToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            // Zamykanie aplikacji.
        }
        catch (Exception exception)
        {
            _log.Error("Synchronizacja", "Nieoczekiwany błąd automatycznej synchronizacji KSeF.", exception);
            SetStatus("Nie udało się odświeżyć faktur. Aplikacja spróbuje ponownie za 15 minut.", StatusSeverity.Error);
            if (!IsDisposed) Schedule(FailureRetryInterval);
        }
    }

    private async Task SynchronizeAsync(bool manual, CancellationToken cancellationToken)
    {
        bool entered;
        lock (_lifecycleGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDisposed) return;
            entered = _syncGate.Wait(0, cancellationToken);
            if (entered)
            {
                _activeOperations++;
                Volatile.Write(ref _isSynchronizing, 1);
            }
        }
        if (!entered)
        {
            if (manual) SetStatus("Synchronizacja już trwa.");
            else Schedule(BusyRetryInterval);
            return;
        }

        CancelTimerWithoutNotification();
        _log.Info("Synchronizacja", manual ? "Rozpoczęto ręczne odświeżanie faktur." : "Rozpoczęto automatyczne odświeżanie faktur.");
        RaiseStateChanged();
        var configurationVersionAtStart = -1;
        var configurationToken = CancellationToken.None;
        CancellationTokenSource? linkedCancellation = null;
        try
        {
            KsefApiClient client;
            lock (_configurationGate)
            {
                if (!_settings.IsConfigured || string.IsNullOrWhiteSpace(_token))
                    throw new InvalidOperationException("Brak poprawnego NIP-u lub produkcyjnego tokena KSeF.");

                configurationVersionAtStart = _configurationVersion;
                configurationToken = _configurationChanged.Token;
                if (_client is null || _clientConfigurationVersion != configurationVersionAtStart)
                {
                    _client?.Dispose();
                    _client = new KsefApiClient(
                        _settings,
                        _token,
                        metadataRequestReservation: ReserveMetadataRequestAsync,
                        invoiceRequestReservation: ReservePhysicalInvoiceRequestAsync);
                    _clientConfigurationVersion = configurationVersionAtStart;
                }
                client = _client;
            }
            linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, configurationToken);
            var syncToken = linkedCancellation.Token;
            Task blockClearPersistence = Task.CompletedTask;
            var apiRetryAt = WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                var now = DateTimeOffset.UtcNow;
                if (State.ApiBlockedUntilUtc is not { } blockedUntil) return (DateTimeOffset?)null;
                if (blockedUntil > now) return blockedUntil;
                State.ApiBlockedUntilUtc = null;
                blockClearPersistence = _store.SaveStateAsync(State);
                return null;
            }, syncToken);
            // Zapis wykonuje się poza blokadami, aby interfejs nie czekał na dysk.
            ObserveBackgroundPersistence(blockClearPersistence);
            if (apiRetryAt is { } retryAt)
            {
                var retryAfter = retryAt - DateTimeOffset.UtcNow;
                if (retryAfter < TimeSpan.Zero) retryAfter = TimeSpan.Zero;
                Schedule(MaxDelay(SyncInterval, retryAfter));
                if (manual)
                    throw new KsefApiException(
                        $"KSeF poprosił o przerwę w wysyłaniu zapytań. Spróbuj ponownie po {retryAt.ToLocalTime():HH:mm}.",
                        HttpStatusCode.TooManyRequests,
                        retryAfter: retryAfter);
                return;
            }
            EnsureApiRequestsAllowed();
            SetStatus("Łączenie z KSeF…");

            var queryPlan = WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                var savedHwm = State.PermanentStorageHwmDate;
                var initialFrom = GetInitialFromDate();
                var from = State.MetadataCheckpoint?.From ??
                    (savedHwm is { } hwm && hwm > initialFrom ? hwm : initialFrom);
                // Czas próby trzymamy tylko w pamięci: nikt go nie odczytuje,
                // a pełny zapis cache przy każdej synchronizacji blokował interfejs.
                State.LastMetadataSyncAttemptUtc = DateTimeOffset.UtcNow;
                return (From: from, UsesSavedHwm: savedHwm is not null && from == savedHwm,
                    Checkpoint: State.MetadataCheckpoint?.Snapshot());
            }, syncToken);
            Task SaveCheckpoint(MetadataQueryCheckpoint checkpoint) => WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                State.MetadataCheckpoint = checkpoint;
                SetStatus($"Pobieranie listy faktur: odebrano {checkpoint.Invoices.Count} dokumentów…");
                return _store.SaveStateAsync(State);
            }, syncToken);
            MetadataQueryResult result;
            var recoveredHwm = false;
            try
            {
                result = await client.QueryReceivedInvoicesAsync(queryPlan.From, syncToken,
                    queryPlan.Checkpoint, SaveCheckpoint).ConfigureAwait(false);
            }
            catch (KsefApiException exception) when ((queryPlan.UsesSavedHwm || queryPlan.Checkpoint is not null) && exception.HasErrorCode(21183))
            {
                // Rzadko serwer może uznać zapisany wcześniej HWM za późniejszy od
                // aktualnego punktu. Odbudowanie widocznego zakresu jest bezpieczne,
                // bo faktury są deduplikowane po numerze KSeF.
                SetStatus("Odtwarzanie punktu synchronizacji KSeF…");
                _log.Warning("Synchronizacja", "Zapisany punkt HWM został odrzucony. Odtwarzanie widocznego zakresu.", exception);
                WithCurrentConfiguration(configurationVersionAtStart, () => { State.MetadataCheckpoint = null; }, syncToken);
                result = await client.QueryReceivedInvoicesAsync(GetInitialFromDate(), syncToken,
                    saveCheckpoint: SaveCheckpoint).ConfigureAwait(false);
                recoveredHwm = true;
            }
            syncToken.ThrowIfCancellationRequested();

            // Metadane, HWM, czyszczenie zakresu i czas synchronizacji są jednym
            // atomowym zatwierdzeniem dla konkretnego NIP-u. Zmiana konfiguracji
            // nie może domieszać danych. Pełny zapis na dysk odbywa się już poza
            // blokadami, aby lista w oknie nie czekała na szyfrowanie i zapis pliku.
            var commitNow = DateTimeOffset.UtcNow;
            var fullRange = recoveredHwm || queryPlan.From <= KsefHistoryWindow.GetQueryStart(commitNow);
            Task commitPersistence = Task.CompletedTask;
            var commit = WithCurrentConfiguration(configurationVersionAtStart, () =>
            {
                var wasBackfill = State.HistoricalBackfillBeforeIssueDate is not null;
                // Pierwsze pobranie bez lokalnej historii (nowa instalacja, zmiana
                // NIP-u, odtworzony cache) nie może oznaczyć całego roku jako NOWA.
                var initialLoad = State.Invoices.Count == 0 &&
                                  State.PermanentStorageHwmDate is null &&
                                  State.LastSuccessfulSyncUtc is null &&
                                  !wasBackfill;
                var added = MergeMetadataLocked(result.Invoices, initialLoad, commitNow);
                var pruned = PruneInvoicesOutsideVisibleRangeLocked(commitNow);
                // Dokument odebrany w zakresie, ale wystawiony przed jego początkiem,
                // nie jest widoczny na liście, więc nie może być zgłoszony jako nowy.
                var hiddenAdded = added.Where(invoice => pruned.Contains(invoice.KsefNumber)).ToList();
                if (hiddenAdded.Count > 0)
                {
                    added.RemoveAll(invoice => pruned.Contains(invoice.KsefNumber));
                    _log.Info("Synchronizacja", $"Pominięto dokumenty wystawione przed widocznym zakresem historii: {string.Join(", ", hiddenAdded.Select(invoice => invoice.KsefNumber))}.");
                }
                // Zatwierdzone zapytanie rozpoczęte przed zapisanym HWM to pełne
                // odtworzenie zakresu (np. po odrzuceniu HWM przez KSeF), więc jego
                // HWM jest wiarygodny także wtedy, gdy jest wcześniejszy od zapisanego.
                if (recoveredHwm || State.PermanentStorageHwmDate is { } savedHwm && queryPlan.From < savedHwm)
                    State.PermanentStorageHwmDate = result.PermanentStorageHwmDate;
                else if (result.PermanentStorageHwmDate is { } hwm &&
                         (State.PermanentStorageHwmDate is null || hwm > State.PermanentStorageHwmDate))
                    State.PermanentStorageHwmDate = hwm;
                State.HistoricalBackfillBeforeIssueDate = null;
                State.MetadataCheckpoint = null;
                State.LastSuccessfulSyncUtc = commitNow;
                if (fullRange) _historyCoverageFromMonth = KsefHistoryWindow.GetOldestVisibleMonth(commitNow);
                commitPersistence = _store.SaveStateAsync(State);
                return (Added: added.Select(invoice => invoice.Snapshot()).ToList(),
                    Coverage: _historyCoverageFromMonth,
                    Backfill: wasBackfill);
            }, syncToken);
            await commitPersistence.ConfigureAwait(false);
            if (commit.Coverage is { } coveredMonth) TrySaveHistoryCoverage(new KsefHistoryCoverage(coveredMonth, commitNow));
            Volatile.Write(ref _lastSyncFailed, 0);
            RaiseStateChanged();

            // Pełny XML jest potrzebny dopiero do podglądu dokumentu. Pobieramy go
            // na kliknięcie faktury, więc automatyczne odświeżanie pozostaje lekkie
            // niezależnie od liczby dokumentów w rocznej historii.
            var newInvoices = commit.Added;
            var listStatus = newInvoices.Count == 0 ? "Brak nowych faktur." : $"Nowe faktury: {newInvoices.Count}.";
            if (commit.Backfill) listStatus = $"Uzupełniono historię faktur z ostatnich 12 miesięcy. {listStatus}";
            SetStatus($"{listStatus} Odświeżono {DateTime.Now:HH:mm}.");
            _log.Info("Synchronizacja", $"Zakończono odświeżanie. Nowe faktury: {newInvoices.Count}. Pełny XML jest pobierany dopiero po otwarciu faktury.");
            if (newInvoices.Count > 0) RaiseNewInvoicesDiscovered(newInvoices);
            Schedule(SyncInterval);
        }
        catch (KsefApiException exception) when (exception.IsLocalLimit)
        {
            // Własny, ostrożny limit aplikacji to nie błąd ani przerwa od KSeF.
            // Postęp jest zapisany w punkcie wznowienia, więc kolejna próba
            // dokończy pobieranie listy, gdy tylko limit się odnowi.
            var due = exception.RetryAfter is { } localDelay && localDelay > TimeSpan.Zero
                ? localDelay + TimeSpan.FromSeconds(5)
                : SyncInterval;
            var nextAttempt = DateTimeOffset.Now + due;
            _log.Info("Synchronizacja", $"Wykorzystano lokalny godzinowy limit zapytań o listę faktur. Kolejna próba o {nextAttempt:HH:mm}.");
            SetStatus($"Kolejna część listy faktur zostanie pobrana o {nextAttempt:HH:mm}.");
            Schedule(due);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetStatus("Synchronizacja zatrzymana.");
            _log.Info("Synchronizacja", "Synchronizacja została zatrzymana podczas zamykania aplikacji.");
        }
        catch (OperationCanceledException) when (configurationToken.IsCancellationRequested)
        {
            SetStatus("Synchronizacja została zatrzymana z powodu zmiany ustawień.");
            _log.Info("Synchronizacja", "Synchronizacja została zatrzymana z powodu zmiany ustawień.");
        }
        catch (KsefApiException exception)
        {
            _log.Error("Synchronizacja", "KSeF zwrócił błąd podczas odświeżania faktur.", exception);
            Volatile.Write(ref _lastSyncFailed, 1);
            SetStatus(UserFacingErrors.ForSynchronization(exception), StatusSeverity.Error);
            if (exception.StatusCode == HttpStatusCode.TooManyRequests ||
                exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
                RecordApiBlock(exception.RetryAfter);
            Schedule(MaxDelay(FailureRetryInterval, exception.RetryAfter));
            if (manual) throw;
        }
        catch (Exception exception)
        {
            _log.Error("Synchronizacja", "Nie udało się odświeżyć faktur.", exception);
            Volatile.Write(ref _lastSyncFailed, 1);
            SetStatus(UserFacingErrors.ForSynchronization(exception), StatusSeverity.Error);
            Schedule(FailureRetryInterval);
            if (manual) throw;
        }
        finally
        {
            linkedCancellation?.Dispose();
            lock (_lifecycleGate)
            {
                Volatile.Write(ref _isSynchronizing, 0);
                _syncGate.Release();
            }
            var configurationChanged = false;
            lock (_configurationGate)
            {
                configurationChanged = configurationVersionAtStart >= 0 && configurationVersionAtStart != _configurationVersion;
                if ((configurationChanged || IsDisposed) &&
                    _clientConfigurationVersion == configurationVersionAtStart)
                {
                    _client?.Dispose();
                    _client = null;
                    _clientConfigurationVersion = -1;
                }
            }
            CompleteOperation();
            if (configurationChanged && !IsDisposed)
            {
                SetStatus("Zastosowano nowe ustawienia. Rozpoczynanie synchronizacji…");
                Start();
            }
            RaiseStateChanged();
        }
    }

    private List<StoredInvoice> MergeMetadataLocked(IEnumerable<InvoiceMetadata> metadata, bool initialLoad, DateTimeOffset now)
    {
        var added = new List<StoredInvoice>();
        foreach (var item in metadata)
        {
            if (State.Invoices.TryGetValue(item.KsefNumber, out var existing))
            {
                existing.UpdateFrom(item);
                continue;
            }

            var invoice = new StoredInvoice
            {
                KsefNumber = item.KsefNumber,
                DiscoveredAtUtc = now
            };
            invoice.UpdateFrom(item);
            State.Invoices[item.KsefNumber] = invoice;
            // Uzupełniana historia i dokumenty z pierwszego pobrania są już
            // „znane”: bez etykiety NOWA i bez powiadomienia. Przy pierwszym
            // pobraniu nowością pozostaje to, co wpłynęło do KSeF w ostatniej dobie.
            var historical = State.HistoricalBackfillBeforeIssueDate is { } cutoff && item.IssueDate < cutoff ||
                             initialLoad && (item.PermanentStorageDate is not { } storedAt ||
                                             storedAt < now - InitialLoadNewInvoiceWindow);
            if (historical)
                invoice.ViewedAtUtc = now;
            else
                added.Add(invoice);
        }
        return added;
    }

    private HashSet<string> PruneInvoicesOutsideVisibleRangeLocked(DateTimeOffset now)
    {
        var oldestVisible = KsefHistoryWindow.GetOldestVisibleMonth(now);
        var obsolete = State.Invoices
            .Where(x => x.Value.IssueDate != DateOnly.MinValue && x.Value.IssueDate < oldestVisible)
            .Select(x => x.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var key in obsolete) State.Invoices.Remove(key);
        return obsolete;
    }

    private void TrySaveHistoryCoverage(KsefHistoryCoverage coverage)
    {
        try
        {
            _store.SaveKsefHistoryCoverage(coverage);
        }
        catch (Exception exception)
        {
            // Brak znacznika oznacza tylko jednorazowe ponowne uzupełnienie historii.
            _log.Warning("Pamięć lokalna", "Nie zapisano znacznika zakresu historii KSeF.", exception);
        }
    }

    private DateTimeOffset? ReserveInvoiceDownloadLocked(StoredInvoice invoice, bool reserve = false)
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? retryAt = invoice.NextXmlDownloadAttemptUtc is { } invoiceRetryAt && invoiceRetryAt > now
            ? invoiceRetryAt
            : null;
        if (State.ApiBlockedUntilUtc is { } apiBlockedUntil && apiBlockedUntil > now &&
            (retryAt is null || apiBlockedUntil > retryAt))
            retryAt = apiBlockedUntil;
        if (State.InvoiceDownloadBlockedUntilUtc is { } blockedUntilUtc)
        {
            if (blockedUntilUtc > now && (retryAt is null || blockedUntilUtc > retryAt))
                retryAt = blockedUntilUtc;
            else if (blockedUntilUtc <= now)
                State.InvoiceDownloadBlockedUntilUtc = null;
        }
        var windowStart = now.AddHours(-1);
        var futureLimit = now.AddMinutes(5);
        State.InvoiceDownloadAttemptsUtc.RemoveAll(x => x <= windowStart || x > futureLimit);
        if (State.InvoiceDownloadAttemptsUtc.Count >= MaxInvoiceDownloadsPerHour)
        {
            var limitRetryAt = State.InvoiceDownloadAttemptsUtc.Min().AddHours(1).AddSeconds(1);
            if (retryAt is null || limitRetryAt > retryAt) retryAt = limitRetryAt;
        }
        if (GetInvoiceDownloadPacingRetryAtLocked(now) is { } pacingRetryAt &&
            (retryAt is null || pacingRetryAt > retryAt))
            retryAt = pacingRetryAt;

        if (retryAt is not null) return retryAt;

        if (!reserve) return null;
        State.InvoiceDownloadAttemptsUtc.Add(now);
        State.LastInvoiceDownloadAttemptUtc = now;
        _store.SaveDownloadAttempts(State.InvoiceDownloadAttemptsUtc);
        return null;
    }

    private async Task ReservePhysicalInvoiceRequestAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset? retryAt;
            lock (_stateGate) retryAt = ReserveInvoiceDownloadLocked(new StoredInvoice(), reserve: true);
            if (retryAt is null) return;
            var delay = retryAt.Value - DateTimeOffset.UtcNow;
            if (delay > InvoiceDownloadInterval) throw new InvoiceContentPendingException(retryAt.Value);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private DateTimeOffset? GetInvoiceDownloadPacingRetryAtLocked(DateTimeOffset now)
    {
        if (State.LastInvoiceDownloadAttemptUtc is not { } lastAttempt) return null;
        if (lastAttempt > now.AddMinutes(5) || lastAttempt < now.AddHours(-1))
        {
            State.LastInvoiceDownloadAttemptUtc = null;
            return null;
        }
        var retryAt = lastAttempt + InvoiceDownloadInterval;
        return retryAt > now ? retryAt : null;
    }

    private void RecordInvoiceXmlFailure(int configurationVersion, string ksefNumber, KsefApiException exception)
    {
        if (configurationVersion < 0) return;
        Task persistence = Task.CompletedTask;
        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion) return;
            lock (_stateGate)
            {
                if (!State.Invoices.TryGetValue(ksefNumber, out var invoice) ||
                    !string.IsNullOrWhiteSpace(invoice.Xml)) return;
                invoice.XmlDownloadFailureCount = Math.Min(invoice.XmlDownloadFailureCount + 1, 1000);
                // Odroczenie konkretnej faktury ma sens tylko dla błędu dokumentu
                // (400/404) lub jawnego Retry-After. Chwilowa awaria (5xx, 401,
                // przekroczony czas) nie może blokować przycisku „Spróbuj ponownie”
                // na 15 minut; ochronę endpointu zapewniają limity globalne.
                var documentError = exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound;
                var serverDelay = exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero;
                invoice.NextXmlDownloadAttemptUtc = documentError || serverDelay
                    ? DateTimeOffset.UtcNow + KsefXmlDownloadPolicy.GetRetryDelay(
                        invoice.XmlDownloadFailureCount,
                        exception.StatusCode,
                        exception.RetryAfter)
                    : null;
                persistence = _store.SaveStateAsync(State);
            }
        }
        ObserveBackgroundPersistence(persistence);
    }

    private void RecordInvoiceDownloadBlock(int configurationVersion, TimeSpan? retryAfter)
    {
        if (configurationVersion < 0) return;
        var delay = retryAfter is { } serverDelay && serverDelay > TimeSpan.Zero
            ? serverDelay
            : SyncInterval;
        var blockedUntilUtc = DateTimeOffset.UtcNow + delay;
        Task persistence = Task.CompletedTask;
        lock (_configurationGate)
        {
            if (configurationVersion != _configurationVersion) return;
            lock (_stateGate)
            {
                if (State.InvoiceDownloadBlockedUntilUtc is null ||
                    blockedUntilUtc > State.InvoiceDownloadBlockedUntilUtc)
                {
                    State.InvoiceDownloadBlockedUntilUtc = blockedUntilUtc;
                    persistence = _store.SaveStateAsync(State);
                }
            }
        }
        ObserveBackgroundPersistence(persistence);
    }

    private void RecordApiBlock(TimeSpan? retryAfter)
    {
        try
        {
            var delay = retryAfter is { } serverDelay && serverDelay > TimeSpan.Zero
                ? serverDelay
                : SyncInterval;
            var blockedUntilUtc = DateTimeOffset.UtcNow + delay;
            Task persistence = Task.CompletedTask;
            lock (_stateGate)
            {
                if (State.ApiBlockedUntilUtc is null || blockedUntilUtc > State.ApiBlockedUntilUtc)
                {
                    State.ApiBlockedUntilUtc = blockedUntilUtc;
                    persistence = _store.SaveStateAsync(State);
                }
            }
            ObserveBackgroundPersistence(persistence);
        }
        catch (Exception exception)
        {
            _log.Error("Synchronizacja", "Nie udało się zapisać czasu blokady API KSeF.", exception);
        }
    }

    private void RegisterOperation(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDisposed) throw new OperationCanceledException("Aplikacja jest zamykana.", cancellationToken);
            _activeOperations++;
        }
    }

    internal async Task ReserveMetadataRequestAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan delay;
            lock (_stateGate)
            {
                var now = DateTimeOffset.UtcNow;
                ThrowIfApiBlockedLocked(now);
                ThrowIfMetadataBudgetExhaustedLocked(now);

                var latestAttempt = _metadataRequestAttemptsUtc.Count == 0
                    ? (DateTimeOffset?)null
                    : _metadataRequestAttemptsUtc.Max();
                var nextAllowedUtc = latestAttempt is { } latest
                    ? latest + MetadataRequestInterval
                    : now;
                delay = nextAllowedUtc - now;
                if (delay <= TimeSpan.Zero)
                {
                    _metadataRequestAttemptsUtc.Add(now);
                    _store.SaveMetadataAttempts(_metadataRequestAttemptsUtc);
                    return;
                }
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    internal void EnsureApiRequestsAllowed()
    {
        lock (_stateGate)
        {
            var now = DateTimeOffset.UtcNow;
            ThrowIfApiBlockedLocked(now);
            ThrowIfMetadataBudgetExhaustedLocked(now);
        }
    }

    internal void RecordApiCooldown(KsefApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // Lokalny limit aplikacji nie jest przerwą zleconą przez KSeF i nie może
        // blokować pobierania treści faktur.
        if (exception.IsLocalLimit) return;
        if (exception.StatusCode == HttpStatusCode.TooManyRequests ||
            exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
            RecordApiBlock(exception.RetryAfter);
    }

    private void ThrowIfApiBlockedLocked(DateTimeOffset now)
    {
        if (State.ApiBlockedUntilUtc is not { } blockedUntilUtc) return;
        if (blockedUntilUtc <= now)
        {
            State.ApiBlockedUntilUtc = null;
            return;
        }

        throw new KsefApiException(
            $"KSeF poprosił o przerwę w wysyłaniu zapytań do {blockedUntilUtc:O}.",
            HttpStatusCode.TooManyRequests,
            retryAfter: blockedUntilUtc - now);
    }

    private void ThrowIfMetadataBudgetExhaustedLocked(DateTimeOffset now)
    {
        var windowStart = now.AddHours(-1);
        var futureLimit = now.AddMinutes(5);
        _metadataRequestAttemptsUtc.RemoveAll(attempt => attempt <= windowStart || attempt > futureLimit);
        if (_metadataRequestAttemptsUtc.Count < MaxMetadataRequestsPerHour) return;

        var retryAtUtc = _metadataRequestAttemptsUtc.Min().AddHours(1).AddSeconds(1);
        var retryAfter = retryAtUtc - now;
        if (retryAfter < TimeSpan.Zero) retryAfter = TimeSpan.Zero;
        throw new KsefApiException(
            "Aplikacja wykorzystała bezpieczny godzinowy limit zapytań o listę faktur.",
            HttpStatusCode.TooManyRequests,
            retryAfter: retryAfter)
        {
            IsLocalLimit = true
        };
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

    private T WithCurrentConfiguration<T>(int configurationVersion, Func<T> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_configurationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (configurationVersion != _configurationVersion)
                throw new OperationCanceledException("Konfiguracja KSeF zmieniła się podczas synchronizacji.", cancellationToken);
            lock (_stateGate) return action();
        }
    }

    private void WithCurrentConfiguration(int configurationVersion, Action action, CancellationToken cancellationToken) =>
        WithCurrentConfiguration(configurationVersion, () =>
        {
            action();
            return true;
        }, cancellationToken);

    private static TimeSpan MaxDelay(TimeSpan minimum, TimeSpan? candidate) =>
        candidate is { } delay && delay > minimum ? delay : minimum;

    private static DateTimeOffset GetInitialFromDate() => KsefHistoryWindow.GetQueryStart(DateTimeOffset.UtcNow);

    private void Schedule(TimeSpan due)
    {
        if (IsDisposed || _shutdownToken.IsCancellationRequested) return;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > MaximumTimerDue) due = MaximumTimerDue;
        lock (_scheduleGate)
        {
            if (IsDisposed || _shutdownToken.IsCancellationRequested) return;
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
                _log.Warning("Interfejs", "Odbiorca zmiany stanu synchronizacji KSeF zgłosił błąd.", exception);
            }
        }
    }

    private void RaiseNewInvoicesDiscovered(IReadOnlyList<StoredInvoice> invoices)
    {
        var handlers = NewInvoicesDiscovered;
        if (handlers is null) return;
        foreach (EventHandler<IReadOnlyList<StoredInvoice>> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, invoices);
            }
            catch (Exception exception)
            {
                _log.Warning("Interfejs", "Odbiorca powiadomienia o nowych fakturach zgłosił błąd.", exception);
            }
        }
    }

    private void SetStatus(string status, StatusSeverity severity = StatusSeverity.Information)
    {
        var handlers = StatusChanged;
        if (handlers is null) return;
        var message = new AppStatusMessage(status, severity);
        foreach (EventHandler<AppStatusMessage> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, message);
            }
            catch (Exception exception)
            {
                _log.Warning("Interfejs", "Odbiorca komunikatu synchronizacji KSeF zgłosił błąd.", exception);
            }
        }
    }

    private void ObserveBackgroundPersistence(Task persistence)
    {
        _ = persistence.ContinueWith(
            failed =>
            {
                var exception = failed.Exception?.GetBaseException() ?? new IOException("Nieznany błąd zapisu lokalnego stanu.");
                _log.Error("Pamięć lokalna", "Nie udało się zapisać lokalnego stanu aplikacji.", exception);
                SetStatus(UserFacingErrors.ForSynchronization(exception), StatusSeverity.Error);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        }
        _shutdown.Cancel();
        CancelTimerWithoutNotification();
        lock (_configurationGate)
        {
            _configurationChanged.Cancel();
            if (!IsSynchronizing)
            {
                _client?.Dispose();
                _client = null;
            }
        }
        try
        {
            _store.FlushStateWrites();
        }
        catch (Exception exception)
        {
            _log.Error("Pamięć lokalna", "Nie udało się dokończyć zapisu przy zamykaniu aplikacji.", exception);
            SetStatus(UserFacingErrors.ForSynchronization(exception), StatusSeverity.Error);
        }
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

    // Pierwszy miesiąc, od którego lokalny cache zawiera wszystkie faktury KSeF.
    // Raporty nie mogą traktować miesięcy przed nim jako „zero kosztów”.
    // null: KSeF nieskonfigurowany albo jeszcze nigdy nie zsynchronizowany.
    public DateOnly? GetCostCoverageFromMonth()
    {
        // Konfigurację czytamy przed _stateGate: inne ścieżki blokują
        // _configurationGate, a potem _stateGate.
        if (!IsConfigured) return null;
        var oldestVisible = KsefHistoryWindow.GetOldestVisibleMonth(DateTimeOffset.UtcNow);
        DateOnly? coveredFrom;
        lock (_stateGate)
        {
            if (State.LastSuccessfulSyncUtc is not null)
                coveredFrom = _historyCoverageFromMonth;
            else
                // Trwa uzupełnianie historii po aktualizacji: kompletny jest tylko
                // zakres pobrany wcześniej, czyli miesiące od granicy uzupełniania.
                coveredFrom = State.HistoricalBackfillBeforeIssueDate is { } cutoff
                    ? new DateOnly(cutoff.Year, cutoff.Month, 1)
                    : null;
        }
        // Faktury starsze niż widoczny zakres są przycinane z cache.
        return coveredFrom is { } month ? (month < oldestVisible ? oldestVisible : month) : null;
    }
}

// Jedno źródło granic widocznej historii KSeF liczonych w czasie polskim.
// Zapytanie, przycinanie cache i nawigacja po miesiącach nie mogą się rozjechać
// na komputerze z inną strefą czasową ani tuż po północy na przełomie miesiąca.
internal static class KsefHistoryWindow
{
    public static DateOnly GetCurrentMonth(DateTimeOffset utcNow)
    {
        var today = MyDrDailySchedule.GetWarsawDate(utcNow);
        return new DateOnly(today.Year, today.Month, 1);
    }

    public static DateOnly GetOldestVisibleMonth(DateTimeOffset utcNow) =>
        GetCurrentMonth(utcNow).AddMonths(-SynchronizationService.VisibleHistoryMonthsBack);

    public static DateTimeOffset GetQueryStart(DateTimeOffset utcNow)
    {
        var local = GetOldestVisibleMonth(utcNow).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, MyDrDailySchedule.WarsawTimeZone.GetUtcOffset(local));
    }
}
