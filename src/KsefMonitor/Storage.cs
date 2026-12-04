using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

internal static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KSeF Monitor");

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string WindowPlacementFile => Path.Combine(Root, "window.json");
    public static string ReportSettingsFile => Path.Combine(Root, "report-settings.json");
    // Koszty własne spoza KSeF (ZUS, podatki…) wpisane ręcznie w raportach.
    public static string ManualCostsFile => Path.Combine(Root, "manual-costs.json");
    public static string StateFile => Path.Combine(Root, "invoices.dat");
    public static string TokenFile => Path.Combine(Root, "credential.dat");
    public static string DownloadRateFile => Path.Combine(Root, "download-rate.dat");
    public static string MetadataRateFile => Path.Combine(Root, "metadata-rate.dat");
    public static string MyDrCredentialsFile => Path.Combine(Root, "mydr-credentials.dat");
    public static string MyDrStateFile => Path.Combine(Root, "mydr-state.dat");
    // Niesekretny licznik zapytań MyDR w bieżącym miesiącu (bez DPAPI: nie
    // zawiera danych konta, a musi być czytelny także po zmianie poświadczeń).
    public static string MyDrUsageFile => Path.Combine(Root, "mydr-usage.json");
    public static string KsefHistoryCoverageFile => Path.Combine(Root, "ksef-history.json");
    public static string LogFile => Path.Combine(Root, "app.log");
    public static string UpdateFailureFile => Path.Combine(Root, "update-failure.txt");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
    }
}

