using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace KsefMonitor;

// Kategorie kosztów. Nazwy są zapisywane w report-settings.json, dlatego
// identyfikatory muszą pozostać stabilne między wersjami aplikacji.
internal static class CostCategory
{
    public const string Doctors = "Lekarze";
    public const string Medical = "Materiały medyczne";
    public const string Premises = "Lokal i media";
    public const string Services = "Usługi zewnętrzne";
    public const string Other = "Pozostałe";

    public static IReadOnlyList<string> All { get; } = [Doctors, Medical, Premises, Services, Other];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value, StringComparer.Ordinal);
}

internal sealed class ReportSettings
{
    // Klucz: NIP sprzedawcy (same cyfry) albo „nazwa:<NAZWA>” dla sprzedawców bez NIP-u.
    public Dictionary<string, string> SellerCategories { get; set; } = new(StringComparer.Ordinal);
    public int PeriodMonths { get; set; } = 6;

    // Raporty pokazują 3 lub 6 ostatnich miesięcy (z bieżącym). Dłuższy okres
    // wymagałby pobierania z MyDR historii, na którą nie starcza limitu zapytań.
    public static IReadOnlyList<int> AllowedPeriods { get; } = [3, 6];

    public void NormalizeAfterLoad()
    {
        SellerCategories = (SellerCategories ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && CostCategory.IsKnown(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (!AllowedPeriods.Contains(PeriodMonths)) PeriodMonths = 6;
    }

    public ReportSettings Snapshot() => new()
    {
        SellerCategories = new Dictionary<string, string>(SellerCategories, StringComparer.Ordinal),
        PeriodMonths = PeriodMonths
    };
}

internal sealed record SellerClassification(string Category, bool IsManual, long? MatchedPersonnelId, string? MatchedPersonnelName);

// Rozpoznaje faktury wystawione przez lekarzy. Najpierw stosuje ręczny wybór
// użytkownika, potem dopasowanie imienia i nazwiska osoby z MyDR do nazwy
// sprzedawcy, a na końcu proste słowa kluczowe nazw firm.
internal sealed class SellerClassifier
{
    // Słowa kluczowe dopasowujemy od początku wyrazu, aby „GAZ” nie trafiał
    // w „MAGAZYN”, a „INEA” w „LINEA”. Składnia: „*” na końcu = dowolna
    // końcówka (rdzeń wyrazu), „*” na początku = także wewnątrz wyrazu,
    // bez gwiazdek = cały wyraz.
    private static readonly string[] DoctorKeywords =
    [
        "PRAKTYKA LEKARSK*", "GABINET LEKARSK*", "PRAKTYKA LEKARZ*", "LEKARZ*", "PRAKTYKA PIELEGNIARSK*",
        "PRAKTYKA FIZJOTERAPEUTYCZN*", "GABINET STOMATOLOGICZN*", "PRAKTYKA STOMATOLOGICZN*",
        "PRAKTYKA PSYCHOLOGICZN*", "GABINET PSYCHOLOGICZN*", "INDYWIDUALNA PRAKTYKA*", "SPECJALISTYCZNA PRAKTYKA*"
    ];

    // Sam rdzeń „DEZYNFEKC*” wysyłałby firmy sprzątające i DDD („Usługi
    // Sprzątające i Dezynfekcyjne”) do materiałów, bo ta lista jest sprawdzana
    // przed usługami — tu tylko środki, preparaty i artykuły (także w
    // dopełniaczu: „Hurtownia Środków Dezynfekcyjnych”).
    private static readonly string[] MedicalKeywords =
    [
        "FARMAC*", "APTEK*", "HURTOWNIA MEDYCZN*", "*MEDICAL*", "*PHARMA*", "LABORATORI*", "DIAGNOSTYK*", "SPRZET MEDYCZN*",
        "MATERIALY MEDYCZN*", "ARTYKULY MEDYCZN*", "WYROBY MEDYCZN*", "ZAOPATRZENIE MEDYCZN*", "MATERIALY STOMATOLOGICZN*",
        "MATERIALY OPATRUNKOW*", "OPATRUNK*", "SRODKI DEZYNFEKC*", "SRODKOW DEZYNFEKC*", "PREPARATY DEZYNFEKC*",
        "PREPARATOW DEZYNFEKC*", "ARTYKULY DEZYNFEKC*", "ARTYKULOW DEZYNFEKC*"
    ];

    // Usługi obce typowe dla przychodni. Bez ogólnych słów w rodzaju „OCHRONA”
    // czy „CENTRUM”, które często występują w nazwach podmiotów leczniczych.
    // Frazy wielowyrazowe nie obsługują „*” w środku, więc nazwy firm w
    // dopełniaczu („Ośrodek Medycyny Pracy”, „Firma Utrzymania Czystości”)
    // wymieniamy jawnie. Dezynfekcję jako usługę rozpoznajemy tylko po
    // rzeczowniku („Dezynfekcja Pro”) lub „usługach dezynfekcyjnych” — sam
    // rdzeń zabrałby materiałom dostawców środków o innej odmianie nazwy.
    private static readonly string[] ServicesKeywords =
    [
        "BIURO RACHUNKOW*", "RACHUNKOW*", "KSIEGOW*", "BIURO KSIEGOW*", "DORADZTWO PODATKOW*", "DORADCA PODATKOW*",
        "KANCELARI*", "RADCA PRAWN*", "ADWOKA*", "SPRZATA*", "UTRZYMANIE CZYSTOSCI", "UTRZYMANIA CZYSTOSCI",
        "UTRZYMANIU CZYSTOSCI", "PRALNI*", "UTYLIZAC*", "ODPADOW*", "ODPADY", "STERYLIZAC*", "DEZYNFEKCJA", "DEZYNFEKCJI",
        "DEZYNFEKCJE", "USLUGI DEZYNFEKC*", "USLUG DEZYNFEKC*", "DEZYNSEKC*", "DERATYZAC*", "INFORMATYCZN*",
        "OPROGRAMOWANI*", "SOFTWARE", "HOSTING*", "SERWIS*", "MARKETING*", "REKLAM*", "KURIER*", "POCZTA POLSKA", "INPOST", "DHL", "DPD", "SZKOLENI*", "BHP", "MEDYCYNA PRACY",
        "MEDYCYNY PRACY", "MEDYCYNIE PRACY", "TLUMACZ*"
    ];

    // Operatorów Plus i Play rozpoznajemy po nazwach prawnych (POLKOMTEL, P4),
    // bo same „PLUS”/„PLAY” często występują w nazwach przychodni.
    private static readonly string[] PremisesKeywords =
    [
        "ENERG*", "POLENERGIA", "TAURON", "PGE", "ENEA", "INNOGY", "E.ON", "PGNIG", "GAZ", "GAZOWNI*", "WODOCIAG*", "WODNO*",
        "CIEPL*", "ORANGE POLSKA", "T-MOBILE", "P4", "POLKOMTEL", "NETIA", "VECTRA", "UPC", "INEA", "CZYNSZ*",
        "NIERUCHOMOSC*", "WSPOLNOTA MIESZKANIOWA", "SPOLDZIELNIA MIESZKANIOWA"
    ];

    private readonly IReadOnlyDictionary<string, string> _manual;
    private readonly List<(long Id, string Name, string[] Tokens)> _doctors;

    public SellerClassifier(IReadOnlyDictionary<string, string>? manualCategories, IEnumerable<MyDrDoctorTurnover> knownDoctors)
    {
        _manual = manualCategories ?? new Dictionary<string, string>();
        _doctors = knownDoctors
            .GroupBy(doctor => doctor.PersonnelId)
            .Select(group => group.Last())
            .Select(doctor => (doctor.PersonnelId, doctor.DisplayName, Tokens: Tokenize(doctor.DisplayName)))
            .Where(doctor => doctor.Tokens.Length >= 2)
            .ToList();
    }

    public static string GetSellerKey(StoredInvoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var nip = NipValidator.Normalize(invoice.SellerNip ?? string.Empty);
        if (nip.Length > 0) return nip;
        return "nazwa:" + NormalizeText(invoice.SellerName);
    }

    public SellerClassification Classify(StoredInvoice invoice)
    {
        var doctor = MatchDoctor(invoice.SellerName, out var ambiguousDoctor);
        if (_manual.TryGetValue(GetSellerKey(invoice), out var manual) && CostCategory.IsKnown(manual))
            return new SellerClassification(manual, true, manual == CostCategory.Doctors ? doctor?.Id : null,
                manual == CostCategory.Doctors ? doctor?.Name : null);
        if (doctor is { } matched)
            return new SellerClassification(CostCategory.Doctors, false, matched.Id, matched.Name);
        // Kilka osób z MyDR o tym samym imieniu i nazwisku: to na pewno koszt
        // lekarza, ale nie przypisujemy go do przypadkowej osoby.
        if (ambiguousDoctor)
            return new SellerClassification(CostCategory.Doctors, false, null, null);

        var name = NormalizeText(invoice.SellerName);
        if (DoctorKeywords.Any(keyword => ContainsKeyword(name, keyword)))
            return new SellerClassification(CostCategory.Doctors, false, null, null);
        if (MedicalKeywords.Any(keyword => ContainsKeyword(name, keyword)))
            return new SellerClassification(CostCategory.Medical, false, null, null);
        if (PremisesKeywords.Any(keyword => ContainsKeyword(name, keyword)))
            return new SellerClassification(CostCategory.Premises, false, null, null);
        if (ServicesKeywords.Any(keyword => ContainsKeyword(name, keyword)))
            return new SellerClassification(CostCategory.Services, false, null, null);
        return new SellerClassification(CostCategory.Other, false, null, null);
    }

    private static bool ContainsKeyword(string name, string pattern)
    {
        var anyStart = pattern.StartsWith('*');
        var anyEnd = pattern.EndsWith('*');
        var keyword = pattern.Trim('*');
        if (keyword.Length == 0) return false;
        for (var index = name.IndexOf(keyword, StringComparison.Ordinal);
             index >= 0;
             index = name.IndexOf(keyword, index + 1, StringComparison.Ordinal))
        {
            var end = index + keyword.Length;
            var startOk = anyStart || index == 0 || !char.IsLetterOrDigit(name[index - 1]);
            var endOk = anyEnd || end == name.Length || !char.IsLetterOrDigit(name[end]);
            if (startOk && endOk) return true;
        }
        return false;
    }

    private (long Id, string Name)? MatchDoctor(string? sellerName, out bool ambiguous)
    {
        ambiguous = false;
        if (_doctors.Count == 0 || string.IsNullOrWhiteSpace(sellerName)) return null;
        var sellerTokens = Tokenize(sellerName).ToHashSet(StringComparer.Ordinal);
        (long Id, string Name)? best = null;
        var bestScore = 0;
        foreach (var doctor in _doctors)
        {
            // Wymagamy wszystkich członów imienia i nazwiska, aby „Anna” nie
            // przypisywała faktur każdej firmie z tym słowem w nazwie.
            if (!doctor.Tokens.All(sellerTokens.Contains)) continue;
            var score = doctor.Tokens.Length;
            if (score > bestScore)
            {
                best = (doctor.Id, doctor.Name);
                bestScore = score;
                ambiguous = false;
            }
            else if (score == bestScore && best?.Id != doctor.Id)
            {
                ambiguous = true;
            }
        }
        return ambiguous ? null : best;
    }

    private static string[] Tokenize(string? value) =>
        NormalizeText(value)
            .Split([' ', '-', '.', ',', '"', '\'', '(', ')', '/', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 2 && !Titles.Contains(token))
            .ToArray();

    private static readonly HashSet<string> Titles = new(StringComparer.Ordinal)
    {
        "DR", "LEK", "MED", "PROF", "HAB", "DENT", "STOM", "MGR", "INZ", "SP", "ZOO", "OO", "SC", "SA"
    };

    internal static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var previousSpace = false;
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (character is 'Ł' or 'ł')
            {
                builder.Append('L');
                previousSpace = false;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                if (!previousSpace && builder.Length > 0) builder.Append(' ');
                previousSpace = true;
                continue;
            }
            builder.Append(char.ToUpperInvariant(character));
            previousSpace = false;
        }
        return builder.ToString().TrimEnd();
    }
}

internal sealed record ReportSupplier(
    string Key,
    string Name,
    string Nip,
    string Category,
    bool IsManualCategory,
    string? MatchedDoctor,
    decimal GrossAmount,
    decimal NetAmount,
    int InvoiceCount);

internal sealed record ReportDoctor(
    long? PersonnelId,
    string Name,
    decimal Revenue,
    int VisitCount,
    decimal InvoiceCost,
    int InvoiceCount,
    bool RevenueKnown = true,
    bool CostKnown = true)
{
    // Bez podziału obrotu MyDR albo pełnych faktur KSeF wynik jest nieznany,
    // a nie równy samym fakturom (fałszywa strata) lub samemu obrotowi.
    public decimal? Result => RevenueKnown && CostKnown ? Revenue - InvoiceCost : null;
    public decimal? CostShare => RevenueKnown && CostKnown && Revenue > 0 ? InvoiceCost / Revenue : null;
    public decimal? RevenuePerVisit => RevenueKnown && VisitCount > 0 ? Revenue / VisitCount : null;
}

internal sealed class ReportMonth
{
    public int Year { get; init; }
    public int Month { get; init; }
    public bool IsCurrentMonth { get; init; }
    public decimal? Revenue { get; init; }
    // false: miesiąc sprzed pełnej historii KSeF w cache. Kwoty kosztów są
    // wtedy niepełne i nie mogą udawać zera w dochodzie ani marży.
    public bool CostsKnown { get; init; } = true;
    public int VisitCount { get; init; }
    public int ServiceCount { get; init; }
    public decimal Costs { get; init; }
    public decimal CostsNet { get; init; }
    public decimal CostsVat { get; init; }
    public int InvoiceCount { get; init; }
    public int CorrectionCount { get; init; }
    public int ForeignCurrencyInvoiceCount { get; init; }
    // Costs, CostsByCategory, OtherCosts: wyłącznie faktury KSeF (brutto).
    public IReadOnlyDictionary<string, decimal> CostsByCategory { get; init; } = new Dictionary<string, decimal>();
    // Koszty własne spoza KSeF aktywne w tym miesiącu. Są zawsze znane, ale nie
    // uzupełniają brakujących faktur: bez pełnych danych KSeF dochód pozostaje nieznany.
    public IReadOnlyList<ManualCost> ManualCosts { get; init; } = [];
    public IReadOnlyDictionary<string, decimal> ManualCostsByKind { get; init; } = new Dictionary<string, decimal>();
    public decimal ManualCostsTotal { get; init; }
    public IReadOnlyList<ReportSupplier> Suppliers { get; init; } = [];
    public IReadOnlyList<ReportDoctor> Doctors { get; init; } = [];

