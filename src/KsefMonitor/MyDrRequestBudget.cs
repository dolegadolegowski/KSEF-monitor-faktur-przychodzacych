using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace KsefMonitor;

// Bezpłatny pakiet API MyDR to mniej niż 5000 zapytań w miesiącu
// kalendarzowym (odnawiany na początku miesiąca). Lokalne progi zostawiają
// zapas na zapytania, których aplikacja nie widzi (np. inne integracje).
internal static class MyDrRequestBudget
{
    public const int MonthlyQuota = 5000;
    // Automatyczna synchronizacja nie startuje i zatrzymuje się na tym progu.
    public const int AutomaticLimit = 4500;
    // Ręczne operacje odmawiają, gdy szacunek przekroczyłby ten próg.
    public const int ManualLimit = 4800;

    public static string FormatUsage(int requests) =>
        FormattableString.Invariant($"Zapytania MyDR w tym miesiącu: {requests} / {MonthlyQuota} (licznik tej aplikacji)");

    public static bool WouldExceedManualLimit(int currentUsage, int estimatedRequests) =>
        (long)Math.Max(0, currentUsage) + Math.Max(0, estimatedRequests) > ManualLimit;

    public static string ManualRefusalMessage(int currentUsage, int estimatedRequests) =>
        FormattableString.Invariant(
            $"Operacja wymagałaby ok. {estimatedRequests} zapytań do MyDR, a w tym miesiącu aplikacja wysłała już {currentUsage} z {MonthlyQuota}. Aby nie przekroczyć bezpłatnego limitu, ręczne operacje są blokowane powyżej {ManualLimit} zapytań. Spróbuj w przyszłym miesiącu.");

    public static string HigherCostDeclinedMessage(int exactRequests) =>
        FormattableString.Invariant(
            $"Przerwano przed pobraniem usług wizyt: operacja wymagałaby ok. {exactRequests} zapytań do MyDR, więcej niż szacowano. Ostatnie kwoty pozostają bez zmian.");

    public static string HigherCostQuestion(int estimatedRequests, int exactRequests, int currentUsage) =>
        FormattableString.Invariant(
            $"Po pobraniu listy wizyt dokładny koszt operacji to ok. {exactRequests} zapytań do MyDR (łącznie z już wysłanymi), a szacowano ok. {estimatedRequests}.\n{FormatUsage(currentUsage)}\nBezpłatny pakiet MyDR to mniej niż {MonthlyQuota} zapytań miesięcznie.\n\nKontynuować?");

    public static string AutomaticStopMessage(int currentUsage) =>
        FormattableString.Invariant(
            $"Wstrzymano automatyczne pobieranie MyDR: w tym miesiącu wysłano już {currentUsage} z {MonthlyQuota} zapytań (próg {AutomaticLimit}). Ostatnie kwoty pozostają bez zmian; pobieranie wznowi się w przyszłym miesiącu.");

    public const string UsageUnreadableMessage =
        "Nie udało się odczytać licznika zapytań MyDR (mydr-usage.json). Aby nie przekroczyć bezpłatnego limitu, zapytania do MyDR są wstrzymane do czasu poprawnego odczytu pliku. Dane nie zostały usunięte; aplikacja ponowi odczyt automatycznie.";

    public const string UsageUnreadableText = "Licznik zapytań MyDR jest chwilowo nieczytelny — zapytania wstrzymane";

    public const string UsageNotSavedMessage =
        "Nie udało się zapisać licznika zapytań MyDR (mydr-usage.json), np. plik jest tylko do odczytu albo brakuje uprawnień do folderu danych. Aby po ponownym uruchomieniu licznik nie zaniżył liczby wysłanych zapytań, zapytania do MyDR są wstrzymane do czasu poprawnego zapisu. Aplikacja ponowi zapis automatycznie.";

    public const string UsageNotSavedText = "Licznik zapytań MyDR nie został zapisany na dysku — zapytania wstrzymane";

    public static string? UsageProblemMessage(MyDrUsageProblem problem) => problem switch
    {
        MyDrUsageProblem.Unreadable => UsageUnreadableMessage,
        MyDrUsageProblem.NotSaved => UsageNotSavedMessage,
        _ => null
    };