[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Granica odczytu danych musi odzyskać kopię lub uruchomić aplikację z pustym stanem zamiast zakończyć proces.")]
internal sealed class AppStore
{
    private const string MyDrCredentialsProtectionPurpose = "mydr-credentials/v1";
    private const string MyDrStateProtectionPurpose = "mydr-state/v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
    // Duże zaszyfrowane pliki stanu zapisujemy bez wcięć: krótszy zapis pod
    // blokadą, a odczyt (również przez starsze wersje) pozostaje bez zmian.
    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonOptions) { WriteIndented = false };

    private readonly object _gate = new();
    private readonly object _stateQueueGate = new();
    private Task _stateWriteTail = Task.CompletedTask;
    private string? _loadWarning;
    private bool _stateWritesBlocked;

    public AppStore(ApplicationLog log) => Log = log;

    public ApplicationLog Log { get; }

    public WindowPlacement? LoadWindowPlacement()
    {
        try
        {
            lock (_gate) return File.Exists(AppPaths.WindowPlacementFile)
                ? JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(AppPaths.WindowPlacementFile), JsonOptions) : null;
        }
        catch (Exception exception)
        {
            Log.Warning("Okno", "Nie odczytano poprzedniej pozycji okna.", exception);
            return null;
        }
    }

    public void SaveWindowPlacement(WindowPlacement placement)
    {
        try
        {
            lock (_gate) AtomicWrite(AppPaths.WindowPlacementFile, JsonSerializer.SerializeToUtf8Bytes(placement, JsonOptions));
        }
        catch (Exception exception) { Log.Warning("Okno", "Nie zapisano pozycji okna.", exception); }
    }

    public ReportSettings LoadReportSettings()
    {
        try
        {
            lock (_gate)
            {
                if (!FileOrBackupExists(AppPaths.ReportSettingsFile)) return new ReportSettings();
                var settings = ReadTextWithBackup(AppPaths.ReportSettingsFile, "ustawień raportów",
                    json => JsonSerializer.Deserialize<ReportSettings>(json, JsonOptions) ?? new ReportSettings());
                settings.NormalizeAfterLoad();
                return settings;
            }
        }
        catch (Exception exception)
        {
            Log.Warning("Raporty", "Nie odczytano ustawień raportów. Użyto ustawień domyślnych.", exception);
            return new ReportSettings();
        }
    }

    public void SaveReportSettings(ReportSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate) AtomicWrite(AppPaths.ReportSettingsFile, JsonSerializer.SerializeToUtf8Bytes(settings.Snapshot(), JsonOptions));
    }

    // Koszty własne to jedyne dane wpisywane ręcznie, więc pliku, którego nie da
    // się odczytać, nigdy nie nadpisujemy: uszkodzony odkładamy obok, a przy
    // chwilowej blokadzie (albo nieudanym odłożeniu) blokujemy edycję.
    public ManualCostsLoadResult LoadManualCosts()
    {
        lock (_gate)
        {
            var path = AppPaths.ManualCostsFile;
            try
            {
                if (!FileOrBackupExists(path)) return new ManualCostsLoadResult([], true, null);
                var data = ReadTextWithBackup(path, "kosztów własnych", ManualCosts.Deserialize,
                    allowBackupWhenPrimaryLocked: false);
                if (data.Skipped == 0) return new ManualCostsLoadResult(data.Costs, true, null);
                var copy = KeepManualCostsAsideLocked(move: false);
                if (copy is not null)
                {
                    // Pominięte wpisy są już w kopii; zapis oczyszczonej listy sprawia,
                    // że ostrzeżenie i kolejne kopie nie wracają przy każdym starcie.
                    try { AtomicWrite(path, ManualCosts.Serialize(data.Costs)); }
                    catch (Exception exception) { Log.Warning("Raporty", "Nie zapisano oczyszczonej listy kosztów własnych.", exception); }
                }
                Log.Warning("Raporty", $"Pominięto nieprawidłowe wpisy kosztów własnych: {data.Skipped}." +
                    (copy is null ? " Nie udało się zachować kopii pliku." : $" Kopię pliku zachowano jako {Path.GetFileName(copy)}."));
                return copy is null
                    ? new ManualCostsLoadResult(data.Costs, false,
                        "Część zapisanych kosztów własnych jest nieprawidłowa. Edycja jest zablokowana, aby nie nadpisać pliku.")
                    : new ManualCostsLoadResult(data.Costs, true,
                        $"Pominięto nieprawidłowe koszty własne ({data.Skipped}). Kopię pliku zachowano jako {Path.GetFileName(copy)}.");
            }
            catch (Exception exception) when (IsPermanentReadFailure(exception))
            {
                var aside = KeepManualCostsAsideLocked(move: true);
                Log.Warning("Raporty", aside is null
                    ? "Nie odczytano kosztów własnych i nie udało się odłożyć uszkodzonego pliku."
                    : $"Uszkodzony plik kosztów własnych odłożono jako {Path.GetFileName(aside)}.", exception);
                return aside is null
                    ? new ManualCostsLoadResult([], false,
                        "Nie udało się odczytać kosztów własnych. Edycja jest zablokowana, aby nie nadpisać pliku.")
                    : new ManualCostsLoadResult([], true,
                        $"Plik kosztów własnych był uszkodzony — odłożono go jako {Path.GetFileName(aside)}. Wpisz koszty ponownie albo przywróć plik.");
            }
            catch (Exception exception)
            {
                Log.Warning("Raporty", "Plik kosztów własnych jest chwilowo niedostępny.", exception);
                return new ManualCostsLoadResult([], false,
                    "Plik kosztów własnych jest chwilowo niedostępny. Edycja jest zablokowana — spróbuj ponownie za chwilę.");
            }
        }
    }

    public void SaveManualCosts(IEnumerable<ManualCost> costs)
    {
        ArgumentNullException.ThrowIfNull(costs);
        var bytes = ManualCosts.Serialize(costs);
        lock (_gate) AtomicWrite(AppPaths.ManualCostsFile, bytes);
    }

    // Zwraca ścieżkę odłożonego pliku głównego (albo .bak, gdy głównego brak);
    // null, gdy nie udało się go zachować.
    private string? KeepManualCostsAsideLocked(bool move)
    {
        var path = AppPaths.ManualCostsFile;
        var suffix = ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        try
        {
            string? kept = null;
            if (File.Exists(path))
            {
                kept = path + suffix;
                if (move) File.Move(path, kept, overwrite: true);
                else File.Copy(path, kept, overwrite: true);
            }
            // Przy odczycie z pominięciem wpisów kopia .bak jest wkrótce
            // zastępowana plikiem głównym, więc odkładamy ją tylko przy przenoszeniu.
            if (move && File.Exists(path + ".bak"))
            {
                File.Move(path + ".bak", path + ".bak" + suffix, overwrite: true);
                kept ??= path + ".bak" + suffix;
            }
            return kept;
        }
        catch (Exception exception)
        {
            Log.Warning("Raporty", "Nie udało się odłożyć pliku kosztów własnych.", exception);
            return null;
        }
    }

    public string? ConsumeLoadWarning()
    {
        lock (_gate)
        {
            var warning = _loadWarning;
            _loadWarning = null;
            return warning;
        }
    }

    public AppSettings LoadSettings() => LoadSettings(out _);

    // unreadable = plik istnieje, ale nie dał się odczytać. Pozwala odróżnić
    // chwilową awarię odczytu od braku konfiguracji (np. tuż po aktualizacji).
    public AppSettings LoadSettings(out bool unreadable)
    {
        unreadable = false;
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.SettingsFile)) return new AppSettings();
                // Przy chwilowej blokadzie nie sięgamy po .bak: po zmianie NIP-u
                // zawiera poprzedni NIP. Wywołujący zachowa ostatnią dobrą wartość.
                return ReadTextWithBackup(AppPaths.SettingsFile, "ustawień", DeserializeSettings,
                    allowBackupWhenPrimaryLocked: false);
            }
            catch (Exception exception)
            {
                unreadable = true;
                RecordLoadWarning("Nie udało się odczytać pliku ustawień (settings.json). Zapisane dane nie zostały usunięte.", exception);
                return new AppSettings();
            }
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_gate)
        {
            AtomicWrite(AppPaths.SettingsFile, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, JsonOptions)));
        }
    }

    public AppState LoadState() => LoadState(out _);

    public AppState LoadState(out bool unreadable)
    {
        unreadable = false;
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.StateFile)) return new AppState();
                return ReadProtectedWithBackup(AppPaths.StateFile, "lokalnego cache faktur", DeserializeState)
                       ?? new AppState();
            }
            catch (Exception exception)
            {
                unreadable = true;
                QuarantineUnreadableStateLocked(exception);
                return new AppState();
            }
        }
    }

    // Pusty stan po nieudanym odczycie nie może nadpisać jedynej kopii cache
    // (oznaczeń „przeczytana”, pobranych XML). Nieczytelne pliki odkładamy pod
    // inną nazwą; jeśli to się nie uda, wstrzymujemy zapis do restartu.
    private void QuarantineUnreadableStateLocked(Exception exception)
    {
        var suffix = ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        try
        {
            if (File.Exists(AppPaths.StateFile)) File.Move(AppPaths.StateFile, AppPaths.StateFile + suffix);
            if (File.Exists(AppPaths.StateFile + ".bak"))
                File.Move(AppPaths.StateFile + ".bak", AppPaths.StateFile + ".bak" + suffix);
            RecordLoadWarning(
                "Nie udało się odczytać lokalnego cache faktur. Plik zachowano jako kopię, a lista faktur zostanie pobrana ponownie z KSeF.",
                exception);
        }
        catch (Exception moveException)
        {
            _stateWritesBlocked = true;
            RecordLoadWarning(
                "Nie udało się odczytać lokalnego cache faktur. Do ponownego uruchomienia aplikacja nie zapisze go na dysku, aby nie nadpisać danych.",
                exception);
            Log.Warning("Pamięć lokalna", "Nie udało się odłożyć nieczytelnego cache faktur.", moveException);
        }
    }

    public void SaveState(AppState state)
    {
        SaveStateAsync(state).GetAwaiter().GetResult();
    }

    public Task SaveStateAsync(AppState state)
    {
        var snapshot = state.Snapshot();
        lock (_stateQueueGate)
        {
            _stateWriteTail = _stateWriteTail.ContinueWith(
                previous =>
                {
                    // Błąd wcześniejszego zapisu nie może zatrzymać nowszego stanu.
                    _ = previous.Exception;
                    SaveStateCore(snapshot);
                },
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                TaskScheduler.Default);
            return _stateWriteTail;
        }
    }

    public void FlushStateWrites()
    {
        Task pending;
        lock (_stateQueueGate) pending = _stateWriteTail;
        pending.GetAwaiter().GetResult();
    }

    private void SaveStateCore(AppState state)
    {
        lock (_gate)
        {
            if (_stateWritesBlocked) return;
            var clear = JsonSerializer.SerializeToUtf8Bytes(state, CompactJsonOptions);
            try
            {
                AtomicWrite(AppPaths.StateFile, WindowsDataProtection.Protect(clear));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
    }

    public string? LoadToken() => LoadToken(out _);

    public string? LoadToken(out bool unreadable)
    {
        unreadable = false;
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.TokenFile)) return null;
                // Przy chwilowej blokadzie nie sięgamy po .bak: po zmianie tokena
                // zawiera poprzedni (być może unieważniony) token KSeF.
                return ReadProtectedWithBackup(
                    AppPaths.TokenFile,
                    "tokena KSeF",
                    clear => Encoding.UTF8.GetString(clear),
                    allowBackupWhenPrimaryLocked: false);
            }
            catch (Exception exception)
            {
                unreadable = true;
                RecordLoadWarning("Nie udało się odczytać zapisanego tokena KSeF (credential.dat). Token nie został usunięty.", exception);
                return null;
            }
        }
    }

    public void SaveToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Token KSeF nie może być pusty.", nameof(token));
        lock (_gate)
        {
            var clear = Encoding.UTF8.GetBytes(token.Trim());
            try
            {
                AtomicWrite(AppPaths.TokenFile, WindowsDataProtection.Protect(clear));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
    }

    public List<DateTimeOffset>? LoadDownloadAttempts()
    {
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.DownloadRateFile)) return null;
                return ReadProtectedWithBackup(
                           AppPaths.DownloadRateFile,
                           "licznika pobierania",
                           clear => JsonSerializer.Deserialize<List<DateTimeOffset>>(clear, JsonOptions))
                       ?? new List<DateTimeOffset>();
            }
            catch (Exception exception)
            {
                RecordLoadWarning("Nie udało się odczytać licznika pobierania.", exception);
                return new List<DateTimeOffset>();
            }
        }
    }

    public void SaveDownloadAttempts(IReadOnlyList<DateTimeOffset> attempts)
    {
        lock (_gate)
        {
            var clear = JsonSerializer.SerializeToUtf8Bytes(attempts, JsonOptions);
            try
            {
                AtomicWrite(AppPaths.DownloadRateFile, WindowsDataProtection.Protect(clear));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
    }

    public List<DateTimeOffset>? LoadMetadataAttempts()
    {
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.MetadataRateFile)) return null;
                return ReadProtectedWithBackup(
                           AppPaths.MetadataRateFile,
                           "licznika zapytań o metadane",
                           clear => JsonSerializer.Deserialize<List<DateTimeOffset>>(clear, JsonOptions))
                       ?? new List<DateTimeOffset>();
            }
            catch (Exception exception)
            {
                RecordLoadWarning("Nie udało się odczytać licznika zapytań o metadane.", exception);
                return new List<DateTimeOffset>();
            }
        }
    }

    public void SaveMetadataAttempts(IReadOnlyList<DateTimeOffset> attempts)
    {
        lock (_gate)
        {
            var clear = JsonSerializer.SerializeToUtf8Bytes(attempts, JsonOptions);
            try
            {
                AtomicWrite(AppPaths.MetadataRateFile, WindowsDataProtection.Protect(clear));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
    }

    public void DeleteToken()
    {
        lock (_gate)
        {
            if (File.Exists(AppPaths.TokenFile)) File.Delete(AppPaths.TokenFile);
            if (File.Exists(AppPaths.TokenFile + ".bak")) File.Delete(AppPaths.TokenFile + ".bak");
            if (File.Exists(AppPaths.TokenFile + ".tmp")) File.Delete(AppPaths.TokenFile + ".tmp");
            if (File.Exists(AppPaths.TokenFile + ".corrupt")) File.Delete(AppPaths.TokenFile + ".corrupt");
        }
    }

    public MyDrCredentials? LoadMyDrCredentials() => LoadMyDrCredentials(out _);

    public MyDrCredentials? LoadMyDrCredentials(out bool unreadable)
    {
        unreadable = false;
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.MyDrCredentialsFile)) return null;
                // Przy chwilowej blokadzie pliku nie sięgamy po .bak: zawiera on
                // Refresh Token sprzed rotacji, który MyDR już unieważnił.
                return ReadProtectedWithBackup(
                    AppPaths.MyDrCredentialsFile,
                    "danych dostępowych MyDR",
                    DeserializeMyDrCredentials,
                    MyDrCredentialsProtectionPurpose,
                    allowBackupWhenPrimaryLocked: false);
            }
            catch (Exception exception)
            {
                unreadable = true;
                RecordLoadWarning("Nie udało się odczytać danych dostępowych MyDR.", exception);
                return null;
            }
        }
    }

    public void SaveMyDrCredentials(MyDrCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        credentials.NormalizeAfterLoad();
        if (!credentials.IsConfigured)
            throw new ArgumentException("Dane dostępowe MyDR są niekompletne.", nameof(credentials));

        lock (_gate)
        {
            var clear = JsonSerializer.SerializeToUtf8Bytes(credentials.Snapshot(), JsonOptions);
            try
            {
                AtomicWrite(
                    AppPaths.MyDrCredentialsFile,
                    WindowsDataProtection.Protect(clear, MyDrCredentialsProtectionPurpose));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
    }

    public bool TryReplaceMyDrCredentials(Guid expectedConnectionId, MyDrCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        lock (_gate)
        {
            var current = LoadMyDrCredentialsForReplace();
            if (current is null || current.ConnectionId != expectedConnectionId) return false;
            SaveMyDrCredentials(credentials);
            return true;
        }
    }

    // Zapis porównujący całą zawartość pliku: odłożony odnowiony token nie
    // może nadpisać danych, które użytkownik zapisał w międzyczasie.
    public bool TryReplaceMyDrCredentials(MyDrCredentials expectedCurrent, MyDrCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(expectedCurrent);
        ArgumentNullException.ThrowIfNull(credentials);
        lock (_gate)
        {
            var current = LoadMyDrCredentialsForReplace();
            if (!MyDrCredentialsMatch(current, expectedCurrent)) return false;
            SaveMyDrCredentials(credentials);
            return true;
        }
    }

    private MyDrCredentials? LoadMyDrCredentialsForReplace()
    {
        var current = LoadMyDrCredentials(out var unreadable);
        // Nieczytelny plik to nie zmiana ustawień. Wyjątek IO pozwala
        // wywołującemu zachować odnowiony token w pamięci i ponowić zapis.
        if (unreadable)
            throw new IOException("Nie udało się odczytać danych dostępowych MyDR przed zapisem odnowionego tokena.");
        return current;
    }

    internal static bool MyDrCredentialsMatch(MyDrCredentials? left, MyDrCredentials? right) =>
        left is not null && right is not null &&
        left.ConnectionId == right.ConnectionId &&
        string.Equals(left.ClientId, right.ClientId, StringComparison.Ordinal) &&
        string.Equals(left.ClientSecret, right.ClientSecret, StringComparison.Ordinal) &&
        string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal);

    public void DeleteMyDrCredentials()
    {
        lock (_gate)
        {
            DeleteFileAndRecoveryCopies(AppPaths.MyDrCredentialsFile);
        }
    }

    public MyDrState LoadMyDrState() => LoadMyDrState(out _);

    // unreadable = plik historii istnieje, ale chwilowo nie dał się odczytać.
    // Wywołujący nie może wtedy zapisywać ani podmieniać stanu, bo skasowałby
    // historię. Trwale uszkodzony plik (i jego .bak) odkładamy jak invoices.dat,
    // inaczej synchronizacja MyDR byłaby zablokowana na zawsze.
    public MyDrState LoadMyDrState(out bool unreadable)
    {
        unreadable = false;
        lock (_gate)
        {
            try
            {
                if (!FileOrBackupExists(AppPaths.MyDrStateFile)) return new MyDrState();
                return ReadProtectedWithBackup(
                           AppPaths.MyDrStateFile,
                           "lokalnego podsumowania MyDR",
                           DeserializeMyDrState,
                           MyDrStateProtectionPurpose)
                       ?? new MyDrState();
            }
            catch (Exception exception) when (IsPermanentReadFailure(exception) &&
                                              TryQuarantineUnreadableMyDrStateLocked(exception))
            {
                return new MyDrState();
            }
            catch (Exception exception)
            {
                unreadable = true;
                RecordLoadWarning("Nie udało się odczytać historii MyDR. Dane nie zostały usunięte.", exception);
                return new MyDrState();
            }
        }
    }

    private bool TryQuarantineUnreadableMyDrStateLocked(Exception exception)
    {
        var suffix = ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        try
        {
            if (File.Exists(AppPaths.MyDrStateFile)) File.Move(AppPaths.MyDrStateFile, AppPaths.MyDrStateFile + suffix);
            if (File.Exists(AppPaths.MyDrStateFile + ".bak"))
                File.Move(AppPaths.MyDrStateFile + ".bak", AppPaths.MyDrStateFile + ".bak" + suffix);
        }
        catch (Exception moveException)
        {
            // Bez odłożenia pliku pusty stan nie może go nadpisać. Odczyt
            // zostanie ponowiony przy kolejnej synchronizacji.
            Log.Warning("Pamięć lokalna", "Nie udało się odłożyć nieczytelnej historii MyDR.", moveException);
            return false;
        }

        RecordLoadWarning(
            "Nie udało się odczytać historii MyDR. Plik zachowano jako kopię. Obrót z ostatnich miesięcy zostanie " +
            "pobrany ponownie z MyDR; starsze miesiące można uzupełnić przyciskiem „Uzupełnij historię MyDR”.",
            exception);
        return true;
    }

    // Trwały błąd odczytu: uszkodzona zawartość lub odrzucenie danych/klucza
    // przez DPAPI (np. po resecie hasła Windows). Blokada pliku przez antywirusa
    // lub kopię zapasową (także samej kopii .bak), inne błędy DPAPI (np. usługa
    // LSA lub profil jeszcze niegotowe tuż po zalogowaniu) oraz brak DPAPI poza
    // Windows nie mogą odłożyć historii.
    internal static bool IsPermanentReadFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (IsTransientIoFailure(current) || IsTransientDataProtectionFailure(current) ||
                current is PlatformNotSupportedException)
                return false;
        return true;
    }

    private static bool IsTransientDataProtectionFailure(Exception exception) =>
        exception is DataProtectionException { IsDataOrKeyError: false };

    public void SaveMyDrState(MyDrState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var snapshot = state.Snapshot();
        var protectedBytes = ProtectMyDrStateSnapshot(snapshot);
        try
        {
            lock (_gate) AtomicWrite(AppPaths.MyDrStateFile, protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    // Zmiana konta musi usunąć również kopię zapasową poprzedniego konta.
    // Zwykły AtomicWrite zachowałby ją jako .bak mimo wyczyszczenia stanu głównego.
    public void ReplaceMyDrState(MyDrState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var snapshot = state.Snapshot();
        // Przygotowanie kompletnego zaszyfrowanego zapisu następuje zanim
        // dotkniemy plików poprzedniego konta.
        var protectedBytes = ProtectMyDrStateSnapshot(snapshot);
        try
        {
            lock (_gate) AtomicReplaceWithoutBackup(AppPaths.MyDrStateFile, protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static byte[] ProtectMyDrStateSnapshot(MyDrState snapshot)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(snapshot, CompactJsonOptions);
        try
        {
            return WindowsDataProtection.Protect(clear, MyDrStateProtectionPurpose);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static void DeleteFileAndRecoveryCopies(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
        if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
        // Kopia uszkodzonego pliku też zawiera (zaszyfrowane) dane konta.
        if (File.Exists(path + ".corrupt")) File.Delete(path + ".corrupt");
    }

    // Antywirus, indeksowanie lub kopia zapasowa potrafią na chwilę zablokować
    // plik tuż po starcie (np. po automatycznej aktualizacji). Krótkie ponowienia
    // chronią przed utratą zapisu odnowionego tokena i przed pozornym brakiem danych.
    private static readonly TimeSpan[] TransientIoRetryDelays =
    [
        TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(900)
    ];

    internal static T WithTransientIoRetry<T>(Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return operation();
            }
            catch (Exception exception) when (attempt < TransientIoRetryDelays.Length && IsTransientIoFailure(exception))
            {
                Thread.Sleep(TransientIoRetryDelays[attempt]);
            }
        }
    }

    private static void WithTransientIoRetry(Action operation) =>
        WithTransientIoRetry(() =>
        {
            operation();
            return true;
        });

    private static bool IsTransientIoFailure(Exception exception) =>
        exception is UnauthorizedAccessException ||
        exception is IOException and not FileNotFoundException and not DirectoryNotFoundException and not EndOfStreamException;

    private static void AtomicWrite(string path, byte[] bytes) =>
        WithTransientIoRetry(() => AtomicWriteCore(path, bytes));

    private static void AtomicWriteCore(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
                File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static void AtomicReplaceWithoutBackup(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            // Najpierw usuwamy backup poprzedniego konta. Jeśli to się nie uda,
            // stary plik główny pozostaje nietknięty i nowy stan nie jest udawany.
            if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
            if (File.Exists(path))
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // Statyczne deserializatory są wspólne dla odczytu z dysku i testów
    // zgodności formatów zapisanych przez starsze wersje aplikacji.
    internal static AppState DeserializeState(byte[] clear)
    {
        var state = JsonSerializer.Deserialize<AppState>(clear, JsonOptions)
                    ?? throw new InvalidDataException("Plik cache faktur nie zawiera danych.");
        state.NormalizeAfterLoad();
        return state;
    }

    internal static MyDrState DeserializeMyDrState(byte[] clear)
    {
        var state = JsonSerializer.Deserialize<MyDrState>(clear, JsonOptions)
                    ?? throw new InvalidDataException("Plik historii MyDR nie zawiera danych.");
        state.NormalizeAfterLoad();
        return state;
    }

    internal static MyDrCredentials DeserializeMyDrCredentials(byte[] clear)
    {
        var credentials = JsonSerializer.Deserialize<MyDrCredentials>(clear, JsonOptions)
                          ?? throw new InvalidDataException("Plik danych MyDR nie zawiera danych.");
        credentials.NormalizeAfterLoad();
        return credentials;
    }

    internal static AppSettings DeserializeSettings(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        settings.Nip ??= string.Empty;

        // Starsze wersje pozwalały wybrać TEST/DEMO. Po przejściu na wyłącznie produkcyjny
        // endpoint nie wolno automatycznie użyć tokena zapisanego dla innego środowiska.
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("Environment", out var environment) &&
            !string.Equals(environment.ToString(), "Production", StringComparison.OrdinalIgnoreCase))
            settings.RequiresProductionToken = true;
        return settings;
    }

    private T ReadTextWithBackup<T>(
        string path,
        string description,
        Func<string, T> deserialize,
        bool allowBackupWhenPrimaryLocked = true)
    {
        try
        {
            return deserialize(WithTransientIoRetry(() => File.ReadAllText(path)));
        }
        catch (Exception primaryException)
        {
            var backup = path + ".bak";
            if (!File.Exists(backup)) throw;
            if (!allowBackupWhenPrimaryLocked && IsTransientIoFailure(primaryException)) throw;
            T value;
            try
            {
                value = deserialize(WithTransientIoRetry(() => File.ReadAllText(backup)));
            }
            catch (Exception backupException) when (IsTransientIoFailure(backupException))
            {
                throw new IOException($"Kopia zapasowa pliku {description} jest chwilowo niedostępna.", primaryException);
            }
            catch
            {
                throw new InvalidDataException($"Uszkodzony plik {description} i jego kopia zapasowa.", primaryException);
            }
            CompleteBackupRecovery(path, backup, description, primaryException);
            return value;
        }
    }

    private T? ReadProtectedWithBackup<T>(
        string path,
        string description,
        Func<byte[], T?> deserialize,
        string? protectionPurpose = null,
        bool allowBackupWhenPrimaryLocked = true)
    {
        try
        {
            return ReadProtected(path, deserialize, protectionPurpose);
        }
        catch (Exception primaryException)
        {
            var backup = path + ".bak";
            if (!File.Exists(backup)) throw;
            if (!allowBackupWhenPrimaryLocked && IsTransientIoFailure(primaryException)) throw;
            T? value;
            try
            {
                value = ReadProtected(backup, deserialize, protectionPurpose);
            }
            catch (Exception backupException) when (IsTransientIoFailure(backupException) ||
                                                     IsTransientDataProtectionFailure(backupException))
            {
                // Zablokowana (a nie uszkodzona) kopia lub chwilowy błąd DPAPI:
                // błąd pozostaje chwilowy, aby nie odłożyć plików, które za chwilę
                // dadzą się odczytać.
                throw new IOException($"Kopia zapasowa pliku {description} jest chwilowo niedostępna.", primaryException);
            }
            catch
            {
                throw new InvalidDataException($"Uszkodzony plik {description} i jego kopia zapasowa.", primaryException);
            }
            CompleteBackupRecovery(path, backup, description, primaryException);
            return value;
        }
    }

    // Poprawnie odczytana kopia jest zwracana zawsze, nawet gdy nie uda się
    // jej przywrócić na miejsce pliku głównego. Plik zablokowany (a nie
    // uszkodzony) zostawiamy w spokoju, bo zwykle zawiera nowsze dane.
    private void CompleteBackupRecovery(string path, string backup, string description, Exception primaryException)
    {
        if (IsTransientIoFailure(primaryException))
        {
            RecordLoadWarning($"Plik {description} był chwilowo niedostępny. Użyto kopii zapasowej.", primaryException);
            return;
        }

        try
        {
            // Uszkodzony plik zachowujemy do diagnozy zamiast go nadpisywać.
            if (File.Exists(path)) File.Copy(path, path + ".corrupt", overwrite: true);
            File.Copy(backup, path, overwrite: true);
        }
        catch (Exception restoreException)
        {
            Log.Warning("Pamięć lokalna", $"Nie udało się przywrócić pliku {description} z kopii zapasowej.", restoreException);
        }
        RecordLoadWarning($"Odzyskano {description} z kopii zapasowej.", primaryException);
    }

    // Znacznik zakresu historii KSeF pobranej w całości. Celowo osobny plik:
    // zawiera chwilę ostatniej synchronizacji, więc po uruchomieniu starszej
    // wersji (która przycina historię) przestaje pasować do invoices.dat.
    public KsefHistoryCoverage? LoadKsefHistoryCoverage()
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(AppPaths.KsefHistoryCoverageFile)) return null;
                return JsonSerializer.Deserialize<KsefHistoryCoverage>(
                    WithTransientIoRetry(() => File.ReadAllText(AppPaths.KsefHistoryCoverageFile)), JsonOptions);
            }
        }
        catch (Exception exception)
        {
            Log.Warning("Pamięć lokalna", "Nie odczytano znacznika zakresu historii KSeF. Historia zostanie uzupełniona ponownie.", exception);
            return null;
        }
    }

    public void SaveKsefHistoryCoverage(KsefHistoryCoverage coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        lock (_gate)
        {
            if (_stateWritesBlocked) return;
            AtomicWrite(AppPaths.KsefHistoryCoverageFile, JsonSerializer.SerializeToUtf8Bytes(coverage, JsonOptions));
        }
    }

    private static T? ReadProtected<T>(string path, Func<byte[], T?> deserialize, string? protectionPurpose)
    {
        var encrypted = WithTransientIoRetry(() => File.ReadAllBytes(path));
        var clear = protectionPurpose is null
            ? WindowsDataProtection.Unprotect(encrypted)
            : WindowsDataProtection.Unprotect(encrypted, protectionPurpose);
        try
        {
            var value = deserialize(clear);
            return value is null
                ? throw new InvalidDataException("Chroniony plik nie zawiera oczekiwanych danych.")
                : value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private void RecordLoadWarning(string warning, Exception? exception = null)
    {
        _loadWarning = string.IsNullOrWhiteSpace(_loadWarning) ? warning : $"{_loadWarning} {warning}";
        Log.Warning("Pamięć lokalna", warning, exception);
    }

    private static bool FileOrBackupExists(string path) => File.Exists(path) || File.Exists(path + ".bak");

    // Odczyt licznika zapytań MyDR. Plik główny i .bak są czytane niezależnie,
    // a wygrywa nowszy odczyt: uszkodzenie jednego z nich nie zeruje licznika.
    // Brak plików albo uszkodzona treść bez poprawnej kopii = start od zera.
    // unreadable = plik istnieje, ale nie dał się przeczytać (blokada
    // antywirusa, uprawnienia), a druga kopia nie dała poprawnego licznika.
    // Wtedy NIE wolno zaczynać od zera: pierwszy zapis nadpisałby prawdziwy
    // licznik i jego kopię .bak.
    public MyDrRequestUsage? LoadMyDrRequestUsage(out bool unreadable)
    {
        lock (_gate)
        {
            MyDrRequestUsage? result = null;
            var anyReadFailure = false;
            foreach (var path in new[] { AppPaths.MyDrUsageFile, AppPaths.MyDrUsageFile + ".bak" })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var usage = MyDrRequestUsage.TryParse(WithTransientIoRetry(() => File.ReadAllText(path)));
                    if (usage is null)
                        Log.Warning("MyDR", "Plik licznika zapytań MyDR jest uszkodzony. Użyto kopii albo rozpoczęto od zera.");
                    result = MyDrRequestUsage.Newer(result, usage);
                }
                catch (Exception exception)
                {
                    anyReadFailure = true;
                    Log.Warning("MyDR", "Nie odczytano licznika zapytań MyDR.", exception);
                }
            }
            // Bez poprawnej kopii i z choć jednym plikiem nieodczytanym nie wiemy,
            // czy prawdziwy licznik nie jest wysoki — traktujemy go jako nieznany.
            unreadable = result is null && anyReadFailure;
            return result;
        }
    }

    public void SaveMyDrRequestUsage(MyDrRequestUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var bytes = usage.ToJsonBytes();
        lock (_gate) AtomicWrite(AppPaths.MyDrUsageFile, bytes);
    }

    // Pozwala odróżnić brak konfiguracji od chwilowo nieczytelnego pliku.
    public bool HasStoredToken() => FileOrBackupExists(AppPaths.TokenFile);
    public bool HasStoredMyDrCredentials() => FileOrBackupExists(AppPaths.MyDrCredentialsFile);
}

internal sealed record KsefHistoryCoverage(DateOnly FromMonth, DateTimeOffset LastSuccessfulSyncUtc);

// Kod błędu DPAPI odróżnia uszkodzone dane lub utracony klucz od chwilowej
// niedostępności DPAPI. Bazowy typ zostaje, bo wywołujący łapią
// InvalidOperationException, a komunikaty rozpoznają po słowie „DPAPI”.
internal sealed class DataProtectionException : InvalidOperationException
{
    private const int ErrorInvalidData = 13;
    private const int NteBadData = unchecked((int)0x80090005);
    private const int NteBadKeyState = unchecked((int)0x8009000B);

    public DataProtectionException(int nativeErrorCode)
        : base($"DPAPI zwróciło błąd {nativeErrorCode}.", new System.ComponentModel.Win32Exception(nativeErrorCode))
    {
        NativeErrorCode = nativeErrorCode;
    }

    public int NativeErrorCode { get; }

    // Tylko te kody oznaczają, że ten plik nigdy nie da się odszyfrować
    // (uszkodzony blob, inna entropia, klucz unieważniony resetem hasła).
    public bool IsDataOrKeyError => NativeErrorCode is ErrorInvalidData or NteBadData or NteBadKeyState;
}

internal static class WindowsDataProtection
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("KSeFMonitor/v1/current-user");

    public static byte[] Protect(byte[] clear) => Transform(clear, protect: true, Entropy);
    public static byte[] Unprotect(byte[] encrypted) => Transform(encrypted, protect: false, Entropy);

    public static byte[] Protect(byte[] clear, string purpose) =>
        Transform(clear, protect: true, CreatePurposeEntropy(purpose));

    public static byte[] Unprotect(byte[] encrypted, string purpose) =>
        Transform(encrypted, protect: false, CreatePurposeEntropy(purpose));

    private static byte[] Transform(byte[] input, bool protect, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Magazyn danych KSeF wymaga mechanizmu DPAPI systemu Windows.");

        using var inputBlob = DataBlob.FromBytes(input);
        using var entropyBlob = DataBlob.FromBytes(entropy);
        NativeBlob outputBlob = default;

        var success = protect
            ? CryptProtectData(ref inputBlob.Value, "KSeF Monitor", ref entropyBlob.Value, IntPtr.Zero, IntPtr.Zero,
                CryptProtectUiForbidden, ref outputBlob)
            : CryptUnprotectData(ref inputBlob.Value, IntPtr.Zero, ref entropyBlob.Value, IntPtr.Zero, IntPtr.Zero,
                CryptProtectUiForbidden, ref outputBlob);

        if (!success) throw new DataProtectionException(Marshal.GetLastWin32Error());

        try
        {
            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }

    private static byte[] CreatePurposeEntropy(string purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose))
            throw new ArgumentException("Cel ochrony danych nie może być pusty.", nameof(purpose));
        return Encoding.UTF8.GetBytes($"KSeFMonitor/v1/current-user/{purpose.Trim()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    private sealed class DataBlob : IDisposable
    {
        public NativeBlob Value;

        public static DataBlob FromBytes(byte[] bytes)
        {
            var blob = new DataBlob();
            blob.Value.cbData = bytes.Length;
            blob.Value.pbData = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, blob.Value.pbData, bytes.Length);
            return blob;
        }

        public void Dispose()
        {
            if (Value.pbData == IntPtr.Zero) return;
            for (var i = 0; i < Value.cbData; i++) Marshal.WriteByte(Value.pbData, i, 0);
            Marshal.FreeHGlobal(Value.pbData);
            Value.pbData = IntPtr.Zero;
        }
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref NativeBlob pDataIn,
        string szDataDescr,
        ref NativeBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref NativeBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref NativeBlob pDataIn,
        IntPtr ppszDataDescr,
        ref NativeBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref NativeBlob pDataOut);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