    public decimal DoctorCosts => CostsByCategory.TryGetValue(CostCategory.Doctors, out var value) ? value : 0m;
    public decimal OtherCosts => Costs - DoctorCosts;
    // Wszystkie koszty miesiąca: faktury KSeF + koszty własne.
    public decimal TotalCosts => Costs + ManualCostsTotal;
    public decimal? Income => Revenue is { } revenue && CostsKnown ? revenue - TotalCosts : null;
    public decimal? Margin => Revenue is > 0 && Income is { } income ? income / Revenue.Value : null;
    public decimal? RevenuePerVisit => Revenue is { } revenue && VisitCount > 0 ? revenue / VisitCount : null;
    public DateOnly FirstDay => new(Year, Month, 1);
    public string Key => MyDrMonthKey.Create(Year, Month);
}

internal sealed class BusinessReport
{
    public IReadOnlyList<ReportMonth> Months { get; init; } = [];

    public decimal TotalRevenue => Months.Sum(month => month.Revenue ?? 0m);
    public int MonthsWithRevenue => Months.Count(month => month.Revenue is not null);
    // Suma kosztów (KSeF + własne) z miesięcy z pełnymi danymi KSeF.
    public decimal TotalCosts => Months.Where(month => month.CostsKnown).Sum(month => month.TotalCosts);
    public decimal TotalManualCosts => Months.Where(month => month.CostsKnown).Sum(month => month.ManualCostsTotal);
    public int MonthsWithCosts => Months.Count(month => month.CostsKnown);
    public decimal TotalDoctorCosts => Months.Where(month => month.CostsKnown).Sum(month => month.DoctorCosts);

