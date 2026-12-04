using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

// Testy zgodności danych zapisanych przez wcześniejsze wydania. Automatyczna
// aktualizacja podmienia tylko EXE — nowa wersja musi bez pytania odczytać
// ustawienia, token KSeF, dane MyDR i cache faktur pozostawione przez starą.
internal static class CompatibilitySmokeTests
{
    // Pliki wygenerowane kodem v0.8.0 (JsonOptions: wcięcia, enumy jako tekst).
    // Wersja 0.8.0 zapisywała też wyliczane IsConfigured oraz IsNew — nowsze
    // wersje muszą je ignorować, a nie traktować jako źródło prawdy.
    private const string V080SettingsJson = """
    {
      "Nip": "5265877635",
      "NotificationsEnabled": false,
      "IsConfigured": true
    }
    """;

    private const string V080InvoicesJson = """
    {
      "ContextNip": "5265877635",
      "HistoryMonthsBack": 3,
      "HistoricalBackfillBeforeIssueDate": "2026-08-01",
      "LastSuccessfulSyncUtc": "2026-11-21T10:15:00+00:00",
      "LastMetadataSyncAttemptUtc": "2026-11-21T10:14:00+00:00",
      "PermanentStorageHwmDate": "2026-11-21T09:59:59.123+00:00",
      "MetadataCheckpoint": {
        "From": "2026-11-21T09:59:59.123+00:00",
        "WindowFrom": "2026-11-21T09:59:59.123+00:00",
        "WindowTo": null,
        "RangeFrom": "2026-11-21T09:59:59.123+00:00",
        "PageOffset": 1,
        "Complete": false,
        "Hwm": "2026-11-21T10:00:00+00:00",
        "Invoices": {
          "KSEF-PENDING-2": {
            "KsefNumber": "KSEF-PENDING-2",
            "InvoiceNumber": "FV/2/11/2026",
            "IssueDate": "2026-11-20",
            "InvoicingDate": "2026-11-20T08:00:00+00:00",
            "AcquisitionDate": "2026-11-20T08:01:00+00:00",
            "PermanentStorageDate": "2026-11-20T08:02:00+00:00",
            "SellerName": "Hurtownia Medyczna Zdrowie",
            "SellerNip": "1234563218",
            "BuyerName": "Przychodnia Testowa",
            "BuyerIdentifier": "5265877635",
            "NetAmount": 100,
            "VatAmount": 23,
            "GrossAmount": 123,
            "Currency": "PLN",
            "InvoiceType": "VAT",
            "FormCode": "FA (3)",
            "InvoicingMode": "Online",
            "HasAttachment": false,
            "IsSelfInvoicing": false
          }
        }
      },
      "ApiBlockedUntilUtc": null,
      "InvoiceDownloadBlockedUntilUtc": "2026-11-21T11:00:00+00:00",
      "LastInvoiceDownloadAttemptUtc": "2026-11-21T10:10:00+00:00",
      "InvoiceDownloadAttemptsUtc": [
        "2026-11-21T10:10:00+00:00"
      ],
      "Invoices": {
        "5265877635-20261103-0100000000AB-CD": {
          "KsefNumber": "5265877635-20261103-0100000000AB-CD",
          "InvoiceNumber": "FV/1/11/2026",
          "IssueDate": "2026-11-03",
          "InvoicingDate": "2026-11-03T09:00:00+00:00",
          "AcquisitionDate": "2026-11-03T09:00:05+00:00",
          "PermanentStorageDate": "2026-11-03T09:00:10+00:00",
          "SellerName": "Indywidualna Praktyka Lekarska Jan Kowalski",
          "SellerNip": "7792433421",
          "BuyerName": "Przychodnia Testowa",
          "BuyerIdentifier": "5265877635",
          "NetAmount": 6000,
          "VatAmount": 0,
          "GrossAmount": 6000,
          "Currency": "PLN",
          "InvoiceType": "VAT",
          "FormCode": "FA (3)",
          "InvoicingMode": "Online",
          "HasAttachment": false,
          "IsSelfInvoicing": false,
          "Xml": "<Faktura><Fa><P_2>FV/1/11/2026</P_2></Fa></Faktura>",
          "XmlDownloadFailureCount": 0,
          "NextXmlDownloadAttemptUtc": null,
          "DiscoveredAtUtc": "2026-11-03T09:05:00+00:00",
          "ViewedAtUtc": "2026-11-03T12:30:00+00:00",
          "NotifiedAtUtc": "2026-11-03T09:05:01+00:00",
          "IsNew": false
        },
        "5265877635-20261120-0200000000EF-01": {
          "KsefNumber": "5265877635-20261120-0200000000EF-01",
          "InvoiceNumber": "KOR/7/11/2026",
          "IssueDate": "2026-11-20",
          "InvoicingDate": null,
          "AcquisitionDate": null,
          "PermanentStorageDate": null,
          "SellerName": "Foreign Supplier GmbH",
          "SellerNip": "",
          "BuyerName": "Przychodnia Testowa",
          "BuyerIdentifier": "5265877635",
          "NetAmount": -81.30,
          "VatAmount": -18.70,
          "GrossAmount": -100.00,
          "Currency": "EUR",
          "InvoiceType": "KOR",
          "FormCode": "FA (3)",
          "InvoicingMode": "Offline",
          "HasAttachment": true,
          "IsSelfInvoicing": true,
          "Xml": null,
          "XmlDownloadFailureCount": 2,
          "NextXmlDownloadAttemptUtc": "2026-11-21T12:00:00+00:00",
          "DiscoveredAtUtc": "2026-11-20T23:30:00+00:00",
          "ViewedAtUtc": null,
          "NotifiedAtUtc": null,
          "IsNew": true
        }
      }
    }
    """;

