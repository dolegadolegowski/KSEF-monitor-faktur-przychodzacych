using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace KsefMonitor;

// Rodzaje kosztów własnych (spoza KSeF). Nazwy są zapisywane w
// manual-costs.json, dlatego muszą pozostać stabilne między wersjami.
internal static class ManualCostKind
{
    public const string Social = "ZUS i składki";
    public const string Taxes = "Podatki";
    public const string Salaries = "Wynagrodzenia";
    public const string Leasing = "Leasing i raty";
    public const string Other = "Inne koszty własne";

    public static IReadOnlyList<string> All { get; } = [Social, Taxes, Salaries, Leasing, Other];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value, StringComparer.Ordinal);

    // Rodzaj nieznany tej wersji (np. dodany w nowszej) liczymy jako „Inne”,
    // ale nie zmieniamy zapisu, aby powrót do nowszej wersji niczego nie gubił.
    public static string Normalize(string? value) => IsKnown(value) ? value! : Other;
}

// Koszt wpisany ręcznie: jednorazowy (tylko StartMonth) albo powtarzany co
// miesiąc od StartMonth do EndMonth włącznie (bez EndMonth = bezterminowo).
internal sealed class ManualCost
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = ManualCostKind.Other;
    public decimal Amount { get; set; }
    public DateOnly StartMonth { get; set; }
    public bool Recurring { get; set; }
    public DateOnly? EndMonth { get; set; }

    public ManualCost Clone() => (ManualCost)MemberwiseClone();

    public bool IsActiveIn(DateOnly month)
    {
        var first = ManualCosts.FirstDay(month);
        var start = ManualCosts.FirstDay(StartMonth);
        if (!Recurring) return first == start;
        return first >= start && (EndMonth is not { } end || first <= ManualCosts.FirstDay(end));
    }
}

internal sealed class ManualCostFile
{
    public int Version { get; set; } = 1;
    public List<ManualCost?>? Costs { get; set; } = [];
}

// Skipped: wpisy odrzucone przy odczycie (np. kwota ≤ 0). Plik z takimi
// wpisami trzeba odłożyć, zanim kolejny zapis go nadpisze.
internal sealed record ManualCostsData(List<ManualCost> Costs, int Skipped);

// CanSave = false: plik istnieje, ale nie dał się odczytać ani bezpiecznie
// odłożyć. Zapis nadpisałby wtedy dane użytkownika, więc edycja jest blokowana.
internal sealed record ManualCostsLoadResult(List<ManualCost> Costs, bool CanSave, string? Warning);

internal enum ManualCostField
{
    Name,
    Kind,
    Amount,
    StartMonth,
    EndMonth
}

internal sealed record ManualCostError(ManualCostField Field, string Message);

internal static class ManualCosts
{
    public const decimal MaxAmount = 100_000_000m;
    public const int MaxNameLength = 80;
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static DateOnly FirstDay(DateOnly date) => new(date.Year, date.Month, 1);

    public static IReadOnlyList<ManualCost> ForMonth(IEnumerable<ManualCost>? costs, DateOnly month) =>
        (costs ?? [])
            .Where(cost => cost.IsActiveIn(month))
            .OrderBy(cost => KindOrder(cost.Kind))
            .ThenBy(cost => cost.Name, StringComparer.Create(Polish, true))
            .ThenBy(cost => cost.Id)
            .ToList();

    // Wszystkie rodzaje (także z zerem), aby kolumny CSV i legenda były stałe.
    public static IReadOnlyDictionary<string, decimal> TotalsByKind(IEnumerable<ManualCost>? costs, DateOnly month)
    {
        var totals = ManualCostKind.All.ToDictionary(kind => kind, _ => 0m, StringComparer.Ordinal);
        foreach (var cost in ForMonth(costs, month))
            totals[ManualCostKind.Normalize(cost.Kind)] += cost.Amount;
        return totals;
    }

    private static int KindOrder(string kind)
    {
        var index = ManualCostKind.All.ToList().IndexOf(ManualCostKind.Normalize(kind));
        return index < 0 ? int.MaxValue : index;
    }

    // Akceptuje zapis polski („1 800,50”, „1.800,50”, „2.500”) i niezależny od kultury
    // („1800.50”, „1,800.50”), z opcjonalnym „zł”/„PLN” na końcu.
    public static bool TryParseAmount(string? text, out decimal amount, out string error)
    {
        amount = 0m;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Podaj kwotę.";
            return false;
        }