    // Dochód i wskaźniki liczymy tylko z miesięcy, w których znamy zarówno
    // przychód MyDR, jak i pełne koszty KSeF; inaczej licznik i mianownik
    // obejmowałyby różne miesiące.
    public int MonthsWithIncome => Months.Count(month => month.Income is not null);
    public decimal? TotalIncome => MonthsWithIncome == 0
        ? null
        : Months.Sum(month => month.Income ?? 0m);
    public decimal RevenueWithIncome => Months.Where(month => month.Income is not null).Sum(month => month.Revenue ?? 0m);
    public decimal DoctorCostsWithIncome => Months.Where(month => month.Income is not null).Sum(month => month.DoctorCosts);
    public decimal? DoctorCostShare => RevenueWithIncome > 0 ? DoctorCostsWithIncome / RevenueWithIncome : null;

    public ReportMonth? Find(int year, int month) =>
        Months.FirstOrDefault(item => item.Year == year && item.Month == month);
}

internal static class BusinessReportCalculator
{
    public const string BaseCurrency = "PLN";

    public static BusinessReport Build(
        IEnumerable<StoredInvoice> invoices,
        Func<int, int, MyDrMonthSummary?> myDrMonth,
        DateOnly lastMonth,
        int monthCount,
        IReadOnlyDictionary<string, string>? manualCategories,
        DateOnly today,
        IEnumerable<MyDrDoctorTurnover>? knownDoctors = null,
        DateOnly costsCompleteFromMonth = default,
        IReadOnlyList<ManualCost>? manualCosts = null)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(myDrMonth);
        ArgumentOutOfRangeException.ThrowIfLessThan(monthCount, 1);