    private const string V080MyDrStateJson = """
    {
      "ConnectionId": "6f1c2d3e-4a5b-4c6d-8e7f-90a1b2c3d4e5",
      "DoctorTurnoverSchemaVersion": 1,
      "LastCheckLocalDate": "2026-11-21",
      "LastAttemptUtc": "2026-11-20T23:05:00+00:00",
      "LastSuccessfulSyncUtc": "2026-11-20T23:06:00+00:00",
      "ApiBlockedUntilUtc": null,
      "LastError": "",
      "Months": {
        "2026-10": {
          "Year": 2026,
          "Month": 10,
          "GrossAmount": 9000,
          "VisitCount": 30,
          "ServiceCount": 31,
          "UpdatedAtUtc": "2026-11-20T23:06:00+00:00",
          "DoctorBreakdownAvailable": true,
          "DoctorTurnovers": [
            {
              "PersonnelId": 11,
              "DisplayName": "Anna Nowak",
              "GrossAmount": 9000,
              "VisitCount": 30
            }
          ]
        },
        "2026-11": {
          "Year": 2026,
          "Month": 11,
          "GrossAmount": 20000.50,
          "VisitCount": 70,
          "ServiceCount": 75,
          "UpdatedAtUtc": "2026-11-20T23:06:00+00:00",
          "DoctorBreakdownAvailable": true,
          "DoctorTurnovers": [
            {
              "PersonnelId": 10,
              "DisplayName": "Jan Kowalski",
              "GrossAmount": 15000.50,
              "VisitCount": 50
            },
            {
              "PersonnelId": 11,
              "DisplayName": "Anna Nowak",
              "GrossAmount": 5000,
              "VisitCount": 20
            }
          ]
        }
      },
      "Visits": {
        "12345": {
          "VisitId": 12345,
          "VisitDate": "2026-11-19",
          "State": "Do rozliczenia",
          "LatestModification": "2026-11-19T14:00:00",
          "GrossAmount": 250,
          "ServiceCount": 2
        }
      }
    }
    """;

    // Wartości wyłącznie testowe — to nie są prawdziwe dane dostępowe MyDR.
    private const string V080MyDrCredentialsJson = """
    {
      "ConnectionId": "6f1c2d3e-4a5b-4c6d-8e7f-90a1b2c3d4e5",
      "ClientId": "TEST_ONLY_CLIENT",
      "ClientSecret": "TEST_ONLY_SECRET",
      "RefreshToken": "TEST_ONLY_REFRESH"
    }
    """;