        var value = text.Trim();
        foreach (var suffix in new[] { "zł", "zl", "pln" })
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length];
                break;
            }
        value = new string(value.Where(character => !char.IsWhiteSpace(character)).ToArray());
        if (value.StartsWith('-'))
        {
            error = "Kwota musi być większa od zera.";
            return false;
        }

        // O części ułamkowej decyduje liczba cyfr w tekście, nie wartość:
        // inaczej „1.800” albo „12,300” po cichu stałyby się 1,80 i 12,30 zł.
        var lastComma = value.LastIndexOf(',');
        var lastDot = value.LastIndexOf('.');
        var integerPart = value;
        var fraction = string.Empty;
        var hasFraction = false;
        char? groupSeparator = null;
        if (lastComma >= 0 && lastDot >= 0)
        {
            // Późniejszy separator jest dziesiętny, wcześniejszy — separatorem tysięcy.
            var decimalIndex = Math.Max(lastComma, lastDot);
            groupSeparator = lastComma > lastDot ? '.' : ',';
            integerPart = value[..decimalIndex];
            fraction = value[(decimalIndex + 1)..];
            hasFraction = true;
        }
        else if (lastComma >= 0 || lastDot >= 0)
        {
            var separator = lastComma >= 0 ? ',' : '.';
            var index = value.IndexOf(separator);
            if (value.Count(character => character == separator) > 1)
            {
                // „1.800.000” — wyłącznie separatory tysięcy.
                groupSeparator = separator;
            }
            else if (index > 0 && value.Length - index - 1 == 3 && value.All(character => char.IsAsciiDigit(character) || character == separator))
            {
                // Pojedyncza kropka i trzy cyfry to po polsku tysiące („2.500 zł”),
                // tak jak w „1.800.000”; przecinek z trzema cyframi jest niejednoznaczny.
                if (separator == ',')
                {
                    error = "Niejednoznaczna kwota — wpisz np. 1 800 albo 1800,00.";
                    return false;
                }
                groupSeparator = separator;
            }
            else
            {
                integerPart = value[..index];
                fraction = value[(index + 1)..];
                hasFraction = true;
            }
        }

        if (groupSeparator is { } group)
        {
            var groups = integerPart.Split(group);
            if (groups[0].Length is < 1 or > 3 || groups.Skip(1).Any(part => part.Length != 3)) return Invalid(out error);
            integerPart = string.Concat(groups);
        }
        if (integerPart.Length == 0 || !integerPart.All(char.IsAsciiDigit) ||
            (hasFraction && (fraction.Length == 0 || !fraction.All(char.IsAsciiDigit))))
            return Invalid(out error);
        if (fraction.Length > 2)
        {
            error = "Kwota może mieć najwyżej 2 miejsca po przecinku.";
            return false;
        }
        if (!decimal.TryParse(hasFraction ? integerPart + "." + fraction : integerPart,
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
            return Invalid(out error);
        if (parsed <= 0m)
        {
            error = "Kwota musi być większa od zera.";
            return false;
        }
        if (parsed > MaxAmount)
        {
            error = "Kwota jest zbyt duża.";
            return false;
        }
        amount = parsed;
        return true;

        static bool Invalid(out string message)
        {
            message = "Nieprawidłowa kwota. Wpisz np. 1 800,50.";
            return false;
        }
    }

    // null = koszt poprawny; inaczej pole z błędem i komunikat dla użytkownika.
    public static ManualCostError? Validate(ManualCost cost)
    {
        ArgumentNullException.ThrowIfNull(cost);
        if (string.IsNullOrWhiteSpace(cost.Name))
            return new(ManualCostField.Name, "Podaj nazwę kosztu, np. „ZUS” albo „Podatek PIT-5”.");
        if (cost.Name.Trim().Length > MaxNameLength)
            return new(ManualCostField.Name, $"Nazwa może mieć najwyżej {MaxNameLength} znaków.");
        if (!ManualCostKind.IsKnown(cost.Kind)) return new(ManualCostField.Kind, "Wybierz rodzaj kosztu.");
        if (cost.Amount <= 0m) return new(ManualCostField.Amount, "Kwota musi być większa od zera.");
        if (cost.Amount > MaxAmount) return new(ManualCostField.Amount, "Kwota jest zbyt duża.");
        if (decimal.Round(cost.Amount, 2) != cost.Amount)
            return new(ManualCostField.Amount, "Kwota może mieć najwyżej 2 miejsca po przecinku.");
        if (cost.StartMonth == default) return new(ManualCostField.StartMonth, "Wybierz miesiąc.");
        if (cost.Recurring && cost.EndMonth is { } end && FirstDay(end) < FirstDay(cost.StartMonth))
            return new(ManualCostField.EndMonth, "Miesiąc końcowy nie może być wcześniejszy niż początkowy.");
        return null;
    }

    // „Zakończ od tego miesiąca”: koszt powtarzany obowiązuje do poprzedniego
    // miesiąca. null = nie zostaje żadne wystąpienie, wpis należy usunąć.
    public static ManualCost? EndBefore(ManualCost cost, DateOnly month)
    {
        ArgumentNullException.ThrowIfNull(cost);
        var first = FirstDay(month);
        if (!cost.Recurring || first <= cost.StartMonth) return null;
        var ended = cost.Clone();
        var last = first.AddMonths(-1);
        if (ended.EndMonth is not { } end || end > last) ended.EndMonth = last;
        return ended;
    }

    public static string DescribeSchedule(ManualCost cost)
    {
        ArgumentNullException.ThrowIfNull(cost);
        if (!cost.Recurring) return "jednorazowo, " + MonthName(cost.StartMonth);
        var text = "co miesiąc od " + MonthNameGenitive(cost.StartMonth);
        return cost.EndMonth is { } end ? text + " do " + MonthNameGenitive(end) : text + " (bezterminowo)";
    }

    public static string MonthName(DateOnly month) =>
        Polish.DateTimeFormat.MonthNames[month.Month - 1] + " " + month.Year.ToString(CultureInfo.InvariantCulture);

    private static string MonthNameGenitive(DateOnly month) =>
        Polish.DateTimeFormat.MonthGenitiveNames[month.Month - 1] + " " + month.Year.ToString(CultureInfo.InvariantCulture);

    public static byte[] Serialize(IEnumerable<ManualCost> costs)
    {
        ArgumentNullException.ThrowIfNull(costs);
        var file = new ManualCostFile { Costs = costs.Select(cost => (ManualCost?)cost.Clone()).ToList() };
        return JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions);
    }

    public static ManualCostsData Deserialize(string json)
    {
        var file = JsonSerializer.Deserialize<ManualCostFile>(json, JsonOptions)
                   ?? throw new InvalidDataException("Plik kosztów własnych nie zawiera danych.");
        var costs = Normalize(file.Costs, out var skipped);
        return new ManualCostsData(costs, skipped);
    }

    internal static List<ManualCost> Normalize(IEnumerable<ManualCost?>? costs, out int skipped)
    {
        skipped = 0;
        var result = new List<ManualCost>();
        var ids = new HashSet<Guid>();
        foreach (var source in costs ?? [])
        {
            // Najpierw zaokrąglenie: 0,004 zł po zaokrągleniu jest zerem i nie może przejść.
            var amount = source is null ? 0m : decimal.Round(source.Amount, 2, MidpointRounding.AwayFromZero);
            if (source is null || source.StartMonth == default || amount <= 0m || amount > MaxAmount)
            {
                skipped++;
                continue;
            }
            var cost = source.Clone();
            cost.Name = string.IsNullOrWhiteSpace(cost.Name) ? "Koszt własny" : cost.Name.Trim();
            cost.Kind = string.IsNullOrWhiteSpace(cost.Kind) ? ManualCostKind.Other : cost.Kind;
            cost.Amount = amount;
            cost.StartMonth = FirstDay(cost.StartMonth);
            cost.EndMonth = cost.Recurring && cost.EndMonth is { } end ? FirstDay(end) : null;
            if (cost.EndMonth is { } last && last < cost.StartMonth)
            {
                skipped++;
                continue;
            }
            // Brak lub powtórzony identyfikator uniemożliwiłby edycję i usuwanie.
            if (cost.Id == Guid.Empty || !ids.Add(cost.Id))
            {
                cost.Id = Guid.NewGuid();
                ids.Add(cost.Id);
            }
            result.Add(cost);
        }
        return result;
    }
}