        var last = new DateOnly(lastMonth.Year, lastMonth.Month, 1);
        var first = last.AddMonths(-(monthCount - 1));
        var summaries = Enumerable.Range(0, monthCount)
            .Select(offset => first.AddMonths(offset))
            .ToDictionary(month => month, month => myDrMonth(month.Year, month.Month));

        // Lista osób z całej dostępnej historii MyDR sprawia, że ten sam
        // dostawca jest klasyfikowany identycznie w wykresie i w szczegółach.
        var doctors = knownDoctors?.ToList() ?? summaries.Values
            .Where(summary => summary is { DoctorBreakdownAvailable: true })
            .OrderBy(summary => summary!.Year * 12 + summary.Month)
            .SelectMany(summary => summary!.DoctorTurnovers)
            .ToList();
        var classifier = new SellerClassifier(manualCategories, doctors);

        // Jedna klasyfikacja na dostawcę (NIP) według najnowszej faktury.
        // Różne zapisy nazwy sprzedawcy nie mogą dzielić jego kosztów między
        // kategorie, tabelę lekarzy i wiersz dostawcy.
        var allInvoices = invoices.ToList();
        var classifications = allInvoices
            .GroupBy(SellerClassifier.GetSellerKey, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => classifier.Classify(group
                    .OrderByDescending(invoice => invoice.IssueDate)
                    .ThenByDescending(invoice => invoice.PermanentStorageDate ?? DateTimeOffset.MinValue)
                    .ThenByDescending(invoice => invoice.KsefNumber, StringComparer.Ordinal)
                    .First()),
                StringComparer.Ordinal);
        var completeFrom = new DateOnly(costsCompleteFromMonth.Year, costsCompleteFromMonth.Month, 1);