    public static void Run(Action<bool, string> require)
    {
        TestPersistenceContract(require);
        TestV080Settings(require);
        TestV080InvoiceState(require);
        TestV080MyDrData(require);
        TestKsefHistoryWindow(require);
        TestWindowsDataProtectionRoundTrip(require);
    }

    public static async Task RunAsync(Action<bool, string> require)
    {
        await TestMyDrListingRetryAsync(require);
        await TestMyDrRotatedTokenSavedBeforeValidationAsync(require);
    }

    private static DateTimeOffset Utc(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    // Zmiana którejkolwiek z tych wartości oznacza, że po aktualizacji
    // użytkownik musi ponownie wpisać token KSeF i dane MyDR, a cache faktur
    // i historia MyDR przepadają. Takie zmiany wymagają jawnej migracji.
    private static void TestPersistenceContract(Action<bool, string> require)
    {
        require(Path.GetFileName(AppPaths.Root) == "KSeF Monitor" &&
                Path.GetDirectoryName(AppPaths.Root) ==
                Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            "Zmieniono folder danych aplikacji — aktualizacja zgubiłaby zapisane dane.");

        foreach (var (path, expected) in new[]
                 {
                     (AppPaths.SettingsFile, "settings.json"),
                     (AppPaths.TokenFile, "credential.dat"),
                     (AppPaths.StateFile, "invoices.dat"),
                     (AppPaths.MyDrCredentialsFile, "mydr-credentials.dat"),
                     (AppPaths.MyDrStateFile, "mydr-state.dat"),
                     (AppPaths.WindowPlacementFile, "window.json"),
                     (AppPaths.DownloadRateFile, "download-rate.dat"),
                     (AppPaths.MetadataRateFile, "metadata-rate.dat"),
                     (AppPaths.ReportSettingsFile, "report-settings.json"),
                     (AppPaths.KsefHistoryCoverageFile, "ksef-history.json")
                 })
        {
            require(Path.GetDirectoryName(path) == AppPaths.Root && Path.GetFileName(path) == expected,
                $"Zmieniono nazwę lub położenie pliku danych {expected}.");
        }

        // Stałe są prywatne, więc odczytujemy je refleksją zamiast poszerzać API.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        require(typeof(AppStore).GetField("MyDrCredentialsProtectionPurpose", flags)?.GetRawConstantValue() as string == "mydr-credentials/v1" &&
                typeof(AppStore).GetField("MyDrStateProtectionPurpose", flags)?.GetRawConstantValue() as string == "mydr-state/v1",
            "Zmieniono cel ochrony DPAPI danych MyDR — zapisane dane MyDR stałyby się nieczytelne.");
        var entropy = typeof(WindowsDataProtection).GetField("Entropy", flags)?.GetValue(null) as byte[];
        require(entropy is not null && Encoding.UTF8.GetString(entropy) == "KSeFMonitor/v1/current-user",
            "Zmieniono entropię DPAPI tokena KSeF — zapisany token stałby się nieczytelny.");
        var purposeEntropy = typeof(WindowsDataProtection).GetMethod("CreatePurposeEntropy", flags)?
            .Invoke(null, ["mydr-credentials/v1"]) as byte[];
        require(purposeEntropy is not null &&
                Encoding.UTF8.GetString(purposeEntropy) == "KSeFMonitor/v1/current-user/mydr-credentials/v1",
            "Zmieniono sposób wyliczania entropii DPAPI dla danych MyDR.");
    }

