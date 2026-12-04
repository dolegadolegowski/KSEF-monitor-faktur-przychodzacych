using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

// Testy oszczędzania limitu zapytań MyDR (bezpłatnie < 5000/mies.): polityka
// cache wizyt, licznik miesięczny, plan uzupełniania historii, archiwum
// miesięcy poza węższym oknem oraz zachowanie klienta (strona 500, token z
// pamięci, licznik każdego żądania).
internal static class MyDrBudgetSmokeTests
{
    public static void Run(Action<bool, string> require)
    {
        TestCachePolicy(require);
        TestRequestUsage(require);
        TestHistoryPlanner(require);
        TestArchiveAndCacheMerge(require);
        TestEstimator(require);
    }

    public static async Task RunAsync(Action<bool, string> require)
    {
        await TestPageSizeAndRequestHookAsync(require);
        await TestPageSizeFallbackAsync(require);
        await TestListingRaceKeepsPageSizeAsync(require);
        await TestAccessTokenReuseAsync(require);
        await TestBudgetHookStopsBeforeSendingAsync(require);
        await TestOAuthRejectionKeepsPageSizeAsync(require);
    }

    // Leniwe logowanie odbywa się przy 1. stronie listy. Odrzucony Refresh
    // Token (HTTP 400 invalid_grant) to nie odrzucenie rozmiaru strony: bez
    // drugiej wymiany tego samego tokena i bez przejścia na stronę 100.
    private static async Task TestOAuthRejectionKeepsPageSizeAsync(Action<bool, string> require)
    {
        var tokenRequests = 0;
        var listRequests = 0;
        using var handler = new DelegateHandler((message, _) =>
        {
            var path = message.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/o/token/", StringComparison.Ordinal))
            {
                tokenRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json")
                });
            }
            listRequests++;
            return Task.FromResult(Json("""{"current_page":1,"last_page":1,"count":0,"next":null,"results":[]}"""));
        });
        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero) { ListingRetryDelay = TimeSpan.Zero };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            _ = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token, maximumListingAttempts: 2);
            require(false, "Odrzucone logowanie MyDR nie zgłosiło błędu.");
        }
        catch (MyDrApiException exception)
        {
            require(exception.IsOAuthFailure && tokenRequests == 1 && listRequests == 0 &&
                    client.ListingPageSize == MyDrApiClient.PreferredPageSize,
                "Błąd logowania MyDR (HTTP 400) został uznany za odrzucenie rozmiaru strony i ponowiony.");
        }
    }

    private static void TestCachePolicy(Action<bool, string> require)
    {
        var currentMonth = new DateOnly(2026, 12, 1);
        var oldDate = new DateOnly(2026, 10, 15);
        var currentDate = new DateOnly(2026, 12, 2);

        MyDrVisit Visit(DateOnly date, string state, string modification) => new()
        {
            Id = 5,
            Date = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            State = state,
            LatestModification = modification
        };
        MyDrCachedVisit Cached(DateOnly date, string state, string modification) => new()
        {
            VisitId = 5,
            VisitDate = date,
            State = state,
            LatestModification = modification,
            GrossAmount = 250m,
            ServiceCount = 2
        };

        // Dotychczasowa reguła: ten sam stan i znacznik.
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m1"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth)
                == MyDrVisitCacheDecision.ReuseUnchanged,
            "Niezmieniona wizyta MyDR nie korzysta z cache.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m2"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Zmieniony znacznik przy tym samym stanie nie wymusza pobrania usług.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", ""), oldDate, Cached(oldDate, "Zakończona", ""), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Wizyta bez znacznika modyfikacji korzysta z cache.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m1"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth, forceRefresh: true)
                == MyDrVisitCacheDecision.Fetch,
            "Pełne przeliczenie nie omija cache zwykłej wizyty.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m1"), oldDate, null, currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Nowa wizyta bez cache nie jest pobierana.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate.AddDays(1), "Zakończona", "m1"), oldDate.AddDays(1), Cached(oldDate, "Zakończona", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Zmiana daty wizyty nie wymusza pobrania usług.");

        // Archiwalna: nigdy ponownie, także przy pełnym przeliczeniu i nowym znaczniku.
        require(MyDrVisitCachePolicy.Decide(Visit(currentDate, "Archiwalna", "m9"), currentDate, Cached(currentDate, "ARCHIWALNA", "m1"), currentMonth, forceRefresh: true)
                == MyDrVisitCacheDecision.ReuseArchived,
            "Wizyta archiwalna MyDR jest pobierana ponownie mimo braku możliwości modyfikacji.");
        var archivedReuse = MyDrVisitCachePolicy.TryReuse(Visit(oldDate, "Archiwalna", "m9"), oldDate, Cached(oldDate, "Archiwalna", "m1"), currentMonth);
        require(archivedReuse is { GrossAmount: 250m, ServiceCount: 2, LatestModification: "m9", State: "Archiwalna" },
            "Ponowne użycie wizyty archiwalnej nie zachowuje kwoty albo nie aktualizuje znacznika.");

        // Przejście między stanami wykonanymi: tylko w miesiącu starszym niż bieżący.
        var transition = MyDrVisitCachePolicy.TryReuse(Visit(oldDate, "Archiwalna", "m2"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth);
        require(transition is { GrossAmount: 250m, State: "Archiwalna", LatestModification: "m2" } &&
                MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zamknięta", "m2"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth)
                    == MyDrVisitCacheDecision.ReusePerformedTransition,
            "Przejście ZAKOŃCZONA→ARCHIWALNA/ZAMKNIĘTA w zamkniętym miesiącu kosztuje zapytanie o usługi.");
        require(MyDrVisitCachePolicy.Decide(Visit(currentDate, "Zamknięta", "m2"), currentDate, Cached(currentDate, "Zakończona", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Przejście stanu w bieżącym miesiącu nie wymusza ponownego pobrania usług.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zamknięta", "m2"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth, forceRefresh: true)
                == MyDrVisitCacheDecision.Fetch,
            "Pełne przeliczenie korzysta z reguły przejścia stanów.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m2"), oldDate, Cached(oldDate, "Zaplanowana", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Przejście z niewykonanego stanu korzysta z cache kwoty.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Archiwalna", "m2"), oldDate, Cached(oldDate, "Zamknięta", "m1"), currentMonth)
                == MyDrVisitCacheDecision.ReusePerformedTransition,
            "Przejście ZAMKNIĘTA→ARCHIWALNA w zamkniętym miesiącu kosztuje zapytanie o usługi.");

        // Wyjście ze stanów przed rozliczeniem (korekty usług i cen) w poprzednim
        // miesiącu: zawsze ponowne pobranie, inaczej archiwum zamroziłoby złą kwotę.
        var previousMonthDate = new DateOnly(2026, 11, 28);
        require(MyDrVisitCachePolicy.Decide(Visit(previousMonthDate, "Zakończona", "m2"), previousMonthDate, Cached(previousMonthDate, "DO ROZLICZENIA", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch &&
                MyDrVisitCachePolicy.TryReuse(Visit(previousMonthDate, "Zakończona", "m2"), previousMonthDate, Cached(previousMonthDate, "Do rozliczenia", "m1"), currentMonth) is null,
            "Przejście DO ROZLICZENIA→ZAKOŃCZONA w poprzednim miesiącu użyło kwoty sprzed korekty.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zamknięta", "m2"), oldDate, Cached(oldDate, "Oczekuje na płatność", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch &&
                MyDrVisitCachePolicy.Decide(Visit(oldDate, "Archiwalna", "m2"), oldDate, Cached(oldDate, "DO ROZLICZENIA", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Wyjście ze stanu przed rozliczeniem w zamkniętym miesiącu nie pobiera usług ponownie.");
        require(MyDrVisitCachePolicy.Decide(Visit(oldDate, "Zakończona", "m2"), oldDate, Cached(oldDate, "Zamknięta", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch &&
                MyDrVisitCachePolicy.Decide(Visit(oldDate, "Do rozliczenia", "m2"), oldDate, Cached(oldDate, "Zakończona", "m1"), currentMonth)
                == MyDrVisitCacheDecision.Fetch,
            "Cofnięcie rozliczonej wizyty do wcześniejszego stanu nie pobiera usług ponownie.");
        require(MyDrVisitStateClassifier.IsSettled("Zakończona") && MyDrVisitStateClassifier.IsSettled("ZAMKNIĘTA") &&
                !MyDrVisitStateClassifier.IsSettled("Do rozliczenia") && !MyDrVisitStateClassifier.IsSettled("Archiwalna") &&
                MyDrVisitStateClassifier.IsClosedOrArchived("Archiwalna") && !MyDrVisitStateClassifier.IsClosedOrArchived("Zakończona"),
            "Rozpoznawanie stanów rozliczonych MyDR nie działa.");
        require(MyDrVisitStateClassifier.IsArchived(" archiwalna ") && !MyDrVisitStateClassifier.IsArchived("Zakończona") &&
                !MyDrVisitStateClassifier.IsArchived(null),
            "Rozpoznawanie stanu Archiwalna nie działa.");
    }

    private static void TestRequestUsage(Action<bool, string> require)
    {
        var usage = MyDrRequestUsage.Empty("2026-11");
        for (var i = 0; i < 3; i++) usage = usage.Increment("2026-11");
        require(usage.CountFor("2026-11") == 3 && usage.CountFor("2026-12") == 0,
            "Licznik zapytań MyDR nie liczy żądań w miesiącu.");
        var rolled = usage.Increment("2026-12");
        require(rolled.Month == "2026-12" && rolled.Requests == 1,
            "Licznik zapytań MyDR nie zaczyna od zera w nowym miesiącu.");

        var parsed = MyDrRequestUsage.TryParse(Encoding.UTF8.GetString(usage.ToJsonBytes()));
        require(parsed is { Month: "2026-11", Requests: 3 }, "Licznik zapytań MyDR nie przechodzi zapisu i odczytu.");
        require(MyDrRequestUsage.TryParse("{\"Month\":\"2026-13\",\"Requests\":4}") is null &&
                MyDrRequestUsage.TryParse("{\"Month\":\"2026-11\",\"Requests\":-1}") is null &&
                MyDrRequestUsage.TryParse("{\"Month\":\"2026-11\"") is null &&
                MyDrRequestUsage.TryParse("[]") is null &&
                MyDrRequestUsage.TryParse("") is null &&
                MyDrRequestUsage.TryParse("{\"Month\":\"2026-11\",\"Requests\":\"5\"}") is null,
            "Uszkodzony plik licznika zapytań MyDR został zaakceptowany.");
        require(MyDrRequestUsage.Newer(new MyDrRequestUsage("2026-11", 9), new MyDrRequestUsage("2026-12", 1))?.Month == "2026-12" &&
                MyDrRequestUsage.Newer(new MyDrRequestUsage("2026-12", 7), new MyDrRequestUsage("2026-12", 9))?.Requests == 9 &&
                MyDrRequestUsage.Newer(null, new MyDrRequestUsage("2026-12", 2))?.Requests == 2,
            "Wybór nowszego odczytu licznika (plik i .bak) zaniża licznik.");

        // Miesiąc liczony w czasie polskim: 31.12 23:30 UTC to już styczeń w Warszawie.
        require(MyDrRequestBudget.MonthKeyFor(DateTimeOffset.Parse("2026-12-31T23:30:00Z", System.Globalization.CultureInfo.InvariantCulture)) == "2027-01",
            "Miesiąc licznika zapytań MyDR nie jest wyznaczany w czasie polskim.");
        require(MyDrRequestBudget.FormatUsage(123) == "Zapytania MyDR w tym miesiącu: 123 / 5000 (licznik tej aplikacji)",
            "Niepoprawny opis licznika zapytań MyDR.");
        require(!MyDrRequestBudget.WouldExceedManualLimit(4000, 800) && MyDrRequestBudget.WouldExceedManualLimit(4000, 801),
            "Próg ręcznych operacji MyDR nie wynosi 4800.");
        require(MyDrRequestBudget.AutomaticLimit == 4500 && MyDrRequestBudget.ManualLimit == 4800,
            "Niepoprawne lokalne progi limitu MyDR.");
        require(new MyDrRequestEstimate([new DateOnly(2026, 7, 1)], 900, 3800) is { IsNeeded: true, WithinManualLimit: true } &&
                new MyDrRequestEstimate([], 0, 4900) is { IsNeeded: false, WithinManualLimit: false },
            "Szacunek kosztu MyDR nie rozpoznaje potrzeby lub limitu.");
        require(UserFacingErrors.ForMyDrSynchronization(new MyDrRequestBudgetException("Limit tekst.", false)) == "Limit tekst.",
            "Komunikat lokalnego limitu MyDR jest zastępowany ogólnym błędem.");
    }

    private static void TestHistoryPlanner(Action<bool, string> require)
    {
        var today = new DateOnly(2026, 12, 4);
        var computedAt = DateTimeOffset.Parse("2026-12-01T00:05:00Z", System.Globalization.CultureInfo.InvariantCulture);
        MyDrMonthSummary Summary(int year, int month, bool breakdown = true) => new()
        {
            Year = year,
            Month = month,
            VisitCount = 500,
            DoctorBreakdownAvailable = breakdown,
            UpdatedAtUtc = computedAt
        };
        var complete = new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal);
        for (var offset = 0; offset <= 5; offset++)
        {
            var month = new DateOnly(2026, 12, 1).AddMonths(-offset);
            complete[MyDrMonthKey.Create(month.Year, month.Month)] = Summary(month.Year, month.Month);
        }
        require(MyDrHistoryPlanner.GetMissingMonths(complete, today, 5).Count == 0 &&
                MyDrHistoryPlanner.ToListingRanges([], today).Count == 0,
            "Kompletna historia 6 miesięcy MyDR nadal planuje zapytania.");

        var partial = new Dictionary<string, MyDrMonthSummary>(complete, StringComparer.Ordinal);
        partial.Remove("2026-07");
        partial.Remove("2026-08");
        partial["2026-10"] = Summary(2026, 10, breakdown: false);
        var missing = MyDrHistoryPlanner.GetMissingMonths(partial, today, 5);
        require(missing.SequenceEqual([new DateOnly(2026, 7, 1), new DateOnly(2026, 8, 1), new DateOnly(2026, 10, 1)]),
            "Brakujące miesiące historii MyDR są wyznaczone niepoprawnie.");
        var ranges = MyDrHistoryPlanner.ToListingRanges(missing, today);
        require(ranges.Count == 2 &&
                ranges[0].From == new DateOnly(2026, 7, 1) && ranges[0].ListTo == new DateOnly(2026, 8, 31) && ranges[0].Months.Count == 2 &&
                ranges[1].From == new DateOnly(2026, 10, 1) && ranges[1].ListTo == new DateOnly(2026, 10, 31) && ranges[1].Months.Count == 1,
            "Uzupełnianie historii MyDR listuje miesiące obecne w archiwum albo łączy zakresy z lukami.");

        var currentMissing = MyDrHistoryPlanner.ToListingRanges([new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1)], today);
        require(currentMissing.Count == 1 && currentMissing[0].ListTo == today && currentMissing[0].Contains(today) &&
                !currentMissing[0].Contains(today.AddDays(1)),
            "Zakres historii MyDR z bieżącym miesiącem sięga poza dzisiejszą datę.");
        // Miesiąc policzony ostatni raz przed swoim końcem (aplikacja nie działała
        // w całym kolejnym miesiącu) jest niepełny i wraca jako brakujący.
        // Bieżący miesiąc przelicza okno dzienne, więc go to nie dotyczy.
        var stale = complete.ToDictionary(pair => pair.Key, pair => pair.Value.Snapshot(), StringComparer.Ordinal);
        stale["2026-10"].UpdatedAtUtc = DateTimeOffset.Parse("2026-10-27T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        stale["2026-12"].UpdatedAtUtc = DateTimeOffset.Parse("2026-12-03T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        stale["2026-09"] = Summary(2026, 9);
        // 30.09 22:30 UTC to już 1.10 w Warszawie — wrzesień jest kompletny.
        stale["2026-09"].UpdatedAtUtc = DateTimeOffset.Parse("2026-09-30T22:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        stale["2026-08"] = Summary(2026, 8);
        // 31.08 21:30 UTC to jeszcze 31.08 w Warszawie — sierpień niepełny.
        stale["2026-08"].UpdatedAtUtc = DateTimeOffset.Parse("2026-08-31T21:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        require(MyDrHistoryPlanner.GetMissingMonths(stale, today, 5).SequenceEqual([new DateOnly(2026, 8, 1), new DateOnly(2026, 10, 1)]),
            "Podsumowanie miesiąca MyDR policzone przed jego końcem uznano za kompletne.");

        var empty = MyDrHistoryPlanner.GetMissingMonths(new Dictionary<string, MyDrMonthSummary>(), today, 5);
        require(empty.Count == 6 && empty[0] == new DateOnly(2026, 7, 1) && empty[^1] == new DateOnly(2026, 12, 1),
            "Historia MyDR nie jest ograniczona do 6 miesięcy.");
    }

    private static void TestArchiveAndCacheMerge(Action<bool, string> require)
    {
        MyDrMonthSummary Month(int year, int month, decimal amount) => new() { Year = year, Month = month, GrossAmount = amount, DoctorBreakdownAvailable = true };
        // Stan po wersji z oknem 4 miesięcy: 09–12 przeliczone, 07 z historii.
        var previous = new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal)
        {
            ["2024-01"] = Month(2024, 1, 1m),
            ["2026-07"] = Month(2026, 7, 7m),
            ["2026-09"] = Month(2026, 9, 9m),
            ["2026-10"] = Month(2026, 10, 10m),
            ["2026-11"] = Month(2026, 11, 11m),
            ["2026-12"] = Month(2026, 12, 12m)
        };
        // Węższe okno dzienne przelicza tylko 11 i 12.
        var daily = new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal)
        {
            ["2026-11"] = Month(2026, 11, 110m),
            ["2026-12"] = Month(2026, 12, 0m)
        };
        var retention = new DateOnly(2025, 1, 1);
        var merged = MyDrMonthArchive.Merge(previous, daily, retention);
        require(merged["2026-07"].GrossAmount == 7m && merged["2026-09"].GrossAmount == 9m && merged["2026-10"].GrossAmount == 10m &&
                merged["2026-11"].GrossAmount == 110m && merged["2026-12"].GrossAmount == 0m && !merged.ContainsKey("2024-01"),
            "Węższe okno MyDR skasowało lub wyzerowało zamrożone miesiące archiwum.");

        // Uzupełnianie historii przelicza 08 i nie może ruszyć późniejszych miesięcy.
        var history = MyDrMonthArchive.Merge(merged, new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal)
        {
            ["2026-08"] = Month(2026, 8, 8m)
        }, retention);
        require(history.Count == 6 && history["2026-08"].GrossAmount == 8m && history["2026-12"].GrossAmount == 0m &&
                history["2026-09"].GrossAmount == 9m,
            "Uzupełnianie historii MyDR usunęło miesiące spoza przeliczanego zakresu.");

        MyDrCachedVisit Visit(long id, DateOnly date) => new() { VisitId = id, VisitDate = date, State = "Zakończona", LatestModification = "x", GrossAmount = id };
        var existing = new Dictionary<long, MyDrCachedVisit>
        {
            [1] = Visit(1, new DateOnly(2024, 6, 1)),   // poza retencją
            [2] = Visit(2, new DateOnly(2026, 9, 10)),  // zamrożony miesiąc — zostaje
            [3] = Visit(3, new DateOnly(2026, 11, 3)),  // w zakresie, już niewykonana — znika
            [4] = Visit(4, new DateOnly(2026, 12, 4)),  // dziś, poza listą do wczoraj — zostaje
            [5] = Visit(5, new DateOnly(2026, 11, 5))   // w zakresie, przeliczona ponownie
        };
        var computed = new Dictionary<long, MyDrCachedVisit> { [5] = Visit(5, new DateOnly(2026, 11, 5)) };
        computed[5].GrossAmount = 55m;
        var range = new MyDrListingRange(new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 3),
            [new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1)]);
        var cache = MyDrVisitCacheMerge.Merge(existing, computed, [range], retention);
        require(!cache.ContainsKey(1) && cache.ContainsKey(2) && !cache.ContainsKey(3) && cache.ContainsKey(4) &&
                cache[5].GrossAmount == 55m && cache.Count == 3,
            "Scalanie cache wizyt MyDR usuwa starsze wpisy albo zachowuje nieaktualne z przeliczonego zakresu.");
    }

    private static void TestEstimator(Action<bool, string> require)
    {
        require(MyDrRequestEstimator.ListingPages(0, 500) == 1 &&
                MyDrRequestEstimator.ListingPages(400, 500) == 1 &&
                MyDrRequestEstimator.ListingPages(1100, 500) == 3 &&
                MyDrRequestEstimator.ListingPages(1100, 100) == 14,
            "Szacunek liczby stron listy wizyt MyDR jest niepoprawny.");
        var today = new DateOnly(2026, 12, 2);
        MyDrMonthSummary Summary(int year, int month, int visits, string updatedAtUtc) => new()
        {
            Year = year,
            Month = month,
            VisitCount = visits,
            UpdatedAtUtc = DateTimeOffset.Parse(updatedAtUtc, System.Globalization.CultureInfo.InvariantCulture)
        };
        require(MyDrRequestEstimator.AverageVisitsPerMonth([], today) == MyDrRequestEstimator.FallbackVisitsPerMonth &&
                MyDrRequestEstimator.AverageVisitsPerMonth(
                [
                    Summary(2026, 10, 500, "2026-11-10T12:00:00Z"),
                    Summary(2026, 11, 601, "2026-12-01T12:00:00Z"),
                    new MyDrMonthSummary()
                ], today) == 551,
            "Średnia liczba wizyt MyDR do szacunku kosztu jest niepoprawna.");
        // Bieżący miesiąc (2. dnia ok. 20 wizyt) i miesiąc policzony przed
        // swoim końcem nie mogą zaniżać średniej, a z nią kosztu historii.
        require(MyDrRequestEstimator.AverageVisitsPerMonth(
                [
                    Summary(2026, 12, 20, "2026-12-02T08:00:00Z"),
                    Summary(2026, 11, 550, "2026-12-01T08:00:00Z"),
                    Summary(2026, 9, 100, "2026-09-20T12:00:00Z")
                ], today) == 550,
            "Średnia wizyt MyDR uwzględnia bieżący albo niepełny miesiąc i zaniża koszt historii.");
        require(MyDrRequestEstimator.AverageVisitsPerMonth([Summary(2026, 12, 20, "2026-12-02T08:00:00Z")], today) ==
                MyDrRequestEstimator.FallbackVisitsPerMonth,
            "Bez pełnych miesięcy szacunek MyDR nie używa wartości zastępczej.");

        // Pełne przeliczenie bez cache i podsumowania (nowe konto, odtworzona
        // historia): średnia proporcjonalnie do minionych dni, a nie ok. 0.
        var current = new DateOnly(2026, 12, 1);
        var midMonth = new DateOnly(2026, 12, 15);
        require(MyDrRequestEstimator.ExpectedVisits(current, midMonth, 620) == 300 &&
                MyDrRequestEstimator.ExpectedVisits(new DateOnly(2026, 10, 1), midMonth, 620) == 620,
            "Oczekiwana liczba wizyt bieżącego miesiąca MyDR nie jest proporcjonalna do minionych dni.");
        require(MyDrRequestEstimator.ServiceRequestsForMonth(current, midMonth, 620, 0, 0, 0, forceRefresh: true) == 300 &&
                MyDrRequestEstimator.ServiceRequestsForMonth(current, midMonth, 620, 280, 30, 290, forceRefresh: true) == 260 &&
                MyDrRequestEstimator.ServiceRequestsForMonth(new DateOnly(2026, 8, 1), midMonth, 620, 100, 0, 0, forceRefresh: false) == 520,
            "Szacunek zapytań o usługi MyDR dla miesiąca bez danych jest zaniżony.");
        require(MyDrRequestEstimator.ExceedsConfirmedEstimate(1150, 2200) &&
                !MyDrRequestEstimator.ExceedsConfirmedEstimate(1150, 1500) &&
                !MyDrRequestEstimator.ExceedsConfirmedEstimate(10, 40) &&
                MyDrRequestEstimator.ExceedsConfirmedEstimate(3, 300),
            "Dokładny koszt MyDR wyraźnie wyższy od potwierdzonego nie wymaga ponownej zgody.");

        // Nieudany zapis licznika blokuje operacje tak jak nieczytelny plik.
        var unsaved = new MyDrRequestEstimate([current], 10, 4800) { UsageProblem = MyDrUsageProblem.NotSaved };
        require(!unsaved.WithinManualLimit &&
                unsaved.UsageLine == MyDrRequestBudget.UsageNotSavedText &&
                unsaved.RefusalMessage == MyDrRequestBudget.UsageNotSavedMessage &&
                MyDrRequestBudget.UsageProblemMessage(MyDrUsageProblem.None) is null &&
                MyDrRequestBudget.UsageProblemMessage(MyDrUsageProblem.Unreadable) == MyDrRequestBudget.UsageUnreadableMessage,
            "Niezapisany licznik zapytań MyDR nie wstrzymuje ręcznych operacji.");

        // Ponowienie automatycznej próby (lista do wczoraj) nie zastępuje
        // kwoty bieżącego miesiąca policzonej dziś ręcznie łącznie z dzisiejszymi wizytami.
        var previous = new Dictionary<string, MyDrMonthSummary>
        {
            ["2026-12"] = Summary(2026, 12, 40, "2026-12-15T07:05:00Z"),
            ["2026-11"] = Summary(2026, 11, 550, "2026-12-14T07:00:00Z")
        };
        var computed = new Dictionary<string, MyDrMonthSummary>
        {
            ["2026-12"] = Summary(2026, 12, 35, "2026-12-15T07:15:00Z"),
            ["2026-11"] = Summary(2026, 11, 551, "2026-12-15T07:15:00Z")
        };
        MyDrMonthArchive.KeepCurrentMonthComputedToday(previous, computed, midMonth);
        require(!computed.ContainsKey("2026-12") && computed.ContainsKey("2026-11"),
            "Automatyczne ponowienie zastępuje dzisiejszą kwotę bieżącego miesiąca MyDR niższą.");
        var yesterdays = new Dictionary<string, MyDrMonthSummary> { ["2026-12"] = Summary(2026, 12, 30, "2026-12-14T07:05:00Z") };
        var fresh = new Dictionary<string, MyDrMonthSummary> { ["2026-12"] = Summary(2026, 12, 35, "2026-12-15T07:15:00Z") };
        MyDrMonthArchive.KeepCurrentMonthComputedToday(yesterdays, fresh, midMonth);
        require(fresh.ContainsKey("2026-12"), "Codzienna synchronizacja MyDR nie aktualizuje wczorajszej kwoty bieżącego miesiąca.");
    }

    private static async Task TestPageSizeAndRequestHookAsync(Action<bool, string> require)
    {
        var sentRequests = 0;
        var hookCalls = 0;
        var tokens = 0;
        var pageSizes = new List<string>();
        using var handler = new DelegateHandler((message, _) =>
        {
            sentRequests++;
            var path = message.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/o/token/", StringComparison.Ordinal))
            {
                tokens++;
                return Task.FromResult(Json($$"""{"expires_in":36000,"access_token":"access-{{tokens}}","token_type":"Bearer","scope":"external_api","requires_2fa":false}"""));
            }
            if (path.EndsWith("/visits/", StringComparison.Ordinal))
            {
                var query = message.RequestUri!.Query;
                pageSizes.Add(query.Split('&').Single(part => part.StartsWith("page_size=", StringComparison.Ordinal)));
                // Serwer po cichu przycina stronę do 1 wyniku: count i last_page
                // prowadzą przez wszystkie strony mimo większego page_size.
                var page = query.Contains("&page=2", StringComparison.Ordinal) ? 2 : 1;
                return Task.FromResult(page == 1
                    ? Json("""{"current_page":1,"last_page":2,"count":2,"next":"x","results":[{"id":31,"doctor":1,"date":"2026-11-02","state":"Zakończona","visit_kind":"Prywatna","latest_modification":"a"}]}""")
                    : Json("""{"current_page":2,"last_page":2,"count":2,"next":null,"results":[{"id":32,"doctor":1,"date":"2026-11-03","state":"Zakończona","visit_kind":"Prywatna","latest_modification":"b"}]}"""));
            }
            // Pierwsza próba usług: wygasły token (401) → logowanie i powtórzenie.
            if (path.EndsWith("/visits/31/services/", StringComparison.Ordinal) &&
                message.Headers.Authorization?.Parameter == "access-1")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            return Task.FromResult(Json("[]"));
        });

        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero, beforeRequest: () => hookCalls++);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var visits = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token);
        _ = await client.GetVisitServicesAsync(31, timeout.Token);
        require(visits.Count == 2 && pageSizes.All(size => size == "page_size=500") && pageSizes.Count == 2,
            "Lista wizyt MyDR nie używa strony 500 albo gubi wizyty przy przyciętej stronie.");
        require(tokens == 2 && sentRequests == 6 && hookCalls == sentRequests,
            "Licznik zapytań MyDR nie obejmuje logowania, stron, usług i powtórzenia po 401.");
    }

    private static async Task TestPageSizeFallbackAsync(Action<bool, string> require)
    {
        var listRequests = new List<string>();
        using var handler = new DelegateHandler((message, _) =>
        {
            var path = message.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/o/token/", StringComparison.Ordinal))
                return Task.FromResult(Json("""{"expires_in":36000,"access_token":"access","token_type":"Bearer","scope":"external_api","requires_2fa":false}"""));
            var query = message.RequestUri?.Query ?? string.Empty;
            listRequests.Add(query);
            // Serwer odrzuca rozmiar strony powyżej 100.
            if (query.Contains("page_size=500", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            return Task.FromResult(Json("""{"current_page":1,"last_page":1,"count":1,"next":null,"results":[{"id":41,"doctor":1,"date":"2026-11-02","state":"Zakończona","visit_kind":"Prywatna","latest_modification":"a"}]}"""));
        });

        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var visits = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token, maximumListingAttempts: 2);
        require(visits.Count == 1 && listRequests.Count == 2 && client.ListingPageSize == MyDrApiClient.LegacyPageSize &&
                listRequests[1].Contains("page_size=100", StringComparison.Ordinal),
            "Odrzucony rozmiar strony 500 nie przełącza listy wizyt MyDR na sprawdzone 100.");

        using var legacy = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero) { ListingPageSize = MyDrApiClient.LegacyPageSize };
        listRequests.Clear();
        _ = await legacy.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token);
        require(listRequests.Count == 1, "Zapamiętany rozmiar strony 100 nie jest używany przez kolejny klient MyDR.");
    }

    // Zmiana listy w trakcie stronicowania (404 na dalszej stronie, brakująca
    // wizyta) nie może na stałe przełączać klienta na stronę 100; sprzeczny
    // z count last_page nadal przełącza.
    private static async Task TestListingRaceKeepsPageSizeAsync(Action<bool, string> require)
    {
        const string visitA = """{"id":51,"doctor":1,"date":"2026-11-02","state":"Zakończona","visit_kind":"Prywatna","latest_modification":"a"}""";
        const string visitB = """{"id":52,"doctor":1,"date":"2026-11-03","state":"Zakończona","visit_kind":"Prywatna","latest_modification":"b"}""";
        async Task<(int Visits, List<string> Queries, int PageSize)> RunScenario(Func<int, string, HttpResponseMessage> respond)
        {
            var queries = new List<string>();
            using var handler = new DelegateHandler((message, _) =>
            {
                var path = message.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.EndsWith("/o/token/", StringComparison.Ordinal))
                    return Task.FromResult(Json("""{"expires_in":36000,"access_token":"access","token_type":"Bearer","scope":"external_api","requires_2fa":false}"""));
                var query = message.RequestUri?.Query ?? string.Empty;
                queries.Add(query);
                return Task.FromResult(respond(queries.Count, query));
            });
            var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
            using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero) { ListingRetryDelay = TimeSpan.Zero };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var visits = await client.GetPrivateVisitsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), timeout.Token, maximumListingAttempts: 2);
            return (visits.Count, queries, client.ListingPageSize);
        }

        // 1) Lista skróciła się między stronami: strona 2 zwraca 404.
        var shrink = await RunScenario((call, _) => call switch
        {
            1 => Json($$"""{"current_page":1,"last_page":2,"count":3,"next":"x","results":[{{visitA}},{{visitB}}]}"""),
            2 => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => Json($$"""{"current_page":1,"last_page":1,"count":2,"next":null,"results":[{{visitA}},{{visitB}}]}""")
        });
        require(shrink.Visits == 2 && shrink.Queries.Count == 3 && shrink.PageSize == MyDrApiClient.PreferredPageSize &&
                shrink.Queries.All(query => query.Contains("page_size=500", StringComparison.Ordinal)),
            "404 na dalszej stronie listy MyDR przełączył klienta na stronę 100 zamiast ponowić listę.");

        // 2) Wizyta przesunięta w trakcie pobierania: count większy niż zebrane wizyty.
        var shortfall = await RunScenario((call, _) => call == 1
            ? Json($$"""{"current_page":1,"last_page":1,"count":3,"next":null,"results":[{{visitA}},{{visitB}}]}""")
            : Json($$"""{"current_page":1,"last_page":1,"count":2,"next":null,"results":[{{visitA}},{{visitB}}]}"""));
        require(shortfall.Visits == 2 && shortfall.Queries.Count == 2 && shortfall.PageSize == MyDrApiClient.PreferredPageSize &&
                shortfall.Queries.All(query => query.Contains("page_size=500", StringComparison.Ordinal)),
            "Brakująca wizyta na liście MyDR przełączyła klienta na stronę 100 zamiast ponowić listę.");

        // 3) last_page sprzeczny z count i faktycznym rozmiarem strony: odrzucenie rozmiaru.
        var mismatch = await RunScenario((_, query) => query.Contains("page_size=500", StringComparison.Ordinal)
            ? Json($$"""{"current_page":1,"last_page":4,"count":4,"next":"x","results":[{{visitA}},{{visitB}}]}""")
            : Json($$"""{"current_page":1,"last_page":1,"count":2,"next":null,"results":[{{visitA}},{{visitB}}]}"""));
        require(mismatch.Visits == 2 && mismatch.Queries.Count == 2 && mismatch.PageSize == MyDrApiClient.LegacyPageSize,
            "Numeracja stron MyDR sprzeczna z rozmiarem strony nie przełącza listy na stronę 100.");
    }

    private static async Task TestAccessTokenReuseAsync(Action<bool, string> require)
    {
        var tokenRequests = 0;
        var usedTokens = new List<string?>();
        using var handler = new DelegateHandler((message, _) =>
        {
            var path = message.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/o/token/", StringComparison.Ordinal))
            {
                tokenRequests++;
                return Task.FromResult(Json("""{"expires_in":36000,"access_token":"fresh","token_type":"Bearer","scope":"external_api","refresh_token":"TEST_ONLY_ROTATED","requires_2fa":false}"""));
            }
            usedTokens.Add(message.Headers.Authorization?.Parameter);
            return Task.FromResult(message.Headers.Authorization?.Parameter == "revoked"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : Json("[]"));
        });

        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lease = new MyDrAccessTokenLease("kept", DateTimeOffset.UtcNow.AddHours(9));
        require(!lease.ToString().Contains("kept", StringComparison.Ordinal), "Access Token MyDR trafia do tekstu diagnostycznego.");
        using (var reusing = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero, reusableAccessToken: lease))
        {
            _ = await reusing.GetVisitServicesAsync(1, timeout.Token);
            require(tokenRequests == 0 && usedTokens.SequenceEqual(["kept"]) && reusing.ExportAccessToken()?.AccessToken == "kept",
                "Ważny Access Token MyDR z poprzedniej operacji nie został użyty ponownie.");
        }

        // Unieważniony token: 401 → leniwe logowanie, zapis rotacji, powtórzenie.
        string? persisted = null;
        usedTokens.Clear();
        using (var revoked = new MyDrApiClient(credentials, handler, rotated => persisted = rotated, TimeSpan.Zero,
                   new MyDrAccessTokenLease("revoked", DateTimeOffset.UtcNow.AddHours(9))))
        {
            _ = await revoked.GetVisitServicesAsync(1, timeout.Token);
            require(tokenRequests == 1 && persisted == "TEST_ONLY_ROTATED" && usedTokens.SequenceEqual(["revoked", "fresh"]) &&
                    revoked.ExportAccessToken()?.AccessToken == "fresh",
                "Odrzucony zapamiętany token MyDR nie uruchamia logowania z zapisem nowego Refresh Tokena.");
        }

        // Token tuż przed wygaśnięciem nie jest używany.
        usedTokens.Clear();
        using (var expiring = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero,
                   reusableAccessToken: new MyDrAccessTokenLease("old", DateTimeOffset.UtcNow.AddSeconds(30))))
        {
            _ = await expiring.GetVisitServicesAsync(1, timeout.Token);
            require(tokenRequests == 2 && usedTokens.SequenceEqual(["fresh"]),
                "Wygasający Access Token MyDR został użyty zamiast nowego logowania.");
        }
        require(lease.IsUsableAt(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10)) &&
                !new MyDrAccessTokenLease("x", DateTimeOffset.UtcNow.AddMinutes(5)).IsUsableAt(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10)),
            "Margines bezpieczeństwa ważności Access Tokena MyDR nie działa.");
    }

    private static async Task TestBudgetHookStopsBeforeSendingAsync(Action<bool, string> require)
    {
        var sent = 0;
        using var handler = new DelegateHandler((_, _) =>
        {
            sent++;
            return Task.FromResult(Json("[]"));
        });
        var credentials = new MyDrCredentials { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh" };
        using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.Zero,
            reusableAccessToken: new MyDrAccessTokenLease("kept", DateTimeOffset.UtcNow.AddHours(9)),
            beforeRequest: () => throw new MyDrRequestBudgetException("Limit.", isAutomaticStop: true));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            _ = await client.GetVisitServicesAsync(1, timeout.Token);
            require(false, "Klient MyDR zignorował lokalny limit zapytań.");
        }
        catch (MyDrRequestBudgetException exception)
        {
            require(sent == 0 && exception.IsAutomaticStop, "Żądanie MyDR zostało wysłane mimo osiągnięcia lokalnego limitu.");
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