        var invoicesByMonth = allInvoices
            .Where(invoice => invoice.IssueDate != DateOnly.MinValue)
            .GroupBy(invoice => new DateOnly(invoice.IssueDate.Year, invoice.IssueDate.Month, 1))
            .ToDictionary(group => group.Key, group => group.ToList());

        var months = new List<ReportMonth>(monthCount);
        foreach (var (month, summary) in summaries.OrderBy(pair => pair.Key))
        {
            invoicesByMonth.TryGetValue(month, out var monthInvoices);
            months.Add(BuildMonth(month, monthInvoices ?? [], summary, classifications, month >= completeFrom, today, manualCosts));
        }

        return new BusinessReport { Months = months };
    }

    private static ReportMonth BuildMonth(
        DateOnly month,
        List<StoredInvoice> invoices,
        MyDrMonthSummary? summary,
        IReadOnlyDictionary<string, SellerClassification> classifications,
        bool costsKnown,
        DateOnly today,
        IReadOnlyList<ManualCost>? manualCosts)
    {
        var domestic = invoices
            .Where(invoice => string.Equals(invoice.Currency, BaseCurrency, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var byCategory = CostCategory.All.ToDictionary(category => category, _ => 0m, StringComparer.Ordinal);
        var suppliers = new Dictionary<string, (StoredInvoice Sample, SellerClassification Class, decimal Gross, decimal Net, int Count)>(StringComparer.Ordinal);
        var doctorCosts = new Dictionary<long, (decimal Amount, int Count)>();
        var unmatchedDoctorSuppliers = new Dictionary<string, (string Name, decimal Amount, int Count)>(StringComparer.Ordinal);

        foreach (var invoice in domestic)
        {
            var key = SellerClassifier.GetSellerKey(invoice);
            var classification = classifications[key];
            byCategory[classification.Category] += invoice.GrossAmount;
            suppliers[key] = suppliers.TryGetValue(key, out var existing)
                ? (existing.Sample, existing.Class, existing.Gross + invoice.GrossAmount, existing.Net + invoice.NetAmount, existing.Count + 1)
                : (invoice, classification, invoice.GrossAmount, invoice.NetAmount, 1);

            if (classification.Category != CostCategory.Doctors) continue;
            if (classification.MatchedPersonnelId is { } personnelId)
            {
                doctorCosts.TryGetValue(personnelId, out var cost);
                doctorCosts[personnelId] = (cost.Amount + invoice.GrossAmount, cost.Count + 1);
            }
            else
            {
                unmatchedDoctorSuppliers.TryGetValue(key, out var cost);
                unmatchedDoctorSuppliers[key] = (DisplaySeller(invoice), cost.Amount + invoice.GrossAmount, cost.Count + 1);
            }
        }

        var doctors = new List<ReportDoctor>();
        var breakdownAvailable = summary is { DoctorBreakdownAvailable: true };
        if (summary is { DoctorBreakdownAvailable: true })
        {
            foreach (var turnover in summary.DoctorTurnovers)
            {
                doctorCosts.Remove(turnover.PersonnelId, out var cost);
                doctors.Add(new ReportDoctor(turnover.PersonnelId, turnover.DisplayName, turnover.GrossAmount,
                    turnover.VisitCount, cost.Amount, cost.Count, RevenueKnown: true, CostKnown: costsKnown));
            }
        }
        // Lekarz rozpoznany po nazwisku, ale bez obrotu w tym miesiącu. Zero
        // obrotu jest pewne tylko wtedy, gdy MyDR podał podział na lekarzy.
        foreach (var (personnelId, cost) in doctorCosts)
        {
            var name = suppliers.Values
                .Select(supplier => supplier.Class)
                .FirstOrDefault(item => item.MatchedPersonnelId == personnelId)?.MatchedPersonnelName;
            doctors.Add(new ReportDoctor(personnelId, name ?? MyDrPersonnelName.Fallback(personnelId), 0m, 0, cost.Amount, cost.Count,
                RevenueKnown: breakdownAvailable, CostKnown: costsKnown));
        }
        // Faktury bez dopasowania do osoby z MyDR: obrotu nie da się przypisać.
        foreach (var (_, cost) in unmatchedDoctorSuppliers)
            doctors.Add(new ReportDoctor(null, cost.Name, 0m, 0, cost.Amount, cost.Count, RevenueKnown: false, CostKnown: costsKnown));

        var supplierRows = suppliers
            .Select(pair => new ReportSupplier(
                pair.Key,
                DisplaySeller(pair.Value.Sample),
                pair.Value.Sample.SellerNip ?? string.Empty,
                pair.Value.Class.Category,
                pair.Value.Class.IsManual,
                pair.Value.Class.MatchedPersonnelName,
                pair.Value.Gross,
                pair.Value.Net,
                pair.Value.Count))
            .OrderByDescending(item => item.GrossAmount)
            .ThenBy(item => item.Name, StringComparer.Create(CultureInfo.GetCultureInfo("pl-PL"), true))
            .ToList();

        var currentMonth = new DateOnly(today.Year, today.Month, 1);
        var activeManual = KsefMonitor.ManualCosts.ForMonth(manualCosts, month);
        return new ReportMonth
        {
            Year = month.Year,
            Month = month.Month,
            IsCurrentMonth = month == currentMonth,
            Revenue = summary?.GrossAmount,
            CostsKnown = costsKnown,
            VisitCount = summary?.VisitCount ?? 0,
            ServiceCount = summary?.ServiceCount ?? 0,
            Costs = domestic.Sum(invoice => invoice.GrossAmount),
            CostsNet = domestic.Sum(invoice => invoice.NetAmount),
            CostsVat = domestic.Sum(invoice => invoice.VatAmount),
            InvoiceCount = domestic.Count,
            CorrectionCount = domestic.Count(invoice => invoice.InvoiceType.StartsWith("Kor", StringComparison.OrdinalIgnoreCase)),
            ForeignCurrencyInvoiceCount = invoices.Count - domestic.Count,
            CostsByCategory = byCategory,
            ManualCosts = activeManual,
            ManualCostsByKind = KsefMonitor.ManualCosts.TotalsByKind(activeManual, month),
            ManualCostsTotal = activeManual.Sum(cost => cost.Amount),
            Suppliers = supplierRows,
            Doctors = doctors
                .OrderByDescending(item => item.Revenue)
                .ThenByDescending(item => item.InvoiceCost)
                .ToList()
        };
    }

    private static string DisplaySeller(StoredInvoice invoice) =>
        string.IsNullOrWhiteSpace(invoice.SellerName) ? invoice.SellerNip : invoice.SellerName.Trim();

    public static string ToCsv(BusinessReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var culture = CultureInfo.GetCultureInfo("pl-PL");
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(';', new[]
        {
            "Miesiąc", "Przychód MyDR brutto", "Koszty brutto", "Koszty netto", "VAT", "Koszty lekarzy",
            "Pozostałe koszty", "Dochód", "Marża %", "Wizyty", "Przychód na wizytę", "Faktury"
        }.Concat(CostCategory.All.Select(category => "Kategoria: " + category))
        // Nowe kolumny dopisujemy na końcu, aby nie przesuwać istniejących.
        // „Koszty brutto” to nadal same faktury KSeF; dochód obejmuje też koszty własne.
         .Concat(ManualCostKind.All.Select(kind => "Koszty własne: " + kind))
         .Append("Koszty własne razem")
         .Append("Koszty razem (KSeF + własne)")));
        foreach (var month in report.Months)
        {
            string Money(decimal? value) => value is { } amount ? amount.ToString("0.00", culture) : string.Empty;
            // Miesiąc bez pełnych danych KSeF: puste komórki kosztów zamiast
            // niepełnych kwot, które w arkuszu wyglądałyby na prawdziwe.
            decimal? Cost(decimal value) => month.CostsKnown ? value : null;
            var cells = new List<string>
            {
                month.Key,
                Money(month.Revenue),
                Money(Cost(month.Costs)),
                Money(Cost(month.CostsNet)),
                Money(Cost(month.CostsVat)),
                Money(Cost(month.DoctorCosts)),
                Money(Cost(month.OtherCosts)),
                Money(month.Income),
                month.Margin is { } margin ? (margin * 100m).ToString("0.0", culture) : string.Empty,
                month.VisitCount.ToString(culture),
                Money(month.RevenuePerVisit),
                month.CostsKnown ? month.InvoiceCount.ToString(culture) : string.Empty
            };
            cells.AddRange(CostCategory.All.Select(category =>
                Money(Cost(month.CostsByCategory.TryGetValue(category, out var value) ? value : 0m))));
            // Koszty własne są znane zawsze; suma łączna tylko przy pełnych danych KSeF.
            cells.AddRange(ManualCostKind.All.Select(kind =>
                Money(month.ManualCostsByKind.TryGetValue(kind, out var value) ? value : 0m)));
            cells.Add(Money(month.ManualCostsTotal));
            cells.Add(Money(Cost(month.TotalCosts)));
            builder.AppendLine(string.Join(';', cells.Select(EscapeCsv)));
        }
        return builder.ToString();
    }

    private static string EscapeCsv(string value)
    {
        // Ochrona przed formułami po otwarciu w arkuszu kalkulacyjnym.
        if (value.Length > 0 && value[0] is '=' or '+' or '@' && !decimal.TryParse(value, NumberStyles.Any, CultureInfo.GetCultureInfo("pl-PL"), out _))
            value = "'" + value;
        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }
}