    private static void TestV080Settings(Action<bool, string> require)
    {
        var settings = AppStore.DeserializeSettings(V080SettingsJson);
        require(settings.Nip == "5265877635" && !settings.NotificationsEnabled &&
                !settings.RequiresProductionToken && settings.IsConfigured,
            "Ustawienia z v0.8.0 nie zachowały NIP-u lub wyłączonych powiadomień.");

        var withoutNotifications = AppStore.DeserializeSettings("""{"Nip":"5265877635"}""");
        require(withoutNotifications.NotificationsEnabled && withoutNotifications.IsConfigured,
            "Brak pola NotificationsEnabled nie daje domyślnie włączonych powiadomień.");

        // Pole Environment pochodzi z wersji z wyborem TEST/DEMO. Tylko token
        // produkcyjny może zostać użyty bez ponownego wpisania.
        var production = AppStore.DeserializeSettings("""{"Nip":"5265877635","Environment":"Production","NotificationsEnabled":true}""");
        require(!production.RequiresProductionToken && production.IsConfigured,
            "Ustawienia produkcyjne starszej wersji wymuszają ponowne wpisanie tokena.");
        foreach (var environment in new[] { "Test", "Demo" })
        {
            var legacy = AppStore.DeserializeSettings($$"""{"Nip":"5265877635","Environment":"{{environment}}"}""");
            require(legacy.RequiresProductionToken && !legacy.IsConfigured,
                $"Token zapisany dla środowiska {environment} zostałby użyty na produkcji.");
        }
    }

    private static void TestV080InvoiceState(Action<bool, string> require)
    {
        var state = AppStore.DeserializeState(Encoding.UTF8.GetBytes(V080InvoicesJson));
        require(state.ContextNip == "5265877635" && state.HistoryMonthsBack == 3 &&
                state.HistoricalBackfillBeforeIssueDate == new DateOnly(2026, 8, 1) &&
                state.LastSuccessfulSyncUtc == Utc("2026-11-21T10:15:00Z") &&
                state.LastMetadataSyncAttemptUtc == Utc("2026-11-21T10:14:00Z") &&
                state.PermanentStorageHwmDate == Utc("2026-11-21T09:59:59.123Z"),
            "Cache faktur z v0.8.0 nie zachował kontekstu NIP, zakresu historii lub HWM.");
        require(state.InvoiceDownloadBlockedUntilUtc == Utc("2026-11-21T11:00:00Z") &&
                state.LastInvoiceDownloadAttemptUtc == Utc("2026-11-21T10:10:00Z") &&
                state.InvoiceDownloadAttemptsUtc.Count == 1,
            "Cache faktur z v0.8.0 nie zachował licznika pobrań XML.");

        var checkpoint = state.MetadataCheckpoint;
        require(checkpoint is { PageOffset: 1, Complete: false, WindowTo: null } &&
                checkpoint.From == Utc("2026-11-21T09:59:59.123Z") &&
                checkpoint.Hwm == Utc("2026-11-21T10:00:00Z") &&
                checkpoint.Invoices.TryGetValue("KSEF-PENDING-2", out var pending) &&
                pending.GrossAmount == 123m && pending.SellerNip == "1234563218" &&
                pending.IssueDate == new DateOnly(2026, 11, 20),
            "Punkt wznowienia synchronizacji z v0.8.0 został utracony.");

        require(state.Invoices.Count == 2, "Cache faktur z v0.8.0 zgubił faktury.");
        var viewed = state.Invoices["5265877635-20261103-0100000000AB-CD"];
        require(viewed.InvoiceNumber == "FV/1/11/2026" && viewed.IssueDate == new DateOnly(2026, 11, 3) &&
                viewed.SellerName == "Indywidualna Praktyka Lekarska Jan Kowalski" && viewed.SellerNip == "7792433421" &&
                viewed.GrossAmount == 6000m && viewed.PermanentStorageDate == Utc("2026-11-03T09:00:10Z") &&
                viewed.Xml == "<Faktura><Fa><P_2>FV/1/11/2026</P_2></Fa></Faktura>",
            "Faktura z v0.8.0 nie zachowała danych lub pobranego XML.");
        require(viewed.DiscoveredAtUtc == Utc("2026-11-03T09:05:00Z") &&
                viewed.ViewedAtUtc == Utc("2026-11-03T12:30:00Z") &&
                viewed.NotifiedAtUtc == Utc("2026-11-03T09:05:01Z") &&
                !viewed.IsNewAt(Utc("2026-11-03T13:00:00Z")),
            "Faktura obejrzana w v0.8.0 nie zachowała dat odkrycia, obejrzenia lub powiadomienia.");

        var correction = state.Invoices["5265877635-20261120-0200000000EF-01"];
        require(correction.GrossAmount == -100.00m && correction.NetAmount == -81.30m && correction.VatAmount == -18.70m &&
                correction.Currency == "EUR" && correction.InvoiceType == "KOR" && correction.InvoicingMode == "Offline" &&
                correction.HasAttachment && correction.IsSelfInvoicing && correction.SellerNip.Length == 0,
            "Korekta walutowa z v0.8.0 nie zachowała kwot lub atrybutów.");
        require(correction.Xml is null && correction.XmlDownloadFailureCount == 2 &&
                correction.NextXmlDownloadAttemptUtc == Utc("2026-11-21T12:00:00Z"),
            "Faktura bez XML z v0.8.0 nie zachowała harmonogramu ponownego pobrania.");
        // 23:30 UTC 20.11 to już 21.11 w Warszawie. Zapisane "IsNew": true nie
        // może przedłużać oznaczenia NOWA na kolejne dni.
        require(correction.ViewedAtUtc is null && correction.DiscoveredAtUtc == Utc("2026-11-20T23:30:00Z") &&
                correction.IsNewAt(Utc("2026-11-21T20:00:00Z")) &&
                !correction.IsNewAt(Utc("2026-11-22T10:00:00Z")),
            "Nieobejrzana faktura z v0.8.0 nie liczy oznaczenia NOWA od daty odkrycia.");
    }