    public static string? UsageProblemText(MyDrUsageProblem problem) => problem switch
    {
        MyDrUsageProblem.Unreadable => UsageUnreadableText,
        MyDrUsageProblem.NotSaved => UsageNotSavedText,
        _ => null
    };

    public static string MonthKeyFor(DateTimeOffset utcNow, TimeZoneInfo? timeZone = null)
    {
        var date = MyDrDailySchedule.GetWarsawDate(utcNow, timeZone);
        return MyDrMonthKey.Create(date.Year, date.Month);
    }
}

// Szacunek kosztu ręcznej operacji pokazywany przed jej potwierdzeniem.
internal sealed record MyDrRequestEstimate(IReadOnlyList<DateOnly> Months, int EstimatedRequests, int CurrentUsage)
{
    // Plik licznika nieczytelny albo niezapisany: operacja jest wstrzymana
    // niezależnie od szacunku.
    public MyDrUsageProblem UsageProblem { get; init; }
    public bool IsNeeded => Months.Count > 0;
    public bool WithinManualLimit => UsageProblem == MyDrUsageProblem.None && !MyDrRequestBudget.WouldExceedManualLimit(CurrentUsage, EstimatedRequests);
    public string UsageLine => MyDrRequestBudget.UsageProblemText(UsageProblem) ?? MyDrRequestBudget.FormatUsage(CurrentUsage);
    public string RefusalMessage => MyDrRequestBudget.UsageProblemMessage(UsageProblem)
        ?? MyDrRequestBudget.ManualRefusalMessage(CurrentUsage, EstimatedRequests);
}

// Licznik zapytań, któremu nie można ufać — zapytania do MyDR są wstrzymane.
internal enum MyDrUsageProblem
{
    None,
    // Plik istnieje, ale nie dał się odczytać (zapis od zera skasowałby licznik).
    Unreadable,
    // Zapis się nie powiódł (po restarcie odczyt dałby zaniżoną wartość).
    NotSaved
}

internal sealed class MyDrRequestBudgetException : Exception
{
    public MyDrRequestBudgetException(string message, bool isAutomaticStop)
        : base(message) => IsAutomaticStop = isAutomaticStop;

    public bool IsAutomaticStop { get; }
}

// Niesekretny licznik wszystkich żądań HTTP wysłanych do MyDR w bieżącym
// miesiącu kalendarzowym (czas polski). Niezmienny: każda zmiana tworzy nowy
// obiekt, który jest atomowo zapisywany do mydr-usage.json.
internal sealed class MyDrRequestUsage
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public MyDrRequestUsage(string month, int requests)
    {
        if (!MyDrMonthKey.TryParse(month, out _, out _))
            throw new ArgumentException("Niepoprawny klucz miesiąca.", nameof(month));
        ArgumentOutOfRangeException.ThrowIfNegative(requests);
        Month = month;
        Requests = requests;
    }

    public string Month { get; }
    public int Requests { get; }

    public static MyDrRequestUsage Empty(string month) => new(month, 0);

    // Licznik z innego miesiąca nie dotyczy bieżącego limitu (MyDR odnawia
    // pulę na początku miesiąca), więc odczyt dla nowego miesiąca daje zero.
    public int CountFor(string month) => string.Equals(Month, month, StringComparison.Ordinal) ? Requests : 0;

    public MyDrRequestUsage Increment(string month) =>
        new(month, CountFor(month) == int.MaxValue ? int.MaxValue : CountFor(month) + 1);

    // Wybiera nowszy z dwóch odczytów (plik główny i .bak): późniejszy miesiąc,
    // a w tym samym miesiącu większy licznik — lepiej przeszacować niż zaniżyć.
    public static MyDrRequestUsage? Newer(MyDrRequestUsage? left, MyDrRequestUsage? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        var monthOrder = string.CompareOrdinal(left.Month, right.Month);
        if (monthOrder != 0) return monthOrder > 0 ? left : right;
        return left.Requests >= right.Requests ? left : right;
    }

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
    {
        ["Month"] = Month,
        ["Requests"] = Requests
    }, WriteOptions);

    // Uszkodzony lub obcy plik nie może zatrzymać aplikacji: zwracamy null,
    // a wywołujący sięga po kopię .bak albo zaczyna od zera.
    public static MyDrRequestUsage? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("Month", out var month) || month.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("Requests", out var requests) || requests.ValueKind != JsonValueKind.Number ||
                !requests.TryGetInt32(out var count) || count < 0)
                return null;
            var monthKey = month.GetString();
            return MyDrMonthKey.TryParse(monthKey, out _, out _) ? new MyDrRequestUsage(monthKey!, count) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// Zakres jednego zapytania o listę wizyt i miesiące przeliczane na jego