    private static void TestV080MyDrData(Action<bool, string> require)
    {
        var credentials = AppStore.DeserializeMyDrCredentials(Encoding.UTF8.GetBytes(V080MyDrCredentialsJson));
        var connectionId = Guid.Parse("6f1c2d3e-4a5b-4c6d-8e7f-90a1b2c3d4e5");
        require(credentials.ConnectionId == connectionId && credentials.ClientId == "TEST_ONLY_CLIENT" &&
                credentials.ClientSecret == "TEST_ONLY_SECRET" && credentials.RefreshToken == "TEST_ONLY_REFRESH" &&
                credentials.IsConfigured,
            "Dane dostępowe MyDR z v0.8.0 nie przetrwały odczytu.");

        // Bez ConnectionId (wcześniejszy format) dane muszą działać dalej,
        // a połączenie dostaje stały, niepusty identyfikator.
        var withoutConnection = AppStore.DeserializeMyDrCredentials(
            Encoding.UTF8.GetBytes("""{"ClientId":"TEST_ONLY_CLIENT","ClientSecret":"TEST_ONLY_SECRET","RefreshToken":"TEST_ONLY_REFRESH"}"""));
        require(withoutConnection.ConnectionId != Guid.Empty && withoutConnection.IsConfigured,
            "Dane MyDR bez ConnectionId zostały odrzucone.");

        var state = AppStore.DeserializeMyDrState(Encoding.UTF8.GetBytes(V080MyDrStateJson));
        require(state.ConnectionId == connectionId && state.DoctorTurnoverSchemaVersion == 1 &&
                state.LastCheckLocalDate == new DateOnly(2026, 11, 21) &&
                state.LastSuccessfulSyncUtc == Utc("2026-11-20T23:06:00Z") && state.LastError.Length == 0,
            "Historia MyDR z v0.8.0 nie zachowała powiązania z kontem lub daty ostatniego odczytu.");
        require(state.Months.Count == 2 &&
                state.Months["2026-10"] is { Year: 2026, Month: 10, GrossAmount: 9000m, VisitCount: 30, ServiceCount: 31, DoctorBreakdownAvailable: true } &&
                state.Months["2026-11"] is { GrossAmount: 20000.50m, VisitCount: 70, DoctorBreakdownAvailable: true },
            "Miesięczne obroty MyDR z v0.8.0 nie przetrwały odczytu.");
        var doctors = state.Months["2026-11"].DoctorTurnovers;
        require(doctors.Count == 2 &&
                doctors.Single(d => d.PersonnelId == 10) is { DisplayName: "Jan Kowalski", GrossAmount: 15000.50m, VisitCount: 50 } &&
                doctors.Single(d => d.PersonnelId == 11) is { DisplayName: "Anna Nowak", GrossAmount: 5000m, VisitCount: 20 },
            "Podział obrotu na lekarzy z v0.8.0 nie przetrwał odczytu.");
        require(state.Visits.TryGetValue(12345, out var visit) &&
                visit is { VisitId: 12345, State: "Do rozliczenia", LatestModification: "2026-11-19T14:00:00", GrossAmount: 250m, ServiceCount: 2 } &&
                visit.VisitDate == new DateOnly(2026, 11, 19),
            "Cache wizyt MyDR z v0.8.0 nie przetrwał odczytu.");

        // To samo konto po aktualizacji nie może kasować historii ani wymuszać
        // pełnego ponownego pobrania szczegółów wizyt.
        require(!state.BindToConnection(credentials.ConnectionId) && !state.UpgradeDoctorTurnoverSchema() &&
                state.Months.Count == 2 && state.Visits.Count == 1 && state.LastCheckLocalDate is not null,
            "Historia MyDR z v0.8.0 jest kasowana mimo tego samego połączenia.");
    }

    private static void TestKsefHistoryWindow(Action<bool, string> require)
    {
        // 30.11 23:30 UTC to już 1 grudnia w Warszawie (CET, UTC+1).
        var winter = Utc("2026-11-30T23:30:00Z");
        require(KsefHistoryWindow.GetCurrentMonth(winter) == new DateOnly(2026, 12, 1),
            "Bieżący miesiąc KSeF nie jest liczony w czasie polskim.");
        require(KsefHistoryWindow.GetOldestVisibleMonth(winter) ==
                new DateOnly(2026, 12, 1).AddMonths(-SynchronizationService.VisibleHistoryMonthsBack),
            "Najstarszy widoczny miesiąc KSeF nie odpowiada zakresowi historii.");
        require(SynchronizationService.VisibleHistoryMonthsBack >= 11,
            "Historia KSeF jest krótsza niż 12 miesięcy potrzebne do raportów.");
        var winterStart = KsefHistoryWindow.GetQueryStart(winter);
        require(winterStart.Offset == TimeSpan.FromHours(1) &&
                winterStart.DateTime == KsefHistoryWindow.GetOldestVisibleMonth(winter).ToDateTime(TimeOnly.MinValue),
            "Początek zapytania KSeF nie jest północą pierwszego dnia miesiąca w czasie polskim (CET).");

        // 31.07 22:30 UTC to 1 sierpnia 00:30 czasu letniego (CEST, UTC+2).
        var summer = Utc("2026-07-31T22:30:00Z");
        require(KsefHistoryWindow.GetCurrentMonth(summer) == new DateOnly(2026, 8, 1),
            "Bieżący miesiąc KSeF w czasie letnim nie jest liczony w czasie polskim.");
        var summerStart = KsefHistoryWindow.GetQueryStart(summer);
        var summerOldest = KsefHistoryWindow.GetOldestVisibleMonth(summer);
        require(summerStart.DateTime == summerOldest.ToDateTime(TimeOnly.MinValue) &&
                summerStart.Offset == MyDrDailySchedule.WarsawTimeZone.GetUtcOffset(summerOldest.ToDateTime(TimeOnly.MinValue)),
            "Początek zapytania KSeF ma przesunięcie inne niż strefa Warszawy w tym dniu.");
        require(KsefHistoryWindow.GetCurrentMonth(Utc("2026-08-31T21:59:00Z")) == new DateOnly(2026, 8, 1) &&
                KsefHistoryWindow.GetCurrentMonth(Utc("2026-08-31T22:00:00Z")) == new DateOnly(2026, 9, 1),
            "Przełom miesiąca KSeF nie wypada o północy czasu polskiego.");
    }