// podstawie. ListTo może kończyć się przed końcem ostatniego miesiąca.
internal sealed record MyDrListingRange(DateOnly From, DateOnly ListTo, IReadOnlyList<DateOnly> Months)
{
    public bool Contains(DateOnly date) => date >= From && date <= ListTo;
}

internal static class MyDrHistoryPlanner
{
    // Miesiąc „jest” w historii, gdy ma podsumowanie z podziałem na personel.
    // Podsumowanie bez podziału (stary format lub uszkodzone) uzupełniamy.
    public static IReadOnlyList<DateOnly> GetMissingMonths(
        IReadOnlyDictionary<string, MyDrMonthSummary> months,
        DateOnly today,
        int monthsBack,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(months);
        ArgumentOutOfRangeException.ThrowIfNegative(monthsBack);
        var currentMonth = new DateOnly(today.Year, today.Month, 1);
        var result = new List<DateOnly>();
        for (var offset = monthsBack; offset >= 0; offset--)
        {
            var month = currentMonth.AddMonths(-offset);
            if (!months.TryGetValue(MyDrMonthKey.Create(month.Year, month.Month), out var summary) ||
                summary is null || !summary.DoctorBreakdownAvailable ||
                offset > 0 && IsComputedBeforeMonthEnded(summary, month, timeZone))
                result.Add(month);
        }
        return result;
    }

    // Okno dzienne obejmuje tylko bieżący i poprzedni miesiąc, więc miesiąc M
    // jest ostatni raz przeliczany w M+1. Jeśli aplikacja nie działała przez
    // cały M+1 (np. urlop), podsumowanie M zostałoby zamrożone w stanie z
    // ostatniego uruchomienia w M — bez późniejszych wizyt i rozliczeń.
    // Takie podsumowanie (policzone przed końcem miesiąca) traktujemy jak
    // brakujące; uzupełnienie korzysta z cache wizyt, więc kosztuje głównie
    // strony listy.
    internal static bool IsComputedBeforeMonthEnded(MyDrMonthSummary summary, DateOnly month, TimeZoneInfo? timeZone)
    {
        var lastDay = month.AddMonths(1).AddDays(-1);
        return MyDrDailySchedule.GetWarsawDate(summary.UpdatedAtUtc, timeZone) <= lastDay;
    }

    // Brakujące miesiące łączymy w ciągłe zakresy: jedno stronicowane zapytanie
    // na zakres, a miesiące już obecne w archiwum nie są ponownie listowane.
    public static IReadOnlyList<MyDrListingRange> ToListingRanges(IEnumerable<DateOnly> months, DateOnly listUntil)
    {
        ArgumentNullException.ThrowIfNull(months);
        var ordered = months
            .Select(month => new DateOnly(month.Year, month.Month, 1))
            .Where(month => month <= listUntil)
            .Distinct()
            .OrderBy(month => month)
            .ToList();
        var ranges = new List<MyDrListingRange>();
        var run = new List<DateOnly>();
        foreach (var month in ordered)
        {
            if (run.Count > 0 && run[^1].AddMonths(1) != month)
            {
                ranges.Add(CreateRange(run, listUntil));
                run = [];
            }
            run.Add(month);
        }
        if (run.Count > 0) ranges.Add(CreateRange(run, listUntil));
        return ranges;
    }

    private static MyDrListingRange CreateRange(List<DateOnly> run, DateOnly listUntil)
    {
        var lastDay = run[^1].AddMonths(1).AddDays(-1);
        return new MyDrListingRange(run[0], lastDay < listUntil ? lastDay : listUntil, run.ToList());
    }
}