    private static void TestWindowsDataProtectionRoundTrip(Action<bool, string> require)
    {
        // DPAPI działa tylko w Windows. Test nie dotyka plików użytkownika —
        // szyfruje i odszyfrowuje dane wyłącznie w pamięci.
        if (!OperatingSystem.IsWindows()) return;

        var clear = Encoding.UTF8.GetBytes("TEST_ONLY_" + Guid.NewGuid().ToString("N"));
        var token = WindowsDataProtection.Protect(clear);
        require(!token.SequenceEqual(clear) && WindowsDataProtection.Unprotect(token).SequenceEqual(clear),
            "DPAPI nie odtwarza zaszyfrowanego tokena KSeF.");
        foreach (var purpose in new[] { "mydr-credentials/v1", "mydr-state/v1" })
        {
            var protectedBytes = WindowsDataProtection.Protect(clear, purpose);
            require(WindowsDataProtection.Unprotect(protectedBytes, purpose).SequenceEqual(clear),
                $"DPAPI nie odtwarza danych chronionych celem {purpose}.");
            var rejected = false;
            try { _ = WindowsDataProtection.Unprotect(protectedBytes); }
            catch (InvalidOperationException) { rejected = true; }
            require(rejected, $"Dane chronione celem {purpose} dają się odczytać bez tego celu.");
        }
    }

    private static async Task TestMyDrListingRetryAsync(Action<bool, string> require)
    {
        var listingAttempts = 0;
        var alwaysInconsistent = false;
        using var handler = new DelegateHandler((message, _) =>
        {
            var path = message.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/o/token/", StringComparison.Ordinal))
                return Task.FromResult(Json("""{"expires_in":36000,"access_token":"access","token_type":"Bearer","scope":"external_api","requires_2fa":false}"""));
            if (!path.EndsWith("/visits/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var page = (message.RequestUri?.Query ?? string.Empty).Contains("page=2", StringComparison.Ordinal) ? 2 : 1;
            if (page == 1) listingAttempts++;
            // Pierwsza próba: rejestracja dodała wizytę między stronami.
            var count = page == 2 && (alwaysInconsistent || listingAttempts == 1) ? 3 : 2;
            return Task.FromResult(page == 1
                ? Json($$"""{"current_page":1,"last_page":2,"count":2,"next":"x","results":[{"id":21,"date":"2026-11-02","state":"Do rozliczenia","visit_kind":"Prywatna","latest_modification":"a"}]}""")
                : Json($$"""{"current_page":2,"last_page":2,"count":{{count}},"next":null,"results":[{"id":22,"date":"2026-11-03","state":"Do rozliczenia","visit_kind":"Prywatna","latest_modification":"b"}]}"""));
        });

        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero) { ListingRetryDelay = TimeSpan.Zero };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var visits = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token);
        require(listingAttempts == 2 && visits.Select(v => v.Id).SequenceEqual([21L, 22L]),
            "Lista wizyt MyDR nie została ponowiona po zmianie liczby wizyt w trakcie stronicowania.");

        alwaysInconsistent = true;
        listingAttempts = 0;
        try
        {
            _ = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token);
            require(false, "Trwale niespójna lista wizyt MyDR została zaakceptowana.");
        }
        catch (MyDrApiException exception)
        {
            require(listingAttempts == 3 && exception.IsListingInconsistent && exception.IsTransient,
                "Trwale niespójna lista MyDR nie ma ograniczonej liczby prób lub oznaczenia błędu chwilowego.");
        }
    }

    private static async Task TestMyDrRotatedTokenSavedBeforeValidationAsync(Action<bool, string> require)
    {
        // MyDR unieważnia stary Refresh Token od razu po wymianie, więc nowy
        // musi trafić do zapisu nawet wtedy, gdy reszta odpowiedzi jest odrzucona.
        using var handler = new DelegateHandler((_, _) => Task.FromResult(
            Json("""{"expires_in":36000,"access_token":"access","token_type":"Bearer","scope":"profile","refresh_token":"TEST_ONLY_ROTATED","requires_2fa":true}""")));
        string? persisted = null;
        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, rotated => persisted = rotated, TimeSpan.Zero);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var rejected = false;
        try { _ = await client.AuthenticateAsync(timeout.Token); }
        catch (MyDrApiException) { rejected = true; }
        require(rejected && persisted == "TEST_ONLY_ROTATED" && client.TakeRotatedRefreshToken() == "TEST_ONLY_ROTATED",
            "Nowy Refresh Token MyDR został utracony, bo odpowiedź logowania nie przeszła walidacji.");
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