internal static class MyDrRequestEstimator
{
    // Bez historii zakładamy przychodnię średniej wielkości (z zapasem).
    public const int FallbackVisitsPerMonth = 600;
    // Lista obejmuje też wizyty niewykonane (anulowane, rezerwacje).
    private const double ListedToPerformedRatio = 1.25;

    // Średnia wyłącznie z pełnych miesięcy: bieżący miesiąc (np. 20 wizyt 2.
    // dnia) i podsumowania policzone przed końcem miesiąca zaniżałyby średnią,
    // a z nią koszt pokazywany do potwierdzenia — nawet o połowę.
    public static int AverageVisitsPerMonth(IEnumerable<MyDrMonthSummary> summaries, DateOnly today, TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(summaries);
        var currentMonth = new DateOnly(today.Year, today.Month, 1);
        var counts = summaries
            .Where(item => item is not null && item.VisitCount > 0 &&
                           item.Year is >= 1 and <= 9999 && item.Month is >= 1 and <= 12)
            .Select(item => (Summary: item, Month: new DateOnly(item.Year, item.Month, 1)))
            .Where(item => item.Month < currentMonth &&
                           !MyDrHistoryPlanner.IsComputedBeforeMonthEnded(item.Summary, item.Month, timeZone))
            .Select(item => item.Summary.VisitCount)
            .ToList();
        return counts.Count == 0 ? FallbackVisitsPerMonth : (int)Math.Ceiling(counts.Average());
    }

    // Oczekiwana liczba wykonanych wizyt miesiąca bez własnych danych; dla
    // bieżącego miesiąca proporcjonalnie do dni, które już minęły.
    public static int ExpectedVisits(DateOnly month, DateOnly today, int averageVisits)
    {
        var average = Math.Max(0, averageVisits);
        if (month.Year != today.Year || month.Month != today.Month) return average;
        var days = DateTime.DaysInMonth(today.Year, today.Month);
        return (int)Math.Ceiling(average * (double)today.Day / days);
    }

    // Zapytania o usługi dla jednego miesiąca planu o przewidywalnym koszcie
    // (uzupełnianie historii, pełne przeliczenie bieżącego miesiąca).
    public static int ServiceRequestsForMonth(
        DateOnly month,
        DateOnly today,
        int averageVisits,
        int cachedVisits,
        int archivedVisits,
        int summaryVisitCount,
        bool forceRefresh)
    {
        var expected = ExpectedVisits(month, today, averageVisits);
        if (!forceRefresh)
        {
            // Brakujący miesiąc: ok. jedno zapytanie na wykonaną wizytę,
            // pomniejszone o wizyty zachowane w cache z przerwanej próby.
            return Math.Max(0, expected - Math.Max(0, cachedVisits));
        }

        // Pełne przeliczenie: każda znana wizyta miesiąca poza archiwalnymi.
        // Bez cache i podsumowania (nowe konto, odtworzona historia, zerowe
        // podsumowanie 1. dnia) — średnia: inaczej potwierdzony koszt wynosiłby
        // ok. 3 zapytania, a faktyczny setki.
        var known = Math.Max(Math.Max(0, cachedVisits), Math.Max(0, summaryVisitCount));
        if (known == 0) known = expected;
        return Math.Max(0, known - Math.Max(0, archivedVisits));
    }

    // Dokładny koszt (znany po liście wizyt) wyraźnie przekracza szacunek
    // potwierdzony w dialogu: o połowę i co najmniej o 50 zapytań.
    public static bool ExceedsConfirmedEstimate(int confirmedEstimate, int exactRequests)
    {
        var confirmed = Math.Max(0, confirmedEstimate);
        return exactRequests - confirmed >= 50 && exactRequests > confirmed * 1.5;
    }

    public static int ListingPages(int performedVisits, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var listed = (long)Math.Ceiling(Math.Max(0, performedVisits) * ListedToPerformedRatio);
        return (int)Math.Max(1, (listed + pageSize - 1) / pageSize);
    }
}
