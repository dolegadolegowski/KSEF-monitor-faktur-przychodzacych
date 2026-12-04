using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KsefMonitor;

// Kontrole wydania (opublikowany EXE, publiczny kanał GitHub) uruchamiają
// tylko swój zakres. Pełny zestaw testów przechodzi wcześniej w osobnym kroku,
// a jego ponowne wykonanie po publikacji mogłoby oznaczyć wydanie jako
// nieudane z powodu niezwiązanego, chwilowego błędu (np. testu tempa żądań).
var releaseCheckRan = false;
if (args.Contains("--live-github", StringComparer.Ordinal))
{
    var expectedTagIndex = Array.IndexOf(args, "--expected-tag");
    Require(expectedTagIndex >= 0 && expectedTagIndex + 1 < args.Length,
        "Opcja --live-github wymaga --expected-tag vMAJOR.MINOR.PATCH.");
    await UpdaterSmokeTests.RunLiveGitHubCheckAsync(args[expectedTagIndex + 1], Require);
    releaseCheckRan = true;
}
var publishedExeIndex = Array.IndexOf(args, "--published-exe");
var expectedVersionIndex = Array.IndexOf(args, "--expected-version");
if (publishedExeIndex >= 0 || expectedVersionIndex >= 0)
{
    Require(publishedExeIndex >= 0 && publishedExeIndex + 1 < args.Length &&
            expectedVersionIndex >= 0 && expectedVersionIndex + 1 < args.Length,
        "Opcje kontroli EXE wymagają --published-exe PATH i --expected-version VERSION.");
    UpdaterSmokeTests.CheckPublishedExecutable(args[publishedExeIndex + 1], args[expectedVersionIndex + 1], Require);
    releaseCheckRan = true;
}
if (releaseCheckRan)
{
    Console.WriteLine("KSeFMonitor release checks: OK");
    return 0;
}

const string sampleInvoice = """
<?xml version="1.0" encoding="utf-8"?>
<Faktura xmlns="http://crd.gov.pl/wzor/2025/06/25/13775/">
  <Podmiot1><DaneIdentyfikacyjne><NIP>5265877635</NIP><Nazwa>Sprzedawca Testowy</Nazwa></DaneIdentyfikacyjne></Podmiot1>
  <Podmiot2><DaneIdentyfikacyjne><NIP>1234563218</NIP><Nazwa>Nabywca Testowy</Nazwa></DaneIdentyfikacyjne></Podmiot2>
  <Fa>
    <KodWaluty>PLN</KodWaluty><P_1>2026-08-01</P_1><P_2>FV/1/08/2026</P_2>
    <FaWiersz><NrWierszaFa>1</NrWierszaFa><P_7>Usługa testowa</P_7><P_8A>szt.</P_8A><P_8B>2</P_8B><P_9A>100.00</P_9A><P_11>200.00</P_11><P_12>23</P_12></FaWiersz>
  </Fa>
</Faktura>
""";

var parsed = InvoiceXmlReader.Parse(sampleInvoice);
Require(parsed.Summary["Numer faktury"] == "FV/1/08/2026", "Nie odczytano numeru faktury.");
Require(parsed.Summary["Sprzedawca"] == "Sprzedawca Testowy", "Nie odczytano sprzedawcy.");
Require(parsed.Lines.Count == 1, "Nie odczytano pozycji faktury.");
Require(parsed.Lines[0].Description == "Usługa testowa", "Nie odczytano opisu pozycji.");
Require(parsed.Lines[0].Quantity == "2", "Nie odczytano ilości pozycji FA(3).");
Require(parsed.Lines[0].Unit == "szt.", "Nie odczytano jednostki miary pozycji FA(3).");
Require(parsed.Lines[0].UnitNetPrice == "100.00", "Nie odczytano ceny netto pozycji FA(3).");
Require(parsed.Lines[0].NetAmount == "200.00", "Nie odczytano wartości netto pozycji FA(3).");
Require(parsed.Lines[0].VatAmount == "46.00", "Nie wyliczono opcjonalnej kwoty VAT pozycji FA(3).");
Require(parsed.Lines[0].GrossAmount == "246.00", "Nie wyliczono wartości brutto pozycji FA(3).");
Require(parsed.Lines[0].IsVatAmountCalculated && parsed.Lines[0].IsGrossAmountCalculated,
    "Wyliczone kwoty pozycji nie zostały oznaczone jako pochodne.");
Require(parsed.Fields.Count > 10, "Nie spłaszczono wszystkich pól XML.");
TestGrossLineVariant();
TestCalculatedLineAmounts();
TestPefUblLineVariant();
TestA4Pagination();
TestPaymentStatus();
TestLocalInvoiceFilters();
TestPdfStructure();
TestMonthlyInvoiceSummary();
TestInvoiceAmountSortKey();
TestInvoiceNewState();
TestNewBadgeExpiresNextDay();
TestBusinessReport();
TestSellerClassifier();
TestBusinessReportDataGaps();
TestManualCosts();
TestBusinessReportManualCosts();
TestSellerKeywordBoundaries();
TestMyDrMonthArchive();
TestStateContextIsolation();
TestStatusBanner();
TestUserFacingErrors();
TestApplicationLog();
TestMyDrStateAndSchedule();
TestMyDrDoctorTurnovers();
TestApiTrafficPolicies();
TestAtomicMyDrStateReplacement();
TestStorageReadFailureClassification();
Require(NipValidator.IsValid("526-587-76-35"), "Walidacja poprawnego NIP-u nie działa.");
Require(!NipValidator.IsValid("5265877634"), "Walidacja błędnego NIP-u nie działa.");
Require(!NipValidator.IsValid("0000000000"), "Walidacja zaakceptowała techniczny, niepoprawny NIP.");
Require(!NipValidator.IsValid("ABC5265877635"), "Walidacja zaakceptowała niedozwolone znaki w NIP-ie.");
Require(AppSettings.GetBaseUri() == new Uri("https://api.ksef.mf.gov.pl/v2/"), "Aplikacja nie używa produkcyjnego endpointu KSeF.");
await TestKsefProtocolAsync();
await TestMyDrProtocolAsync();
await TestMyDrRetryAndPacingAsync();
await UpdaterSmokeTests.RunAsync(Require);
CompatibilitySmokeTests.Run(Require);
await CompatibilitySmokeTests.RunAsync(Require);
MyDrBudgetSmokeTests.Run(Require);
await MyDrBudgetSmokeTests.RunAsync(Require);
SellerKeywordSmokeTests.Run(Require);

Console.WriteLine("KSeFMonitor smoke tests: OK");
return 0;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void TestGrossLineVariant()
{
    const string xml = """
    <Faktura xmlns="http://crd.gov.pl/wzor/2025/06/25/13775/">
      <Fa><FaWiersz>
        <NrWierszaFa>1</NrWierszaFa><P_7>Towar brutto</P_7><P_8A>szt.</P_8A><P_8B>3</P_8B>
        <P_9B>123.00</P_9B><P_10>3.00</P_10><P_11A>366.00</P_11A><P_11Vat>68.44</P_11Vat><P_12>23</P_12>
      </FaWiersz></Fa>
    </Faktura>
    """;

    var line = InvoiceXmlReader.Parse(xml).Lines[0];
    Require(line.Quantity == "3", "Nie odczytano ilości w wariancie brutto FA(3).");
    Require(line.UnitGrossPrice == "123.00", "Nie odczytano ceny brutto FA(3).");
    Require(line.Discount == "3.00", "Nie odczytano rabatu FA(3).");
    Require(line.GrossAmount == "366.00", "Nie odczytano wartości brutto FA(3).");
    Require(line.VatAmount == "68.44", "Nie odczytano kwoty VAT FA(3).");
    Require(!line.IsGrossAmountCalculated && !line.IsVatAmountCalculated,
        "Jawne kwoty FA(3) zostały błędnie oznaczone jako wyliczone.");
}

static void TestCalculatedLineAmounts()
{
    var netLine = ParseFaLine("<P_11>54.79</P_11><P_12>23</P_12>");
    Require(netLine.VatAmount == "12.60" && netLine.GrossAmount == "67.39",
        "Nie wyliczono VAT i brutto z P_11 oraz P_12 zgodnie z zaokrągleniem do groszy.");

    var grossLine = ParseFaLine("<P_11A>123.00</P_11A><P_12>23</P_12>");
    Require(grossLine.VatAmount == "23.00" && grossLine.GrossAmount == "123.00",
        "Nie wyliczono VAT dla wariantu ceny brutto P_11A.");

    var explicitVat = ParseFaLine("<P_11>100.00</P_11><P_11Vat>22.99</P_11Vat><P_12>23</P_12>");
    Require(explicitVat.VatAmount == "22.99" && explicitVat.GrossAmount == "122.99",
        "Jawna kwota P_11Vat nie otrzymała pierwszeństwa przed wyliczeniem.");
    Require(!explicitVat.IsVatAmountCalculated && explicitVat.IsGrossAmountCalculated,
        "Niepoprawnie oznaczono pochodzenie jawnego VAT lub wyliczonego brutto.");

    var correction = ParseFaLine("<P_11>-54.79</P_11><P_12>23</P_12>");
    Require(correction.VatAmount == "-12.60" && correction.GrossAmount == "-67.39",
        "Nie wyliczono poprawnie ujemnej pozycji korekty.");

    foreach (var (net, rate, expectedVat, expectedGross) in new[]
             {
                 ("40.65", "23", "9.35", "50.00"),
                 ("0.50", "23", "0.12", "0.62"),
                 ("-0.50", "23", "-0.12", "-0.62"),
                 ("0.10", "5", "0.01", "0.11"),
                 ("100.00", "8", "8.00", "108.00"),
                 ("-162.60", "23", "-37.40", "-200.00")
             })
    {
        var line = ParseFaLine($"<P_11>{net}</P_11><P_12>{rate}</P_12>");
        Require(line.VatAmount == expectedVat && line.GrossAmount == expectedGross,
            $"Niepoprawne zaokrąglenie dla {net} przy stawce {rate}%.");
    }

    foreach (var zeroRate in new[] { "0 KR", "0 WDT", "0 EX" })
    {
        var line = ParseFaLine($"<P_11>10.00</P_11><P_12>{zeroRate}</P_12>");
        Require(line.VatAmount == "0.00" && line.GrossAmount == "10.00",
            $"Nie obsłużono zerowej stawki VAT: {zeroRate}.");
    }

    foreach (var nonTaxable in new[] { "zw", "oo", "np I", "np II" })
    {
        var line = ParseFaLine($"<P_11>10.00</P_11><P_12>{nonTaxable}</P_12>");
        Require(string.IsNullOrEmpty(line.VatAmount) && line.GrossAmount == "10.00",
            $"Niepoprawnie przedstawiono pozycję nieopodatkowaną: {nonTaxable}.");
        Require(!line.IsVatAmountCalculated && line.IsGrossAmountCalculated,
            $"Niepoprawnie oznaczono pochodzenie kwot pozycji: {nonTaxable}.");
    }

    var ossLine = ParseFaLine("<P_11>100.00</P_11><P_12_XII>19</P_12_XII>");
    Require(ossLine.VatAmount == "19.00" && ossLine.GrossAmount == "119.00",
        "Nie wyliczono wartości dla stawki P_12_XII.");

    var incomplete = ParseFaLine("<P_11>10.00</P_11>");
    Require(string.IsNullOrEmpty(incomplete.VatAmount) && string.IsNullOrEmpty(incomplete.GrossAmount),
        "Brakująca stawka została bezpodstawnie zastąpiona wyliczoną kwotą.");

    var invalid = ParseFaLine("<P_11>wartość</P_11><P_12>nieznana</P_12>");
    Require(string.IsNullOrEmpty(invalid.VatAmount) && string.IsNullOrEmpty(invalid.GrossAmount),
        "Niepoprawne dane pozycji zostały bezpodstawnie użyte do wyliczenia.");

    var grossWithoutRate = ParseFaLine("<P_11A>2000.00</P_11A>");
    Require(grossWithoutRate.GrossAmount == "2000.00" && string.IsNullOrEmpty(grossWithoutRate.VatAmount),
        "Jawna wartość P_11A bez stawki nie została zachowana.");
}

static InvoiceLine ParseFaLine(string fields)
{
    var xml = $"<Faktura><Fa><FaWiersz><NrWierszaFa>1</NrWierszaFa>{fields}</FaWiersz></Fa></Faktura>";
    return InvoiceXmlReader.Parse(xml).Lines.Single();
}

static void TestPefUblLineVariant()
{
    const string xml = """
    <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
             xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
             xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
      <cac:InvoiceLine>
        <cbc:ID>7</cbc:ID>
        <cbc:InvoicedQuantity unitCode="H87">4</cbc:InvoicedQuantity>
        <cbc:LineExtensionAmount currencyID="PLN">200.00</cbc:LineExtensionAmount>
        <cac:TaxTotal><cbc:TaxAmount currencyID="PLN">46.00</cbc:TaxAmount></cac:TaxTotal>
        <cac:Item><cbc:Name>Pozycja PEF</cbc:Name><cac:ClassifiedTaxCategory><cbc:Percent>23</cbc:Percent></cac:ClassifiedTaxCategory></cac:Item>
        <cac:Price><cbc:PriceAmount currencyID="PLN">50.00</cbc:PriceAmount></cac:Price>
      </cac:InvoiceLine>
    </Invoice>
    """;

    var line = InvoiceXmlReader.Parse(xml).Lines[0];
    Require(line.Number == "7", "Nie odczytano numeru pozycji PEF/UBL.");
    Require(line.Description == "Pozycja PEF", "Nie odczytano opisu pozycji PEF/UBL.");
    Require(line.Quantity == "4", "Nie odczytano ilości pozycji PEF/UBL.");
    Require(line.Unit == "H87", "Nie odczytano jednostki pozycji PEF/UBL.");
    Require(line.UnitNetPrice == "50.00", "Nie odczytano ceny pozycji PEF/UBL.");
    Require(line.NetAmount == "200.00", "Nie odczytano wartości pozycji PEF/UBL.");
    Require(line.VatAmount == "46.00", "Nie odczytano kwoty VAT pozycji PEF/UBL.");
    Require(line.GrossAmount == "246.00", "Nie wyliczono wartości brutto pozycji PEF/UBL.");
    Require(line.VatRate == "23", "Nie odczytano stawki VAT pozycji PEF/UBL.");
}

static void TestA4Pagination()
{
    var shortInvoice = Enumerable.Range(1, 8)
        .Select(index => new InvoiceLine(index.ToString(CultureInfo.InvariantCulture), $"Pozycja {index}", "1", "szt.", "10.00", string.Empty,
            string.Empty, "10.00", string.Empty, "2.30", "23"))
        .ToList();
    Require(InvoicePagePlanner.Plan(shortInvoice).Count == 1, "Typowa krótka faktura została niepotrzebnie podzielona na strony.");

    var lines = Enumerable.Range(1, 48)
        .Select(index => new InvoiceLine(
            index.ToString(CultureInfo.InvariantCulture),
            index % 7 == 0 ? new string('A', 240) : $"Pozycja {index}",
            "1",
            "szt.",
            "10.00",
            string.Empty,
            string.Empty,
            "10.00",
            string.Empty,
            "2.30",
            "23"))
        .ToList();

    var pages = InvoicePagePlanner.Plan(lines);
    Require(pages.Count > 1, "Długi dokument nie został podzielony na strony A4.");
    Require(pages[0].IsFirst && pages[^1].IsLast, "Niepoprawne oznaczenie pierwszej lub ostatniej strony A4.");
    Require(pages.Sum(page => page.Lines.Count) == lines.Count, "Paginacja A4 zgubiła pozycje faktury.");
    Require(pages.SelectMany(page => page.Lines).Select(line => line.Number).SequenceEqual(lines.Select(line => line.Number)),
        "Paginacja A4 zmieniła kolejność pozycji faktury.");

    var oversized = new InvoiceLine("1", new string('X', 20_000), "1", "szt.", "1.00", string.Empty,
        string.Empty, "1.00", string.Empty, "0.23", "23");
    var oversizedPages = InvoicePagePlanner.Plan([oversized]);
    Require(InvoicePagePlanner.EstimateLineHeight(oversized) <= 600,
        "Ekstremalnie długi opis może wyjść poza stronę A4.");
    Require(oversizedPages.SelectMany(page => page.Lines).Single() == oversized,
        "Paginacja zgubiła pozycję z bardzo długim opisem.");
}

static void TestPaymentStatus()
{
    InvoiceDocument Parse(string payment) => InvoiceXmlReader.Parse(
        $"<Faktura><Fa><P_15>123.00</P_15>{payment}</Fa></Faktura>");
    var unknown = Parse("");
    Require(!unknown.Summary.ContainsKey("Do zapłaty"), "Brak statusu zapłaty został zastąpiony należnością.");
    Require(Parse("<Platnosc><Zaplacono>1</Zaplacono></Platnosc>").Summary["Do zapłaty"] == "0.00",
        "Opłacona faktura nadal pokazuje należność.");
    Require(Parse("<Platnosc><ZnacznikZaplatyCzesciowej>2</ZnacznikZaplatyCzesciowej></Platnosc>").Summary["Do zapłaty"] == "0.00",
        "Pełna zapłata w częściach nie została rozpoznana.");
    var partial = Parse("<Platnosc><ZnacznikZaplatyCzesciowej>1</ZnacznikZaplatyCzesciowej>" +
        "<ZaplataCzesciowa><KwotaZaplatyCzesciowej>23</KwotaZaplatyCzesciowej></ZaplataCzesciowa></Platnosc>");
    Require(decimal.Parse(partial.Summary["Do zapłaty"], CultureInfo.InvariantCulture) == 100,
        "Płatność częściowa nie pomniejsza salda dokumentu.");
    Require(!Parse("<Platnosc><ZnacznikZaplatyCzesciowej>1</ZnacznikZaplatyCzesciowej>" +
        "<ZaplataCzesciowa><KwotaZaplatyCzesciowej>999</KwotaZaplatyCzesciowej></ZaplataCzesciowa></Platnosc>")
        .Summary.ContainsKey("Do zapłaty"), "Niepoprawna suma wpłat wyznaczyła fałszywe saldo.");
}

static void TestLocalInvoiceFilters()
{
    var invoice = new StoredInvoice
    {
        KsefNumber = "KSEF-123", InvoiceNumber = "FV/10/2026", SellerName = "Klinika Żółta", SellerNip = "5265877635",
        IssueDate = new DateOnly(2026, 10, 5), GrossAmount = -123m, Currency = "PLN", InvoiceType = "Kor",
        DiscoveredAtUtc = DateTimeOffset.UtcNow
    };
    var filter = new InvoiceListFilter(2026, 10, "klinika", true, true, "PLN");
    Require(filter.Matches(invoice), "Wyszukiwanie i połączone filtry nie znajdują korekty.");
    Require((filter with { Search = "526-587-76-35" }).Matches(invoice), "NIP z separatorami nie działa.");
    Require(!(filter with { Currency = "EUR" }).Matches(invoice), "Filtr waluty miesza kwoty.");
    Require(!(filter with { Month = 9 }).Matches(invoice), "Filtr miesiąca przepuszcza inne daty.");
    var row = new InvoiceRow { Source = invoice };
    var notifications = 0;
    row.PropertyChanged += (_, _) => notifications++;
    var updated = invoice.Snapshot();
    updated.ViewedAtUtc = DateTimeOffset.UtcNow;
    row.Update(updated);
    Require(!row.IsNew && notifications == 1 && !filter.Matches(row.Source), "Otwarta faktura nie aktualizuje oznaczenia i filtra NOWE.");
}

static void TestPdfStructure()
{
    using var buffer = new MemoryStream();
    InvoicePdfWriter.Write(buffer, [new InvoicePageImage([255, 216, 255, 217], 1, 1)]);
    var text = Encoding.Latin1.GetString(buffer.ToArray());
    Require(text.StartsWith("%PDF-1.4", StringComparison.Ordinal) && text.Contains("/Count 1", StringComparison.Ordinal),
        "Eksport nie tworzy dokumentu PDF.");
    var start = text.IndexOf("xref\n", StringComparison.Ordinal);
    var pointer = text.IndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
    Require(long.Parse(text[pointer..].Split('\n')[0], CultureInfo.InvariantCulture) == start,
        "Tabela odnośników PDF ma niepoprawne położenie.");
    var entries = text[start..].Split('\n').Skip(3).Take(5).ToList();
    for (var index = 0; index < entries.Count; index++)
    {
        var offset = int.Parse(entries[index][..10], CultureInfo.InvariantCulture);
        Require(text[offset..].StartsWith($"{index + 1} 0 obj", StringComparison.Ordinal), "Odnośnik obiektu PDF jest niepoprawny.");
    }
}

static void TestStateContextIsolation()
{
    var attempt = DateTimeOffset.UtcNow.AddMinutes(-10);
    var apiBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
    var blockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
    var lastDownloadAttempt = DateTimeOffset.UtcNow.AddSeconds(-2);
    var state = new AppState
    {
        ContextNip = "5265877635",
        HistoryMonthsBack = 3,
        HistoricalBackfillBeforeIssueDate = new DateOnly(2026, 7, 1),
        LastSuccessfulSyncUtc = DateTimeOffset.UtcNow,
        PermanentStorageHwmDate = DateTimeOffset.UtcNow,
        ApiBlockedUntilUtc = apiBlockedUntil,
        InvoiceDownloadBlockedUntilUtc = blockedUntil,
        LastInvoiceDownloadAttemptUtc = lastDownloadAttempt,
        InvoiceDownloadAttemptsUtc = [attempt],
        Invoices = new Dictionary<string, StoredInvoice>(StringComparer.Ordinal)
        {
            ["OLD-KSEF-NUMBER"] = new StoredInvoice
            {
                KsefNumber = "OLD-KSEF-NUMBER",
                XmlDownloadFailureCount = 2,
                NextXmlDownloadAttemptUtc = blockedUntil
            }
        }
    };

    var snapshot = state.Snapshot();
    state.Invoices["OLD-KSEF-NUMBER"].SellerName = "Zmieniony sprzedawca";
    Require(string.IsNullOrEmpty(snapshot.Invoices["OLD-KSEF-NUMBER"].SellerName),
        "Migawka stanu współdzieli mutowalną fakturę z aktywnym cache.");
    Require(snapshot.HistoryMonthsBack == 3, "Migawka stanu zgubiła wersję zakresu historii.");
    Require(snapshot.HistoricalBackfillBeforeIssueDate == new DateOnly(2026, 7, 1),
        "Migawka stanu zgubiła znacznik uzupełniania historii.");
    Require(snapshot.InvoiceDownloadBlockedUntilUtc == blockedUntil,
        "Migawka stanu zgubiła czas blokady pobierania zwrócony przez KSeF.");
    Require(snapshot.ApiBlockedUntilUtc == apiBlockedUntil &&
            snapshot.LastInvoiceDownloadAttemptUtc == lastDownloadAttempt &&
            snapshot.Invoices["OLD-KSEF-NUMBER"].XmlDownloadFailureCount == 2 &&
            snapshot.Invoices["OLD-KSEF-NUMBER"].NextXmlDownloadAttemptUtc == blockedUntil,
        "Migawka stanu zgubiła globalny lub dokumentowy backoff API.");

    Require(!state.BindToContext("5265877635"), "Ponowne przypisanie tego samego NIP-u zmieniło cache.");
    Require(state.Invoices.Count == 1, "Cache został usunięty bez zmiany kontekstu.");
    Require(state.BindToContext("1234563218"), "Zmiana NIP-u nie została wykryta.");
    Require(state.Invoices.Count == 0, "Faktury poprzedniego NIP-u pozostały w cache.");
    Require(state.PermanentStorageHwmDate is null && state.LastSuccessfulSyncUtc is null,
        "Punkt synchronizacji poprzedniego NIP-u nie został wyzerowany.");
    Require(state.HistoricalBackfillBeforeIssueDate is null,
        "Zmiana NIP-u zachowała znacznik migracji poprzedniego kontekstu.");
    Require(state.InvoiceDownloadBlockedUntilUtc is null,
        "Zmiana NIP-u zachowała blokadę pobierania poprzedniego kontekstu.");
    Require(state.ApiBlockedUntilUtc == apiBlockedUntil,
        "Zmiana NIP-u usunęła globalną blokadę API i mogłaby ominąć Retry-After.");
    Require(state.InvoiceDownloadAttemptsUtc.SequenceEqual([attempt]),
        "Zmiana kontekstu usunęła licznik limitu pobierania API.");
}

static void TestMonthlyInvoiceSummary()
{
    var invoices = new[]
    {
        new StoredInvoice { GrossAmount = 1234.50m, Currency = "PLN" },
        new StoredInvoice { GrossAmount = 100.25m, Currency = "pln" },
        new StoredInvoice { GrossAmount = 90m, Currency = " EUR " },
        new StoredInvoice { GrossAmount = 10m, Currency = string.Empty }
    };

    var totals = MonthlyInvoiceSummary.CalculateGrossTotals(invoices);
    Require(totals.Count == 2, "Podsumowanie nie rozdzieliło walut.");
    Require(totals[0] == new CurrencyTotal("PLN", 1344.75m),
        "Podsumowanie nie znormalizowało lub nie zsumowało kwot PLN.");
    Require(totals[1] == new CurrencyTotal("EUR", 90m),
        "Podsumowanie nie obliczyło kwoty EUR.");
    var expectedPln = 1344.75m.ToString("N2", CultureInfo.GetCultureInfo("pl-PL"));
    Require(MonthlyInvoiceSummary.FormatGrossTotals(invoices) == $"Łącznie brutto: {expectedPln} PLN  •  90,00 EUR",
        "Podsumowanie nie używa polskiego formatu kwot.");
    Require(MonthlyInvoiceSummary.FormatGrossTotals(Array.Empty<StoredInvoice>()) == "Łącznie brutto: 0,00 PLN",
        "Pusty miesiąc nie ma jednoznacznego podsumowania.");
}

static void TestInvoiceAmountSortKey()
{
    decimal[] input = [-120m, -318m, -57.98m, 0m, 1000m, 1237.86m, 101.98m];
    var rows = input.Select(amount => new InvoiceRow
    {
        Source = new StoredInvoice { GrossAmount = amount, Currency = "PLN" }
    }).ToList();

    Require(rows.OrderBy(row => row.GrossAmountSortValue).Select(row => row.GrossAmountSortValue)
            .SequenceEqual(input.OrderBy(amount => amount)),
        "Klucz sortowania kwoty brutto nie sortuje wartości liczbowo rosnąco.");
    Require(rows.OrderByDescending(row => row.GrossAmountSortValue).Select(row => row.GrossAmountSortValue)
            .SequenceEqual(input.OrderByDescending(amount => amount)),
        "Klucz sortowania kwoty brutto nie sortuje wartości liczbowo malejąco.");

    var expected = $"{1000m.ToString("N2", CultureInfo.GetCultureInfo("pl-PL"))} PLN";
    Require(rows.Single(row => row.GrossAmountSortValue == 1000m).GrossAmount == expected,
        "Poprawka sortowania zmieniła polski format wyświetlanej kwoty.");
}

static void TestInvoiceNewState()
{
    var invoice = new StoredInvoice { KsefNumber = "KSEF-NEW", InvoiceNumber = "FV/NEW/1", DiscoveredAtUtc = DateTimeOffset.UtcNow };
    var row = new InvoiceRow { Source = invoice };
    Require(invoice.IsNew && row.IsNew && row.NewLabel == "NOWA",
        "Nowa faktura nie otrzymała spójnego oznaczenia w modelu wiersza.");

    var unopenedSnapshot = invoice.Snapshot();
    invoice.ViewedAtUtc = DateTimeOffset.UtcNow;
    Require(!invoice.IsNew && !row.IsNew && string.IsNullOrEmpty(row.NewLabel),
        "Oznaczenie NOWA nie zniknęło po pierwszym otwarciu faktury.");
    Require(unopenedSnapshot.IsNew,
        "Zmiana oryginalnej faktury zmodyfikowała wcześniejszą migawkę listy.");
    Require(!invoice.Snapshot().IsNew,
        "Nowa migawka nie zachowała informacji o obejrzeniu faktury.");
}

static void TestNewBadgeExpiresNextDay()
{
    // Zima (CET, UTC+1): 23:30 w Warszawie to 22:30 UTC.
    var winter = new StoredInvoice { KsefNumber = "KSEF-DAY", DiscoveredAtUtc = DateTimeOffset.Parse("2026-12-04T22:30:00Z", CultureInfo.InvariantCulture) };
    Require(winter.IsNewAt(DateTimeOffset.Parse("2026-12-04T22:59:00Z", CultureInfo.InvariantCulture)),
        "Faktura odkryta dzisiaj nie ma oznaczenia NOWA.");
    Require(!winter.IsNewAt(DateTimeOffset.Parse("2026-12-04T23:01:00Z", CultureInfo.InvariantCulture)),
        "Oznaczenie NOWA nie znika o północy czasu polskiego (CET).");
    Require(!winter.IsNewAt(DateTimeOffset.Parse("2026-12-06T10:00:00Z", CultureInfo.InvariantCulture)),
        "Oznaczenie NOWA pozostaje w kolejnych dniach.");

    // Lato (CEST, UTC+2): 00:30 w Warszawie to jeszcze poprzedni dzień w UTC.
    var summer = new StoredInvoice { KsefNumber = "KSEF-SUMMER", DiscoveredAtUtc = DateTimeOffset.Parse("2026-07-10T22:30:00Z", CultureInfo.InvariantCulture) };
    Require(summer.IsNewAt(DateTimeOffset.Parse("2026-07-11T09:00:00Z", CultureInfo.InvariantCulture)),
        "Faktura odkryta po północy CEST nie jest NOWA w tym samym dniu czasu polskiego.");
    Require(!summer.IsNewAt(DateTimeOffset.Parse("2026-07-11T22:00:00Z", CultureInfo.InvariantCulture)),
        "Oznaczenie NOWA nie znika o północy czasu polskiego (CEST).");

    var viewed = winter.Snapshot();
    viewed.ViewedAtUtc = DateTimeOffset.Parse("2026-12-04T22:40:00Z", CultureInfo.InvariantCulture);
    Require(!viewed.IsNewAt(DateTimeOffset.Parse("2026-12-04T22:45:00Z", CultureInfo.InvariantCulture)),
        "Otwarta faktura nadal ma oznaczenie NOWA.");
    Require(!new StoredInvoice().IsNewAt(DateTimeOffset.UtcNow),
        "Faktura bez daty odkrycia otrzymała oznaczenie NOWA.");

    var json = System.Text.Json.JsonSerializer.Serialize(new StoredInvoice { KsefNumber = "X", DiscoveredAtUtc = DateTimeOffset.UtcNow });
    Require(!json.Contains("\"IsNew\"", StringComparison.Ordinal), "Wyliczane oznaczenie NOWA jest zapisywane w cache.");
}

static StoredInvoice ReportInvoice(string number, string seller, string nip, DateOnly date, decimal gross, string currency = "PLN", string type = "VAT") => new()
{
    KsefNumber = number, InvoiceNumber = number, SellerName = seller, SellerNip = nip, IssueDate = date,
    GrossAmount = gross, NetAmount = Math.Round(gross / 1.23m, 2), VatAmount = gross - Math.Round(gross / 1.23m, 2),
    Currency = currency, InvoiceType = type, DiscoveredAtUtc = DateTimeOffset.UtcNow
};

static MyDrMonthSummary ReportMyDrMonth(int year, int month, decimal amount, params (long Id, string Name, decimal Amount, int Visits)[] doctors) => new()
{
    Year = year, Month = month, GrossAmount = amount, VisitCount = doctors.Sum(d => d.Visits), ServiceCount = doctors.Sum(d => d.Visits),
    DoctorBreakdownAvailable = true,
    DoctorTurnovers = doctors.Select(d => new MyDrDoctorTurnover { PersonnelId = d.Id, DisplayName = d.Name, GrossAmount = d.Amount, VisitCount = d.Visits }).ToList()
};

static void TestBusinessReport()
{
    var invoices = new List<StoredInvoice>
    {
        ReportInvoice("K1", "Indywidualna Praktyka Lekarska Jan Kowalski", "5265877635", new DateOnly(2026, 11, 3), 6000m),
        ReportInvoice("K2", "Tauron Sprzedaż sp. z o.o.", "6783121174", new DateOnly(2026, 11, 10), 500m),
        ReportInvoice("K3", "Hurtownia Medyczna Zdrowie", "1234563218", new DateOnly(2026, 11, 12), 1500m),
        ReportInvoice("K4", "Hurtownia Medyczna Zdrowie", "1234563218", new DateOnly(2026, 11, 20), -100m, type: "KOR"),
        ReportInvoice("K5", "Foreign Supplier GmbH", "", new DateOnly(2026, 11, 15), 999m, currency: "EUR"),
        ReportInvoice("K6", "Anna Nowak Usługi Medyczne", "7792433421", new DateOnly(2026, 10, 2), 3000m),
        ReportInvoice("K7", "Biuro Rachunkowe Bilans", "9512339876", new DateOnly(2026, 12, 1), 800m)
    };
    var months = new Dictionary<(int, int), MyDrMonthSummary>
    {
        [(2026, 11)] = ReportMyDrMonth(2026, 11, 20000m, (10, "Jan Kowalski", 15000m, 50), (11, "Anna Nowak", 5000m, 20)),
        [(2026, 10)] = ReportMyDrMonth(2026, 10, 9000m, (11, "Anna Nowak", 9000m, 30))
    };
    var report = BusinessReportCalculator.Build(invoices, (y, m) => months.TryGetValue((y, m), out var v) ? v : null,
        new DateOnly(2026, 12, 1), 3, new Dictionary<string, string>(), new DateOnly(2026, 12, 4));

    Require(report.Months.Count == 3 && report.Months[0].Month == 10 && report.Months[2].Month == 12,
        "Raport nie obejmuje kolejnych miesięcy w porządku rosnącym.");
    var november = report.Find(2026, 11)!;
    Require(november.Revenue == 20000m && november.Costs == 7900m && november.Income == 12100m,
        "Raport źle liczy przychód, koszty albo dochód.");
    Require(november.ForeignCurrencyInvoiceCount == 1 && november.InvoiceCount == 4 && november.CorrectionCount == 1,
        "Raport miesza waluty albo źle liczy faktury i korekty.");
    Require(november.DoctorCosts == 6000m && november.OtherCosts == 1900m &&
            november.CostsByCategory[CostCategory.Premises] == 500m && november.CostsByCategory[CostCategory.Medical] == 1400m,
        "Raport źle grupuje koszty według kategorii.");
    var kowalski = november.Doctors.Single(d => d.PersonnelId == 10);
    Require(kowalski.Revenue == 15000m && kowalski.InvoiceCost == 6000m && kowalski.Result == 9000m && kowalski.CostShare == 0.4m,
        "Raport nie łączy obrotu lekarza z jego fakturami.");
    var october = report.Find(2026, 10)!;
    Require(october.DoctorCosts == 3000m && october.Doctors.Single(d => d.PersonnelId == 11).InvoiceCost == 3000m,
        "Raport nie rozpoznaje faktury lekarza po imieniu i nazwisku z MyDR.");
    var december = report.Find(2026, 12)!;
    Require(december.IsCurrentMonth && december.Revenue is null && december.Income is null && december.Costs == 800m,
        "Miesiąc bez danych MyDR nie może pokazywać dochodu.");
    Require(report.TotalRevenue == 29000m && report.TotalIncome == 29000m - 7900m - 3000m,
        "Suma okresu liczy dochód także dla miesięcy bez przychodu.");

    var manual = BusinessReportCalculator.Build(invoices, (y, m) => months.TryGetValue((y, m), out var v) ? v : null,
        new DateOnly(2026, 12, 1), 3, new Dictionary<string, string> { ["6783121174"] = CostCategory.Doctors }, new DateOnly(2026, 12, 4));
    Require(manual.Find(2026, 11)!.DoctorCosts == 6500m &&
            manual.Find(2026, 11)!.Suppliers.Single(s => s.Nip == "6783121174").IsManualCategory,
        "Ręczna kategoria dostawcy nie ma pierwszeństwa przed rozpoznaniem automatycznym.");

    var csv = BusinessReportCalculator.ToCsv(report);
    Require(csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 4 && csv.Contains("2026-11;20000,00;7900,00", StringComparison.Ordinal),
        "Eksport CSV raportu ma niepoprawny format.");
}

static void TestManualCosts()
{
    var september = new DateOnly(2026, 9, 1);
    var zus = new ManualCost { Id = Guid.NewGuid(), Name = "ZUS", Kind = ManualCostKind.Social, Amount = 1800m, StartMonth = september, Recurring = true };
    var pit = new ManualCost { Id = Guid.NewGuid(), Name = "Podatek PIT-5", Kind = ManualCostKind.Taxes, Amount = 2500.50m, StartMonth = september, Recurring = true, EndMonth = new DateOnly(2026, 10, 1) };
    var books = new ManualCost { Id = Guid.NewGuid(), Name = "Księgowość roczna", Kind = ManualCostKind.Other, Amount = 1200m, StartMonth = new DateOnly(2026, 10, 1) };
    var costs = new List<ManualCost> { zus, pit, books };

    // Rozwinięcie kosztów powtarzanych i jednorazowych na miesiące.
    Require(ManualCosts.ForMonth(costs, new DateOnly(2026, 8, 1)).Count == 0, "Koszt powtarzany liczony przed miesiącem początkowym.");
    Require(ManualCosts.ForMonth(costs, new DateOnly(2026, 9, 15)).Select(c => c.Name).SequenceEqual(["ZUS", "Podatek PIT-5"]),
        "Koszty miesiąca nie obejmują kosztów powtarzanych albo mają złą kolejność.");
    Require(ManualCosts.ForMonth(costs, new DateOnly(2026, 10, 1)).Count == 3, "Koszt jednorazowy nie trafia do swojego miesiąca.");
    Require(ManualCosts.ForMonth(costs, new DateOnly(2026, 11, 1)).Select(c => c.Name).SequenceEqual(["ZUS"]),
        "Koszt powtarzany liczony po miesiącu końcowym albo jednorazowy w kolejnym miesiącu.");
    Require(ManualCosts.ForMonth(costs, new DateOnly(2030, 1, 1)).Count == 1, "Koszt bezterminowy nie obejmuje kolejnych lat.");
    var totals = ManualCosts.TotalsByKind(costs, new DateOnly(2026, 10, 1));
    Require(totals.Count == ManualCostKind.All.Count && totals[ManualCostKind.Social] == 1800m && totals[ManualCostKind.Taxes] == 2500.50m &&
            totals[ManualCostKind.Other] == 1200m && totals[ManualCostKind.Salaries] == 0m,
        "Źle zsumowano koszty własne według rodzaju.");

    // Kwoty w zapisie polskim i niezależnym od kultury.
    foreach (var (text, expected) in new[]
             {
                 ("1 800,50", 1800.50m), ("1800.50", 1800.50m), ("1 800,50 zł", 1800.50m), ("1.800,50", 1800.50m),
                 ("1,800.50", 1800.50m), ("1800", 1800m), ("0,5", 0.5m), ("1.800.000", 1800000m), (" 99,9 PLN ", 99.9m),
                 ("1.800", 1800m), ("2.500 zł", 2500m), ("1,800,000", 1800000m), ("1.800,5", 1800.5m), ("12.30", 12.30m)
             })
        Require(ManualCosts.TryParseAmount(text, out var amount, out _) && amount == expected, $"Nie odczytano kwoty „{text}”.");
    foreach (var text in new[]
             {
                 "", "  ", "0", "0,00", "-5", "12,345", "abc", "1,2,3", "1e5", "100000001", "12,300", "1,800", "1.800,505",
                 "1800.500", "1.80,50", "12.3456", "1800,", ",50", "1.8.00"
             })
        Require(!ManualCosts.TryParseAmount(text, out _, out var error) && error.Length > 0, $"Zaakceptowano niepoprawną kwotę „{text}”.");
    Require(!ManualCosts.TryParseAmount("12,300", out _, out var ambiguous) && ambiguous.StartsWith("Niejednoznaczna", StringComparison.Ordinal),
        "Kwota „12,300” nie jest zgłaszana jako niejednoznaczna.");

    // Walidacja i kończenie kosztów powtarzanych.
    Require(ManualCosts.Validate(zus) is null && ManualCosts.Validate(books) is null, "Poprawny koszt własny odrzucony przez walidację.");
    var unnamed = zus.Clone();
    unnamed.Name = " ";
    Require(ManualCosts.Validate(unnamed)?.Field == ManualCostField.Name, "Koszt bez nazwy przeszedł walidację.");
    var reversed = pit.Clone();
    reversed.EndMonth = new DateOnly(2026, 8, 1);
    Require(ManualCosts.Validate(reversed)?.Field == ManualCostField.EndMonth, "Miesiąc końcowy przed początkowym przeszedł walidację.");
    var badKind = zus.Clone();
    badKind.Kind = "Coś";
    Require(ManualCosts.Validate(badKind)?.Field == ManualCostField.Kind, "Nieznany rodzaj kosztu przeszedł walidację.");
    var ended = ManualCosts.EndBefore(zus, new DateOnly(2026, 12, 1));
    Require(ended is { EndMonth: var end } && end == new DateOnly(2026, 11, 1) && zus.EndMonth is null && ended.Id == zus.Id,
        "„Zakończ od tego miesiąca” nie ustawia końca na poprzedni miesiąc albo zmienia oryginał.");
    Require(ManualCosts.EndBefore(zus, september) is null && ManualCosts.EndBefore(books, new DateOnly(2026, 11, 1)) is null,
        "Zakończenie kosztu od pierwszego miesiąca nie usuwa wpisu.");
    Require(ManualCosts.EndBefore(pit, new DateOnly(2026, 12, 1))?.EndMonth == new DateOnly(2026, 10, 1),
        "Zakończenie po miesiącu końcowym przedłuża koszt.");
    Require(ManualCosts.DescribeSchedule(pit) == "co miesiąc od września 2026 do października 2026" &&
            ManualCosts.DescribeSchedule(zus) == "co miesiąc od września 2026 (bezterminowo)" &&
            ManualCosts.DescribeSchedule(books) == "jednorazowo, październik 2026",
        "Opis okresu kosztu własnego jest niepoprawny: " + ManualCosts.DescribeSchedule(pit));

    // Zapis i odczyt pliku: zachowanie danych, odrzucanie niepoprawnych wpisów.
    var json = System.Text.Encoding.UTF8.GetString(ManualCosts.Serialize(costs));
    var loaded = ManualCosts.Deserialize(json);
    Require(loaded.Skipped == 0 && loaded.Costs.Count == 3 &&
            loaded.Costs.Zip(costs).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name &&
                pair.First.Kind == pair.Second.Kind && pair.First.Amount == pair.Second.Amount &&
                pair.First.StartMonth == pair.Second.StartMonth && pair.First.Recurring == pair.Second.Recurring &&
                pair.First.EndMonth == pair.Second.EndMonth),
        "Koszty własne zmieniają się po zapisie i odczycie.");
    var duplicateId = Guid.NewGuid();
    var messy = ManualCosts.Deserialize($$"""
        {"version":1,"costs":[
          {"Id":"{{duplicateId}}","Name":" ZUS ","Kind":"ZUS i składki","Amount":1800,"StartMonth":"2026-09-15","Recurring":false,"EndMonth":"2026-12-01"},
          {"Id":"{{duplicateId}}","Name":"Nowy rodzaj","Kind":"Rodzaj z nowszej wersji","Amount":10.005,"StartMonth":"2026-09-01","Recurring":true},
          {"Id":"{{Guid.NewGuid()}}","Name":"Zero","Kind":"Podatki","Amount":0,"StartMonth":"2026-09-01"},
          {"Id":"{{Guid.NewGuid()}}","Name":"Prawie zero","Kind":"Podatki","Amount":0.004,"StartMonth":"2026-09-01"},
          {"Id":"{{Guid.NewGuid()}}","Name":"Odwrócony","Kind":"Podatki","Amount":5,"StartMonth":"2026-09-01","Recurring":true,"EndMonth":"2026-08-01"},
          null
        ]}
        """);
    Require(messy.Skipped == 4 && messy.Costs.Count == 2 && messy.Costs[0].Name == "ZUS" &&
            messy.Costs[0].StartMonth == september && messy.Costs[0].EndMonth is null &&
            messy.Costs[1].Id != duplicateId && messy.Costs[1].Kind == "Rodzaj z nowszej wersji" && messy.Costs[1].Amount == 10.01m,
        "Odczyt pliku kosztów własnych nie normalizuje albo nie odrzuca niepoprawnych wpisów.");
    Require(ManualCosts.TotalsByKind(messy.Costs, september)[ManualCostKind.Other] == 10.01m,
        "Nieznany rodzaj kosztu nie jest liczony jako „Inne koszty własne”.");
    Require(ManualCosts.Deserialize("{}").Costs.Count == 0 && ManualCosts.Deserialize("{\"Costs\":null}").Costs.Count == 0,
        "Pusty plik kosztów własnych nie daje pustej listy.");
    foreach (var broken in new[] { "null", "{\"Costs\":[{\"Amount\":\"dużo\"}]}", "{\"Costs\":[", "nie json" })
    {
        var failed = false;
        try
        {
            ManualCosts.Deserialize(broken);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidDataException)
        {
            failed = AppStore.IsPermanentReadFailure(exception);
        }
        Require(failed, $"Uszkodzony plik kosztów własnych („{broken}”) nie jest trwałym błędem odczytu.");
    }
}

static void TestBusinessReportManualCosts()
{
    var invoices = new List<StoredInvoice>
    {
        ReportInvoice("M1", "Jan Kowalski", "5265877635", new DateOnly(2026, 10, 5), 4000m),
        ReportInvoice("M2", "Tauron Sprzedaż sp. z o.o.", "6783121174", new DateOnly(2026, 10, 10), 500m),
        ReportInvoice("M3", "Jan Kowalski", "5265877635", new DateOnly(2026, 11, 5), 4000m)
    };
    var months = new Dictionary<(int, int), MyDrMonthSummary>
    {
        [(2026, 9)] = ReportMyDrMonth(2026, 9, 9000m, (10, "Jan Kowalski", 9000m, 30)),
        [(2026, 10)] = ReportMyDrMonth(2026, 10, 10000m, (10, "Jan Kowalski", 10000m, 40)),
        [(2026, 11)] = ReportMyDrMonth(2026, 11, 12000m, (10, "Jan Kowalski", 12000m, 50))
    };
    MyDrMonthSummary? Lookup(int y, int m) => months.TryGetValue((y, m), out var v) ? v : null;
    var manual = new List<ManualCost>
    {
        new() { Id = Guid.NewGuid(), Name = "ZUS", Kind = ManualCostKind.Social, Amount = 1800m, StartMonth = new DateOnly(2026, 9, 1), Recurring = true },
        new() { Id = Guid.NewGuid(), Name = "PIT-5", Kind = ManualCostKind.Taxes, Amount = 700m, StartMonth = new DateOnly(2026, 11, 1) }
    };
    var knownDoctors = new[] { new MyDrDoctorTurnover { PersonnelId = 10, DisplayName = "Jan Kowalski", GrossAmount = 1m, VisitCount = 1 } };

    // Wrzesień bez pełnych danych KSeF: koszty własne są znane, ale dochód nie.
    var report = BusinessReportCalculator.Build(invoices, Lookup, new DateOnly(2026, 11, 1), 3,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors, new DateOnly(2026, 10, 1), manual);
    var sep = report.Find(2026, 9)!;
    var oct = report.Find(2026, 10)!;
    var nov = report.Find(2026, 11)!;
    Require(!sep.CostsKnown && sep.ManualCostsTotal == 1800m && sep.Income is null && sep.Margin is null,
        "Koszty własne sprawiają, że miesiąc bez danych KSeF wygląda na kompletny.");
    Require(oct.Costs == 4500m && oct.ManualCostsTotal == 1800m && oct.TotalCosts == 6300m && oct.Income == 3700m &&
            oct.Margin == 0.37m && oct.ManualCosts.Count == 1,
        "Dochód i marża nie uwzględniają kosztów własnych.");
    Require(nov.ManualCostsByKind[ManualCostKind.Social] == 1800m && nov.ManualCostsByKind[ManualCostKind.Taxes] == 700m &&
            nov.Income == 12000m - 4000m - 2500m && nov.DoctorCosts == 4000m,
        "Koszty własne miesiąca źle zsumowane według rodzaju.");
    Require(report.TotalCosts == 6300m + 6500m && report.TotalManualCosts == 4300m && report.TotalIncome == 3700m + 5500m &&
            report.DoctorCostShare == 8000m / 22000m,
        "Sumy okresu źle uwzględniają koszty własne albo zmieniają udział lekarzy.");

    var csv = BusinessReportCalculator.ToCsv(report).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    var header = csv[0].Split(';');
    Require(header[2] == "Koszty brutto" && header[^1] == "Koszty razem (KSeF + własne)" && header[^2] == "Koszty własne razem" &&
            header.Contains("Koszty własne: ZUS i składki") && header.Contains("Kategoria: Pozostałe"),
        "Nagłówek CSV nie zawiera kolumn kosztów własnych albo zmienił istniejące kolumny.");
    Require(csv[2].StartsWith("2026-10;10000,00;4500,00;", StringComparison.Ordinal) && csv[2].EndsWith(";1800,00;6300,00", StringComparison.Ordinal) &&
            csv[2].Contains(";3700,00;", StringComparison.Ordinal),
        "Wiersz CSV miesiąca z kosztami własnymi jest niepoprawny: " + csv[2]);
    Require(csv[1].EndsWith(";1800,00;", StringComparison.Ordinal) && csv[1].Split(';').Length == header.Length,
        "CSV miesiąca bez danych KSeF pokazuje sumę kosztów albo gubi koszty własne: " + csv[1]);

    // Bez kosztów własnych raport liczy jak dotąd.
    var plain = BusinessReportCalculator.Build(invoices, Lookup, new DateOnly(2026, 11, 1), 3,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors, new DateOnly(2026, 10, 1));
    Require(plain.Find(2026, 10)!.Income == 5500m && plain.TotalManualCosts == 0m,
        "Raport bez kosztów własnych zmienił wynik.");
}

static void TestSellerClassifier()
{
    var doctors = new[]
    {
        new MyDrDoctorTurnover { PersonnelId = 1, DisplayName = "Łukasz Żółkiewski", GrossAmount = 1m, VisitCount = 1 },
        new MyDrDoctorTurnover { PersonnelId = 2, DisplayName = "Anna Nowak", GrossAmount = 1m, VisitCount = 1 },
        new MyDrDoctorTurnover { PersonnelId = 3, DisplayName = "Anna Nowak", GrossAmount = 1m, VisitCount = 1 }
    };
    var classifier = new SellerClassifier(null, doctors.Take(1));
    var invoice = new StoredInvoice { SellerName = "LUKASZ ZOLKIEWSKI GABINET", SellerNip = "526-587-76-35" };
    var result = classifier.Classify(invoice);
    Require(result.Category == CostCategory.Doctors && result.MatchedPersonnelId == 1,
        "Dopasowanie lekarza nie ignoruje polskich znaków i wielkości liter.");
    Require(SellerClassifier.GetSellerKey(invoice) == "5265877635", "Klucz dostawcy nie jest znormalizowanym NIP-em.");
    Require(classifier.Classify(new StoredInvoice { SellerName = "Łukasz Kowalski Transport" }).Category == CostCategory.Other,
        "Samo imię lekarza nie może oznaczać faktury lekarza.");
    var ambiguous = new SellerClassifier(null, doctors.Skip(1)).Classify(new StoredInvoice { SellerName = "Anna Nowak" });
    Require(ambiguous.Category == CostCategory.Doctors && ambiguous.MatchedPersonnelId is null,
        "Niejednoznaczne nazwisko nie może zostać przypisane do przypadkowej osoby.");
    Require(classifier.Classify(new StoredInvoice { SellerName = "Gabinet Lekarski dr Maria Wiśniewska" }).Category == CostCategory.Doctors,
        "Nazwa praktyki lekarskiej nie trafia do kosztów lekarzy.");
}

static void TestBusinessReportDataGaps()
{
    var invoices = new List<StoredInvoice>
    {
        ReportInvoice("G1", "Jan Kowalski", "5265877635", new DateOnly(2026, 9, 5), 4000m),
        ReportInvoice("G2", "Jan Kowalski", "5265877635", new DateOnly(2026, 10, 5), 4000m),
        ReportInvoice("G3", "Jan Kowalski", "5265877635", new DateOnly(2026, 11, 5), 4000m),
        ReportInvoice("G4", "Jan Kowalski", "5265877635", new DateOnly(2026, 12, 2), 4000m),
        ReportInvoice("G5", "Biuro Rachunkowe Bilans", "9512339876", new DateOnly(2026, 11, 8), 1000m)
    };
    var noBreakdown = new MyDrMonthSummary { Year = 2026, Month = 10, GrossAmount = 10000m, VisitCount = 40, DoctorBreakdownAvailable = false };
    var months = new Dictionary<(int, int), MyDrMonthSummary>
    {
        [(2026, 9)] = ReportMyDrMonth(2026, 9, 10000m, (10, "Jan Kowalski", 10000m, 40)),
        [(2026, 10)] = noBreakdown,
        [(2026, 11)] = ReportMyDrMonth(2026, 11, 10000m, (10, "Jan Kowalski", 10000m, 40))
    };
    var knownDoctors = new[] { new MyDrDoctorTurnover { PersonnelId = 10, DisplayName = "Jan Kowalski", GrossAmount = 1m, VisitCount = 1 } };
    MyDrMonthSummary? Lookup(int y, int m) => months.TryGetValue((y, m), out var v) ? v : null;

    // Grudzień ma faktury lekarza, ale brak przychodu MyDR: udział lekarzy
    // musi być liczony tylko z miesięcy, w których znany jest przychód.
    var full = BusinessReportCalculator.Build(invoices, Lookup, new DateOnly(2026, 12, 1), 4,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors);
    Require(full.DoctorCostShare == 12000m / 30000m && full.MonthsWithIncome == 3,
        "Udział faktur lekarzy liczy koszty z miesięcy bez przychodu MyDR.");

    // Miesiąc bez podziału obrotu na lekarzy: wynik lekarza jest nieznany, nie stratą.
    var octoberDoctor = full.Find(2026, 10)!.Doctors.Single(d => d.PersonnelId == 10);
    Require(!octoberDoctor.RevenueKnown && octoberDoctor.Result is null && octoberDoctor.CostShare is null &&
            octoberDoctor.InvoiceCost == 4000m,
        "Lekarz bez podziału obrotu MyDR pokazuje fałszywą stratę.");
    Require(full.Find(2026, 11)!.Doctors.Single(d => d.PersonnelId == 10).Result == 6000m,
        "Wynik lekarza z podziałem obrotu nie jest liczony.");

    // Miesiące sprzed pełnej historii KSeF mają nieznane koszty.
    var partial = BusinessReportCalculator.Build(invoices, Lookup, new DateOnly(2026, 12, 1), 4,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors, new DateOnly(2026, 11, 1));
    var september = partial.Find(2026, 9)!;
    var november = partial.Find(2026, 11)!;
    Require(!september.CostsKnown && september.Income is null && september.Margin is null &&
            november.CostsKnown && november.Income == 5000m,
        "Miesiąc bez pełnych danych KSeF nie może liczyć dochodu z zerowymi kosztami.");
    Require(partial.TotalIncome == 5000m && partial.TotalCosts == 9000m && partial.MonthsWithCosts == 2 &&
            partial.DoctorCostShare == 4000m / 10000m,
        "Sumy okresu wliczają miesiące bez pełnych danych KSeF.");
    Require(september.Doctors.Single(d => d.PersonnelId == 10) is { CostKnown: false, Result: null },
        "Wynik lekarza w miesiącu bez danych KSeF nie może być równy całemu obrotowi.");
    var csv = BusinessReportCalculator.ToCsv(partial);
    Require(csv.Contains("2026-09;10000,00;;;;;;;;40;250,00;;;;;;", StringComparison.Ordinal) &&
            csv.Contains("2026-11;10000,00;5000,00", StringComparison.Ordinal),
        "Eksport CSV pokazuje niepełne koszty KSeF jak prawdziwe kwoty.");
    var none = BusinessReportCalculator.Build(invoices, Lookup, new DateOnly(2026, 12, 1), 4,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors, DateOnly.MaxValue);
    Require(none.Months.All(m => !m.CostsKnown) && none.TotalIncome is null && none.DoctorCostShare is null,
        "Bez synchronizacji KSeF raport nie może pokazywać dochodu.");

    // Jeden NIP z różnymi nazwami sprzedawcy: jedna klasyfikacja (najnowsza
    // faktura) dla kategorii, tabeli lekarzy i wiersza dostawcy.
    var renamed = new List<StoredInvoice>
    {
        ReportInvoice("R1", "Jan Kowalski", "5265877635", new DateOnly(2026, 11, 3), 2000m),
        ReportInvoice("R2", "JK Usługi Sp. z o.o.", "5265877635", new DateOnly(2026, 11, 20), 3000m)
    };
    var renamedMonth = BusinessReportCalculator.Build(renamed, Lookup, new DateOnly(2026, 11, 1), 1,
        new Dictionary<string, string>(), new DateOnly(2026, 12, 4), knownDoctors).Months[0];
    var supplier = renamedMonth.Suppliers.Single();
    Require(supplier.Category == CostCategory.Other && renamedMonth.CostsByCategory[CostCategory.Other] == 5000m &&
            renamedMonth.DoctorCosts == 0m && renamedMonth.Doctors.All(d => d.InvoiceCost == 0m),
        "Faktury jednego dostawcy trafiają do różnych kategorii zależnie od zapisu nazwy.");
}

static void TestSellerKeywordBoundaries()
{
    var classifier = new SellerClassifier(null, []);
    string Category(string name) => classifier.Classify(new StoredInvoice { SellerName = name }).Category;
    Require(Category("MAGAZYN MEDYCZNY SP. Z O.O.") == CostCategory.Other, "„GAZ” w środku wyrazu oznacza lokal i media.");
    Require(Category("Gazeta Lokalna") == CostCategory.Other, "„GAZ” na początku innego wyrazu oznacza lokal i media.");
    Require(Category("Linea Meble") == CostCategory.Other, "„INEA” w środku wyrazu oznacza lokal i media.");
    Require(Category("MEDI PLUS SP. Z O.O.") == CostCategory.Other && Category("Dental Plus") == CostCategory.Other &&
            Category("Fun Play Med") == CostCategory.Other && Category("Orange Med s.c.") == CostCategory.Other,
        "Wyraz „PLUS”, „PLAY” lub „ORANGE” w nazwie przychodni oznacza lokal i media.");
    Require(Category("Medi Plus Medical Sp. z o.o.") == CostCategory.Medical, "Przychodnia z „PLUS” nie trafia do kategorii medycznej.");
    Require(Category("Grupczyk Usługi") == CostCategory.Other, "„UPC” w środku wyrazu oznacza lokal i media.");
    Require(Category("PGNiG Obrót Detaliczny") == CostCategory.Premises &&
            Category("Polska Spółka Gazownictwa") == CostCategory.Premises &&
            Category("E.ON Polska S.A.") == CostCategory.Premises &&
            Category("Energa Obrót") == CostCategory.Premises &&
            Category("Tauron Sprzedaż sp. z o.o.") == CostCategory.Premises &&
            Category("P4 Sp. z o.o.") == CostCategory.Premises &&
            Category("Polkomtel Sp. z o.o.") == CostCategory.Premises &&
            Category("Orange Polska S.A.") == CostCategory.Premises &&
            Category("POLENERGIA OBROT S.A.") == CostCategory.Premises &&
            Category("Polenergia Obrót S.A.") == CostCategory.Premises,
        "Dostawca mediów nie jest rozpoznawany po słowie kluczowym.");
    Require(Category("Polpharma S.A.") == CostCategory.Medical && Category("Apteka Pod Lipami") == CostCategory.Medical &&
            Category("Hurtownia Medyczna Zdrowie") == CostCategory.Medical,
        "Dostawca materiałów medycznych nie jest rozpoznawany po słowie kluczowym.");
    Require(Category("Indywidualna Praktyka Lekarska Maria Nowak") == CostCategory.Doctors &&
            Category("Lekarze Rodzinni s.c.") == CostCategory.Doctors,
        "Praktyka lekarska nie jest rozpoznawana po słowie kluczowym.");
    Require(Category("Medi-Hurt Materiały Medyczne Sp. z o.o.") == CostCategory.Medical &&
            Category("Zaopatrzenie Medyczne Opatrunki s.c.") == CostCategory.Medical,
        "Hurtownia materiałów medycznych nie trafia do kategorii medycznej.");
    Require(Category("Biuro Rachunkowe Bilans s.c.") == CostCategory.Services &&
            Category("Kancelaria Radcy Prawnego Jan Kos") == CostCategory.Services &&
            Category("Eko-Utylizacja Odpadów Medycznych Sp. z o.o.") == CostCategory.Services &&
            Category("InPost Sp. z o.o.") == CostCategory.Services,
        "Usługi obce nie są rozpoznawane jako usługi zewnętrzne.");
    Require(Category("Centrum Ochrony Zdrowia Sp. z o.o.") == CostCategory.Other,
        "Nazwa przychodni bez słowa kluczowego usług trafia do usług zewnętrznych.");
}

static void TestMyDrMonthArchive()
{
    MyDrMonthSummary Month(int year, int month, decimal amount) => new() { Year = year, Month = month, GrossAmount = amount };
    var previous = new Dictionary<string, MyDrMonthSummary>
    {
        ["2024-11"] = Month(2024, 11, 1m),
        ["2025-12"] = Month(2025, 12, 2m),
        ["2026-08"] = Month(2026, 8, 3m),
        ["2026-09"] = Month(2026, 9, 4m)
    };
    var computed = new Dictionary<string, MyDrMonthSummary>
    {
        ["2026-09"] = Month(2026, 9, 40m),
        ["2026-12"] = Month(2026, 12, 50m)
    };
    var merged = MyDrMonthArchive.Merge(previous, computed, new DateOnly(2025, 1, 1));
    Require(!merged.ContainsKey("2024-11") && merged["2025-12"].GrossAmount == 2m && merged["2026-08"].GrossAmount == 3m &&
            merged["2026-09"].GrossAmount == 40m && merged["2026-12"].GrossAmount == 50m && merged.Count == 4,
        "Archiwum MyDR nie zachowuje starszych miesięcy albo nie zastępuje przeliczonego zakresu.");
}

static void TestStatusBanner()
{
    var now = DateTimeOffset.Parse("2026-08-02T10:00:00Z", CultureInfo.InvariantCulture);
    var banner = new StatusBannerState(TimeSpan.FromSeconds(30));
    banner.Apply(new AppStatusMessage("Gotowy."), now);
    Require(!banner.Expire(now.AddHours(1)) && banner.Current?.Text == "Gotowy.",
        "Zwykły status został niepotrzebnie ukryty.");

    banner.Apply(new AppStatusMessage("Błąd", StatusSeverity.Error), now);
    Require(banner.Current?.IsError == true && banner.ExpiresAtUtc == now.AddSeconds(30),
        "Błąd na dolnej belce nie otrzymał czasu wygaśnięcia 30 sekund.");
    Require(!banner.Expire(now.AddSeconds(29.999)), "Błąd zniknął przed upływem 30 sekund.");

    banner.Apply(new AppStatusMessage("Nowszy błąd", StatusSeverity.Error), now.AddSeconds(20));
    Require(!banner.Expire(now.AddSeconds(30)) && banner.Current?.Text == "Nowszy błąd",
        "Stary termin wygaśnięcia usunął nowszy błąd.");
    Require(banner.Expire(now.AddSeconds(50)) && banner.Current is null,
        "Błąd nie zniknął po 30 sekundach.");

    banner.Apply(new AppStatusMessage("Jeszcze jeden błąd", StatusSeverity.Error), now);
    banner.Apply(new AppStatusMessage("Odświeżono poprawnie."), now.AddSeconds(5));
    Require(!banner.Expire(now.AddMinutes(1)) && banner.Current?.Text == "Odświeżono poprawnie.",
        "Termin starego błędu usunął nowszy komunikat informacyjny.");
}

static void TestUserFacingErrors()
{
    var unauthorized = UserFacingErrors.ForSynchronization(
        new KsefApiException("KSeF HTTP 401: techniczny sekret", HttpStatusCode.Unauthorized));
    Require(unauthorized.Contains("Sprawdź NIP i token", StringComparison.Ordinal) &&
            !unauthorized.Contains("HTTP", StringComparison.OrdinalIgnoreCase) &&
            !unauthorized.Contains("sekret", StringComparison.OrdinalIgnoreCase),
        "Komunikat logowania nie jest prosty albo ujawnia szczegóły techniczne.");

    var limited = UserFacingErrors.ForSynchronization(
        new KsefApiException("KSeF HTTP 429", HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromMinutes(7)));
    Require(limited.Contains("spróbuje ponownie", StringComparison.OrdinalIgnoreCase) &&
            limited.Contains("7 min", StringComparison.Ordinal),
        "Komunikat limitu KSeF nie wyjaśnia dalszego działania aplikacji.");

    var network = UserFacingErrors.ForSynchronization(new HttpRequestException("DNS lookup failed"));
    Require(network.Contains("internetem", StringComparison.OrdinalIgnoreCase) &&
            !network.Contains("DNS", StringComparison.OrdinalIgnoreCase),
        "Komunikat sieciowy pokazuje techniczny błąd DNS.");

    var fallback = UserFacingErrors.ForSynchronization(new InvalidOperationException("tajny techniczny szczegół"));
    Require(fallback.Contains("dzienniku", StringComparison.OrdinalIgnoreCase) &&
            !fallback.Contains("tajny", StringComparison.OrdinalIgnoreCase),
        "Komunikat ogólny ujawnia treść wyjątku.");

    var myDrLogin = UserFacingErrors.ForMyDrSynchronization(
        new MyDrApiException("techniczny sekret", HttpStatusCode.Unauthorized, "invalid_client"));
    Require(myDrLogin.Contains("Client ID", StringComparison.Ordinal) &&
            !myDrLogin.Contains("techniczny", StringComparison.OrdinalIgnoreCase),
        "Komunikat logowania MyDR nie jest prosty albo ujawnia szczegóły techniczne.");
    var myDrMalformed = UserFacingErrors.ForMyDrSynchronization(
        new MyDrApiException("MyDR nie zwrócił poprawnej kwoty brutto dla jednej z usług."));
    Require(myDrMalformed.Contains("Ostatnia poprawna kwota", StringComparison.Ordinal),
        "Komunikat niepełnych danych MyDR nie wyjaśnia zachowania ostatniej poprawnej sumy.");
    var myDrLimited = UserFacingErrors.ForMyDrSynchronization(
        new MyDrApiException("HTTP 429", HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromSeconds(31)));
    Require(myDrLimited.Contains("około minutę", StringComparison.Ordinal),
        "Komunikat limitu MyDR nie wyjaśnia użytkownikowi czasu bezpiecznego ponowienia.");
}

static void TestApplicationLog()
{
    var directory = Path.Combine(Path.GetTempPath(), $"ksef-monitor-log-test-{Guid.NewGuid():N}");
    var path = Path.Combine(directory, "app.log");
    try
    {
        var log = new ApplicationLog(path);
        log.Info("Test", "Pierwszy wpis");
        log.Error("Test", "Operacja nie powiodła się", new InvalidOperationException("pełny szczegół diagnostyczny"));
        var clientSecret = "TEST_ONLY_NOT_A_REAL_CLIENT_SECRET_" + Guid.NewGuid().ToString("N");
        var refreshToken = "TEST_ONLY_NOT_A_REAL_REFRESH_TOKEN_" + Guid.NewGuid().ToString("N");
        var accessToken = "TEST_ONLY_NOT_A_REAL_ACCESS_TOKEN_" + Guid.NewGuid().ToString("N");
        var ksefToken = "TEST_ONLY_NOT_A_REAL_KSEF_TOKEN_" + Guid.NewGuid().ToString("N");
        var bearerToken = "TEST_ONLY_NOT_A_REAL_BEARER_" + Guid.NewGuid().ToString("N");
        var authorizationValue = "Basic TEST_ONLY_NOT_A_REAL_AUTHORIZATION_" + Guid.NewGuid().ToString("N");
        var authorizationFormValue = "TEST_ONLY_NOT_A_REAL_AUTH_FORM_" + Guid.NewGuid().ToString("N");
        var githubToken = "gh" + "p_" + new string('G', 36);
        var jwt = "eyJ" + new string('A', 12) + "." + new string('B', 16) + "." + new string('C', 20);
        var privateKeyBody = "TEST_ONLY_NOT_A_REAL_PRIVATE_KEY_" + Guid.NewGuid().ToString("N");
        var privateKey = "-----BEGIN " + "PRIVATE KEY-----\n" + privateKeyBody + "\n-----END " + "PRIVATE KEY-----";

        log.Info("Redakcja JSON", $"{{\"client_secret\":\"{clientSecret}\",\"refresh_token\":\"{refreshToken}\"}}");
        log.Info("Redakcja formularza", $"access_token={accessToken}&token={ksefToken}");
        log.Info("Redakcja nagłówka", $"Authorization: {authorizationValue}");
        log.Info("Redakcja autoryzacji formularza", $"authorization=Bearer {authorizationFormValue}");
        log.Info("Redakcja Bearer", $"Odpowiedź zawiera Bearer {bearerToken}");
        log.Info("Redakcja formatów", $"GitHub {githubToken}; JWT {jwt}; {privateKey}");
        log.Info("Zwykłe słowo", "Ten token wygasł, ale w tym zdaniu nie ma jego wartości.");
        log.Error("Redakcja wyjątku", "Nie zapisuj sekretu z wyjątku",
            new InvalidOperationException($"KSeF token: {ksefToken}; refresh_token={refreshToken}"));
        Parallel.For(0, 20, index => log.Info("Równoległy test", $"Wpis {index}"));
        var text = log.ReadRecent();
        Require(text.Contains("[INFO] [Test] Pierwszy wpis", StringComparison.Ordinal), "Dziennik nie zachował wpisu informacyjnego.");
        Require(text.Contains("pełny szczegół diagnostyczny", StringComparison.Ordinal), "Dziennik zgubił techniczny opis wyjątku.");
        Require(Enumerable.Range(0, 20).All(index => text.Contains($"Wpis {index}", StringComparison.Ordinal)),
            "Równoległy zapis skleił lub zgubił wpisy dziennika.");
        var secretCanaries = new[]
        {
            clientSecret, refreshToken, accessToken, ksefToken, bearerToken, authorizationValue, authorizationFormValue,
            githubToken, jwt, privateKeyBody
        };
        Require(secretCanaries.All(secret => !text.Contains(secret, StringComparison.Ordinal)),
            "Dziennik ujawnił co najmniej jeden testowy sekret.");
        Require(text.Contains("[REDACTED]", StringComparison.Ordinal) &&
                text.Contains("[REDACTED GITHUB TOKEN]", StringComparison.Ordinal) &&
                text.Contains("[REDACTED JWT]", StringComparison.Ordinal) &&
                text.Contains("[REDACTED PRIVATE KEY]", StringComparison.Ordinal),
            "Dziennik nie oznaczył wszystkich obsługiwanych rodzajów sekretów.");
        Require(text.Contains("Ten token wygasł, ale w tym zdaniu nie ma jego wartości.", StringComparison.Ordinal),
            "Redakcja niepotrzebnie usunęła zwykłe użycie słowa token.");

        var rotatingPath = Path.Combine(directory, "rotating.log");
        var rotating = new ApplicationLog(rotatingPath, maximumFileBytes: 256);
        var rotatedSecret = "TEST_ONLY_NOT_A_REAL_ROTATED_SECRET_" + Guid.NewGuid().ToString("N");
        rotating.Info("Rotacja", $"client_secret={rotatedSecret} " + new string('A', 170));
        rotating.Info("Rotacja", new string('B', 170));
        Require(File.Exists(Path.Combine(directory, "rotating.previous.log")) && File.Exists(rotatingPath),
            "Dziennik nie ogranicza rozmiaru przez rotację pliku.");
        var rotatedText = rotating.ReadRecent();
        Require(rotatedText.Contains(new string('A', 30), StringComparison.Ordinal) &&
                rotatedText.Contains(new string('B', 30), StringComparison.Ordinal),
            "Podgląd dziennika nie łączy poprzedniego i bieżącego pliku po rotacji.");
        Require(!rotatedText.Contains(rotatedSecret, StringComparison.Ordinal) &&
                rotatedText.Contains("client_secret=[REDACTED]", StringComparison.Ordinal),
            "Sekret pozostał widoczny w poprzednim pliku po rotacji dziennika.");
    }
    finally
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

static void TestMyDrStateAndSchedule()
{
    Require(MyDrVisitStateClassifier.IsPerformed("Do rozliczenia") &&
            MyDrVisitStateClassifier.IsPerformed("  oczekuje   na płatność ") &&
            MyDrVisitStateClassifier.IsPerformed("ZAKONCZONA") &&
            MyDrVisitStateClassifier.IsPerformed("Zamknięta") &&
            MyDrVisitStateClassifier.IsPerformed("Archiwalna"),
        "Klasyfikator MyDR nie rozpoznaje wszystkich obsługiwanych stanów wykonanej wizyty.");
    Require(!MyDrVisitStateClassifier.IsPerformed("Zaplanowana i opłacona") &&
            !MyDrVisitStateClassifier.IsPerformed("Anulowana"),
        "Klasyfikator MyDR uznał niewykonaną wizytę za wykonaną.");

    var connectionId = Guid.NewGuid();
    var state = new MyDrState
    {
        ConnectionId = connectionId,
        DoctorTurnoverSchemaVersion = MyDrState.CurrentDoctorTurnoverSchemaVersion,
        LastCheckLocalDate = new DateOnly(2026, 8, 2),
        ApiBlockedUntilUtc = DateTimeOffset.Parse("2026-08-02T12:30:00Z", CultureInfo.InvariantCulture),
        Months = new Dictionary<string, MyDrMonthSummary>(StringComparer.Ordinal)
        {
            ["2026-08"] = new MyDrMonthSummary
            {
                Year = 2026,
                Month = 8,
                GrossAmount = 123.45m,
                DoctorBreakdownAvailable = true,
                DoctorTurnovers =
                [
                    new MyDrDoctorTurnover
                    {
                        PersonnelId = 71,
                        DisplayName = "Anna Kowalska",
                        GrossAmount = 123.45m,
                        VisitCount = 1
                    }
                ]
            }
        },
        Visits = new Dictionary<long, MyDrCachedVisit>
        {
            [17] = new MyDrCachedVisit { VisitId = 17, VisitDate = new DateOnly(2026, 8, 2), GrossAmount = 123.45m }
        }
    };
    var snapshot = state.Snapshot();
    state.Months["2026-08"].GrossAmount = 0;
    state.Months["2026-08"].DoctorTurnovers[0].GrossAmount = 0;
    Require(snapshot.Months["2026-08"].GrossAmount == 123.45m,
        "Migawka MyDR współdzieli mutowalne podsumowanie ze stanem aktywnym.");
    Require(snapshot.Months["2026-08"].DoctorTurnovers.Single().GrossAmount == 123.45m,
        "Migawka MyDR współdzieli listę obrotów lekarzy ze stanem aktywnym.");
    Require(snapshot.ApiBlockedUntilUtc == DateTimeOffset.Parse("2026-08-02T12:30:00Z", CultureInfo.InvariantCulture),
        "Migawka MyDR zgubiła Retry-After API.");
    var roundTrip = JsonSerializer.Deserialize<MyDrState>(JsonSerializer.Serialize(snapshot))
                    ?? throw new InvalidOperationException("Nie odczytano nowego stanu MyDR po zapisie JSON.");
    roundTrip.NormalizeAfterLoad();
    Require(roundTrip.DoctorTurnoverSchemaVersion == MyDrState.CurrentDoctorTurnoverSchemaVersion &&
            roundTrip.Months["2026-08"].DoctorBreakdownAvailable &&
            roundTrip.Months["2026-08"].DoctorTurnovers.Single().DisplayName == "Anna Kowalska",
        "Nowy format stanu MyDR nie przechodzi pełnego cyklu zapis/odczyt.");
    Require(!state.BindToConnection(connectionId),
        "Ponowne przypięcie tego samego konta MyDR nie powinno zerować stanu.");
    Require(state.BindToConnection(Guid.NewGuid()),
        "Zmiana konta MyDR nie została rozpoznana.");
    Require(state.Months.Count == 0 && state.Visits.Count == 0 && state.LastCheckLocalDate is null &&
            state.ApiBlockedUntilUtc is null,
        "Zmiana konta MyDR nie wyczyściła danych poprzedniego połączenia.");

    var legacyJson = $$"""
        {
          "ConnectionId": "{{connectionId}}",
          "LastCheckLocalDate": "2026-08-02",
          "Months": {
            "2026-08": { "Year": 2026, "Month": 8, "GrossAmount": 321.00, "VisitCount": 2 }
          },
          "Visits": {}
        }
        """;
    var legacy = JsonSerializer.Deserialize<MyDrState>(legacyJson)
                 ?? throw new InvalidOperationException("Nie odczytano starego stanu MyDR.");
    legacy.NormalizeAfterLoad();
    Require(!legacy.Months["2026-08"].DoctorBreakdownAvailable &&
            legacy.Months["2026-08"].GrossAmount == 321m,
        "Migracja starego stanu MyDR utraciła sumę albo oznaczyła nieistniejący podział jako gotowy.");
    Require(legacy.UpgradeDoctorTurnoverSchema() && legacy.LastCheckLocalDate is null &&
            legacy.DoctorTurnoverSchemaVersion == MyDrState.CurrentDoctorTurnoverSchemaVersion,
        "Migracja nie zaplanowała jednorazowego pobrania podziału według lekarzy.");
    Require(!legacy.UpgradeDoctorTurnoverSchema(),
        "Migracja podziału lekarzy uruchamia się więcej niż jeden raz.");

    var unboundLegacy = JsonSerializer.Deserialize<MyDrState>(
        """{"Months":{"2026-08":{"GrossAmount":99.00}},"Visits":{"8":{"VisitId":8,"VisitDate":"2026-08-01"}}}""")
        ?? throw new InvalidOperationException("Nie odczytano niezwiązanego starego stanu MyDR.");
    unboundLegacy.NormalizeAfterLoad();
    Require(unboundLegacy.BindToConnection(Guid.Empty) &&
            unboundLegacy.Months.Count == 0 && unboundLegacy.Visits.Count == 0,
        "Stan MyDR bez identyfikatora konta pozostał na dysku mimo braku poświadczeń.");

    var zone = TimeZoneInfo.CreateCustomTimeZone("Test/Warsaw", TimeSpan.FromHours(2), "Test", "Test");
    var now = DateTimeOffset.Parse("2026-08-02T10:00:00Z", CultureInfo.InvariantCulture);
    Require(MyDrDailySchedule.GetNextCheckUtc(now, new DateOnly(2026, 8, 1), zone) == now,
        "Niewykonane dzisiejsze sprawdzenie MyDR nie zostało zaplanowane od razu.");
    Require(MyDrDailySchedule.GetNextCheckUtc(now, new DateOnly(2026, 8, 2), zone) ==
            DateTimeOffset.Parse("2026-08-02T22:05:00Z", CultureInfo.InvariantCulture),
        "Kolejne sprawdzenie MyDR nie zostało zaplanowane na następny dzień czasu warszawskiego.");

    var warsaw = MyDrDailySchedule.WarsawTimeZone;
    Require(MyDrDailySchedule.GetNextCheckUtc(
                DateTimeOffset.Parse("2026-01-15T12:00:00Z", CultureInfo.InvariantCulture),
                new DateOnly(2026, 1, 15),
                warsaw) == DateTimeOffset.Parse("2026-01-15T23:05:00Z", CultureInfo.InvariantCulture),
        "Zimowy harmonogram MyDR nie uwzględnia czasu CET w Warszawie.");
    Require(MyDrDailySchedule.GetNextCheckUtc(
                DateTimeOffset.Parse("2026-07-15T12:00:00Z", CultureInfo.InvariantCulture),
                new DateOnly(2026, 7, 15),
                warsaw) == DateTimeOffset.Parse("2026-07-15T22:05:00Z", CultureInfo.InvariantCulture),
        "Letni harmonogram MyDR nie uwzględnia czasu CEST w Warszawie.");
}

static void TestMyDrDoctorTurnovers()
{
    var sources = new[]
    {
        new MyDrVisitTurnoverSource(1, " Jan ", " Kowalski ", new DateOnly(2026, 8, 1), 11, 100m),
        new MyDrVisitTurnoverSource(1, "Jan", "Nowak", new DateOnly(2026, 8, 3), 12, -20m),
        new MyDrVisitTurnoverSource(1, null, null, new DateOnly(2026, 8, 4), 13, 0m),
        new MyDrVisitTurnoverSource(2, "Adam", "Nowak", new DateOnly(2026, 8, 2), 21, 80m),
        new MyDrVisitTurnoverSource(3, "Zero", "Salda", new DateOnly(2026, 8, 2), 31, 50m),
        new MyDrVisitTurnoverSource(3, "Zero", "Salda", new DateOnly(2026, 8, 3), 32, -50m),
        new MyDrVisitTurnoverSource(4, "Ewa", "Korekta", new DateOnly(2026, 8, 4), 41, -10m),
        new MyDrVisitTurnoverSource(5, " \t ", null, new DateOnly(2026, 8, 5), 51, 5m)
    };

    var result = MyDrDoctorTurnoverCalculator.Calculate(sources);
    Require(result.Select(item => item.PersonnelId).SequenceEqual([2L, 1L, 5L, 4L]),
        "Podział obrotu MyDR ma niepoprawne sortowanie albo połączył osoby o tym samym nazwisku.");
    Require(result.Single(item => item.PersonnelId == 1).DisplayName == "Jan Nowak" &&
            result.Single(item => item.PersonnelId == 1).VisitCount == 3,
        "Podział MyDR nie zachował najnowszej dostępnej nazwy albo liczby wizyt lekarza.");
    Require(result.Single(item => item.PersonnelId == 5).DisplayName == "Personel MyDR #5",
        "Brakująca nazwa osoby MyDR nie otrzymała bezpiecznego opisu zastępczego.");
    Require(result.All(item => item.PersonnelId != 3) && result.Any(item => item.GrossAmount < 0m),
        "Saldo równe zero nie zostało ukryte albo ujemna korekta została utracona.");
    Require(result.Sum(item => item.GrossAmount) == sources.Sum(item => item.GrossAmount),
        "Suma obrotów lekarzy różni się od miesięcznego obrotu MyDR.");

    var summary = new MyDrMonthSummary
    {
        Year = 2026,
        Month = 8,
        GrossAmount = result.Sum(item => item.GrossAmount),
        DoctorBreakdownAvailable = true,
        DoctorTurnovers = result.Select(item => item.Snapshot()).Reverse().ToList()
    };
    Require(summary.NormalizeDoctorTurnovers() &&
            summary.DoctorTurnovers.Select(item => item.PersonnelId).SequenceEqual([2L, 1L, 5L, 4L]),
        "Podział lekarzy nie został poprawnie znormalizowany po odczycie z dysku.");
    var visibleRows = MyDrDoctorTurnoverPresentation.GetVisibleRows(summary);
    Require(visibleRows.Select(item => item.PersonnelId).SequenceEqual([2L, 1L, 5L, 4L]) &&
            visibleRows.Any(item => item.GrossAmount < 0m) &&
            visibleRows.All(item => item.GrossAmount != 0m),
        "Warstwa prezentacji MyDR nie ukrywa dokładnie sald zerowych.");
    visibleRows[0].GrossAmount = 0m;
    Require(summary.DoctorTurnovers[0].GrossAmount != 0m,
        "Warstwa prezentacji zwróciła mutowalny element stanu MyDR.");
    Require(MyDrPersonnelName.FromParts("Anna\nMaria", " Nowak\tTest ") == "Anna Maria Nowak Test",
        "Normalizacja nazwy personelu skleja wyrazy rozdzielone białymi znakami.");

    var inconsistent = new MyDrMonthSummary
    {
        GrossAmount = 5m,
        DoctorBreakdownAvailable = true,
        DoctorTurnovers =
        [
            new MyDrDoctorTurnover { PersonnelId = 1, DisplayName = "A", GrossAmount = 5m }
        ]
    };
    Require(!inconsistent.NormalizeDoctorTurnovers() &&
            !inconsistent.DoctorBreakdownAvailable && inconsistent.DoctorTurnovers.Count == 0,
        "Niespójny podział lekarzy został pokazany jako poprawny.");

    var currentVisit = new MyDrVisit
    {
        Id = 91,
        DoctorId = 71,
        DoctorName = "Maria",
        DoctorSurname = "Lekarska",
        Date = "2026-08-09",
        State = "Zakończona",
        VisitKind = "Prywatna"
    };
    var cachedVisit = new MyDrCachedVisit
    {
        VisitId = 91,
        VisitDate = new DateOnly(2026, 8, 9),
        GrossAmount = 147.50m,
        ServiceCount = 2
    };
    var calculatedSummary = MyDrMonthSummaryCalculator.Calculate(
        2026,
        8,
        DateTimeOffset.Parse("2026-08-10T10:00:00Z", CultureInfo.InvariantCulture),
        [new MyDrPerformedVisitTurnover(currentVisit, cachedVisit.VisitDate, cachedVisit)]);
    Require(calculatedSummary.GrossAmount == 147.50m && calculatedSummary.VisitCount == 1 &&
            calculatedSummary.ServiceCount == 2 && calculatedSummary.DoctorBreakdownAvailable &&
            calculatedSummary.DoctorTurnovers.Single().PersonnelId == 71 &&
            calculatedSummary.DoctorTurnovers.Single().DisplayName == "Maria Lekarska",
        "Miesięczne podsumowanie nie połączyło aktualnej osoby wizyty z poprawną kwotą cache.");

    try
    {
        _ = MyDrMonthSummaryCalculator.Calculate(
            2026,
            8,
            DateTimeOffset.UtcNow,
            [new MyDrPerformedVisitTurnover(currentVisit, cachedVisit.VisitDate,
                new MyDrCachedVisit { VisitId = 92, VisitDate = cachedVisit.VisitDate, GrossAmount = 147.50m })]);
        throw new InvalidOperationException("Podsumowanie MyDR zaakceptowało cache innej wizyty.");
    }
    catch (InvalidOperationException exception)
    {
        Require(exception.Message.Contains("Cache wizyty", StringComparison.Ordinal),
            "Niezgodny cache MyDR nie zwrócił bezpiecznego komunikatu.");
    }

    var performedWithoutPerson = new MyDrVisit
    {
        Id = 93,
        DoctorId = null,
        Date = "2026-08-10",
        State = "Zakończona",
        VisitKind = "Prywatna"
    };
    try
    {
        _ = MyDrMonthSummaryCalculator.Calculate(
            2026,
            8,
            DateTimeOffset.UtcNow,
            [new MyDrPerformedVisitTurnover(
                performedWithoutPerson,
                new DateOnly(2026, 8, 10),
                new MyDrCachedVisit
                {
                    VisitId = 93,
                    VisitDate = new DateOnly(2026, 8, 10),
                    GrossAmount = 10m,
                    ServiceCount = 1
                })]);
        throw new InvalidOperationException("Podsumowanie MyDR zaakceptowało wykonaną wizytę bez personelu.");
    }
    catch (MyDrApiException exception)
    {
        Require(exception.Message.Contains("identyfikatora osoby", StringComparison.OrdinalIgnoreCase),
            "Wykonana wizyta bez personelu nie zwróciła bezpiecznego komunikatu.");
    }

    try
    {
        _ = MyDrDoctorTurnoverCalculator.Calculate(
            [new MyDrVisitTurnoverSource(0, "A", "B", new DateOnly(2026, 8, 1), 1, 1m)]);
        throw new InvalidOperationException("Agregator MyDR zaakceptował niepoprawny identyfikator personelu.");
    }
    catch (MyDrApiException exception)
    {
        Require(exception.Message.Contains("identyfikatora osoby", StringComparison.OrdinalIgnoreCase),
            "Błąd identyfikatora personelu MyDR nie jest bezpieczny ani czytelny.");
    }

    try
    {
        _ = MyDrDoctorTurnoverCalculator.Calculate(
        [
            new MyDrVisitTurnoverSource(1, "A", "B", new DateOnly(2026, 8, 1), 1, decimal.MaxValue),
            new MyDrVisitTurnoverSource(1, "A", "B", new DateOnly(2026, 8, 2), 2, 1m)
        ]);
        throw new InvalidOperationException("Agregator MyDR zaakceptował kwotę spoza zakresu decimal.");
    }
    catch (OverflowException)
    {
        // Oczekiwane: synchronizacja zachowa poprzednią poprawną migawkę.
    }
}

static void TestApiTrafficPolicies()
{
    var visit = new MyDrVisit
    {
        Id = 17,
        Date = "2026-08-02",
        State = "Do rozliczenia",
        LatestModification = "2026-08-02T12:00:00"
    };
    var cached = new MyDrCachedVisit
    {
        VisitId = 17,
        VisitDate = new DateOnly(2026, 8, 2),
        State = "Do rozliczenia",
        LatestModification = "2026-08-02T12:00:00",
        GrossAmount = 100m
    };
    var currentMonth = new DateOnly(2026, 8, 1);
    Require(MyDrVisitCachePolicy.TryReuse(visit, new DateOnly(2026, 8, 2), cached, currentMonth) is { GrossAmount: 100m },
        "Niezmieniona wizyta MyDR nie korzysta z cache i generowałaby zbędny GET usług.");
    Require(MyDrVisitCachePolicy.TryReuse(visit, new DateOnly(2026, 8, 2), cached, currentMonth, forceRefresh: true) is null,
        "Pełne przeliczenie miesiąca MyDR nie omija cache wizyt.");
    visit.LatestModification = "2026-08-02T12:01:00";
    Require(MyDrVisitCachePolicy.TryReuse(visit, new DateOnly(2026, 8, 2), cached, currentMonth) is null,
        "Zmieniona wizyta MyDR błędnie korzysta z nieaktualnego cache.");
    visit.LatestModification = string.Empty;
    Require(MyDrVisitCachePolicy.TryReuse(visit, new DateOnly(2026, 8, 2), cached, currentMonth) is null,
        "Wizyta bez znacznika modyfikacji nie może bezpiecznie korzystać z cache.");

    Require(KsefXmlDownloadPolicy.ShouldStopQueue(HttpStatusCode.Unauthorized) &&
            KsefXmlDownloadPolicy.ShouldStopQueue(HttpStatusCode.Forbidden) &&
            KsefXmlDownloadPolicy.ShouldStopQueue(HttpStatusCode.InternalServerError) &&
            KsefXmlDownloadPolicy.ShouldStopQueue(HttpStatusCode.TooManyRequests) &&
            !KsefXmlDownloadPolicy.ShouldStopQueue(HttpStatusCode.NotFound),
        "Polityka kolejki XML nie rozróżnia awarii całego API od błędu pojedynczego dokumentu.");
    Require(KsefXmlDownloadPolicy.GetRetryDelay(1, HttpStatusCode.NotFound) == TimeSpan.FromMinutes(15) &&
            KsefXmlDownloadPolicy.GetRetryDelay(2, HttpStatusCode.NotFound) == TimeSpan.FromHours(1) &&
            KsefXmlDownloadPolicy.GetRetryDelay(3, HttpStatusCode.NotFound) == TimeSpan.FromHours(4) &&
            KsefXmlDownloadPolicy.GetRetryDelay(10, HttpStatusCode.NotFound) == TimeSpan.FromHours(24) &&
            KsefXmlDownloadPolicy.GetRetryDelay(1, HttpStatusCode.TooManyRequests, TimeSpan.FromHours(2)) ==
            TimeSpan.FromHours(2),
        "Backoff XML nie rośnie wykładniczo albo ignoruje Retry-After serwera.");

    var now = DateTimeOffset.UtcNow;
    var pendingInvoices = Enumerable.Range(1, 63)
        .Select(index => new StoredInvoice
        {
            KsefNumber = $"KSEF-{index}",
            DiscoveredAtUtc = now.AddMinutes(index),
            ViewedAtUtc = index == 1 ? null : now,
            NextXmlDownloadAttemptUtc = index == 2 ? now.AddHours(1) : null,
            Xml = index == 3 ? "<Faktura/>" : null
        })
        .ToList();
    var selected = KsefXmlDownloadPolicy.SelectPending(pendingInvoices, now, 60);
    Require(selected.Count == 60 && selected[0].KsefNumber == "KSEF-1" &&
            selected.All(invoice => invoice.KsefNumber is not ("KSEF-2" or "KSEF-3")),
        "Kolejka XML przekracza limit, ignoruje backoff albo nie daje pierwszeństwa nowej fakturze.");

    const int visitsPerDay = 20;
    const int days = 30;
    var previousDailyReloadRequests = visitsPerDay * days * (days + 1) / 2;
    var incrementalRequests = visitsPerDay * days;
    Require(previousDailyReloadRequests == 9300 && incrementalRequests == 600,
        "Test modelu obciążenia MyDR ma niepoprawne założenia.");
}

static void TestAtomicMyDrStateReplacement()
{
    var directory = Path.Combine(Path.GetTempPath(), "ksef-monitor-mydr-replace-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var path = Path.Combine(directory, "mydr-state.dat");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("POPRZEDNIE_KONTO"));
        File.WriteAllBytes(path + ".bak", Encoding.UTF8.GetBytes("BACKUP_POPRZEDNIEGO_KONTA"));
        File.WriteAllBytes(path + ".tmp", Encoding.UTF8.GetBytes("NIEDOKONCZONY_ZAPIS"));
        var replacement = Encoding.UTF8.GetBytes("NOWY_PUSTY_STAN");

        AppStore.AtomicReplaceWithoutBackup(path, replacement);

        Require(File.ReadAllBytes(path).SequenceEqual(replacement),
            "Atomowa zmiana konta MyDR nie zapisała nowego stanu.");
        Require(!File.Exists(path + ".bak") && !File.Exists(path + ".tmp"),
            "Po zmianie konta pozostała kopia lub plik tymczasowy danych poprzedniego konta MyDR.");
    }
    finally
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

static void TestStorageReadFailureClassification()
{
    // Trwale uszkodzona historia MyDR jest odkładana; chwilowa blokada (także
    // samej kopii .bak, zgłaszana jako IOException z błędem pliku głównego
    // w środku) oraz brak DPAPI poza Windows nie mogą jej odłożyć.
    Require(AppStore.IsPermanentReadFailure(new InvalidDataException("uszkodzony")),
        "Uszkodzona zawartość pliku nie została uznana za trwały błąd odczytu.");
    // DPAPI: tylko odrzucenie danych lub klucza jest trwałe. Inne kody (np.
    // usługa LSA niegotowa tuż po zalogowaniu) nie mogą odłożyć historii.
    foreach (var code in new[] { 13, unchecked((int)0x80090005), unchecked((int)0x8009000B) })
        Require(AppStore.IsPermanentReadFailure(new DataProtectionException(code)) &&
                AppStore.IsPermanentReadFailure(
                    new InvalidDataException("plik i kopia", new DataProtectionException(code))),
            $"Odrzucenie danych przez DPAPI (kod {code}) nie zostało uznane za trwały błąd odczytu.");
    foreach (var code in new[] { 1722, 5, 2, unchecked((int)0x8009000D) })
        Require(!AppStore.IsPermanentReadFailure(new DataProtectionException(code)) &&
                !AppStore.IsPermanentReadFailure(
                    new InvalidDataException("plik i kopia", new DataProtectionException(code))),
            $"Chwilowy błąd DPAPI (kod {code}) pozwolił odłożyć historię MyDR.");
    Require(new DataProtectionException(13) is InvalidOperationException &&
            new DataProtectionException(13).Message.Contains("DPAPI", StringComparison.Ordinal),
        "Błąd DPAPI zmienił typ bazowy lub treść rozpoznawaną przez komunikaty.");
    Require(AppStore.IsPermanentReadFailure(new InvalidOperationException("niespójny cache")),
        "Niespójna zawartość pliku nie została uznana za trwały błąd odczytu.");
    Require(AppStore.IsPermanentReadFailure(new JsonException("niepoprawny JSON")),
        "Niepoprawny JSON nie został uznany za trwały błąd odczytu.");
    Require(AppStore.IsPermanentReadFailure(
            new InvalidDataException("plik i kopia", new FileNotFoundException("brak pliku głównego"))),
        "Brak pliku głównego i uszkodzona kopia nie zostały uznane za trwały błąd odczytu.");
    Require(!AppStore.IsPermanentReadFailure(new IOException("plik zablokowany")),
        "Zablokowany plik został uznany za trwale uszkodzony.");
    Require(!AppStore.IsPermanentReadFailure(new UnauthorizedAccessException("brak dostępu")),
        "Chwilowy brak dostępu został uznany za trwały błąd odczytu.");
    Require(!AppStore.IsPermanentReadFailure(
            new IOException("kopia zablokowana", new InvalidDataException("uszkodzony plik główny"))),
        "Zablokowana kopia .bak pozwoliła odłożyć historię MyDR.");
    Require(!AppStore.IsPermanentReadFailure(
            new InvalidDataException("plik i kopia", new IOException("plik główny zablokowany"))),
        "Zablokowany plik główny z uszkodzoną kopią został uznany za trwale uszkodzony.");
    Require(!AppStore.IsPermanentReadFailure(new PlatformNotSupportedException("brak DPAPI")),
        "Brak DPAPI poza Windows pozwolił odłożyć historię MyDR.");

    // Odłożony odnowiony token zapisujemy tylko na niezmieniony plik.
    var connectionId = Guid.NewGuid();
    MyDrCredentials Credentials(string secret, string token) => new()
    {
        ConnectionId = connectionId,
        ClientId = "TEST_ONLY_CLIENT",
        ClientSecret = secret,
        RefreshToken = token
    };
    var rotationBase = Credentials("TEST_ONLY_SECRET", "TEST_ONLY_REFRESH_OLD");
    Require(AppStore.MyDrCredentialsMatch(rotationBase, Credentials("TEST_ONLY_SECRET", "TEST_ONLY_REFRESH_OLD")),
        "Identyczne dane MyDR nie zostały uznane za niezmienione.");
    Require(!AppStore.MyDrCredentialsMatch(rotationBase, Credentials("TEST_ONLY_SECRET_NEW", "TEST_ONLY_REFRESH_OLD")),
        "Nowy Client secret zapisany przez użytkownika mógłby zostać nadpisany odłożonym tokenem.");
    Require(!AppStore.MyDrCredentialsMatch(rotationBase, Credentials("TEST_ONLY_SECRET", "TEST_ONLY_REFRESH_NEW")),
        "Nowy Refresh Token zapisany przez użytkownika mógłby zostać nadpisany odłożonym tokenem.");
    var otherConnection = Credentials("TEST_ONLY_SECRET", "TEST_ONLY_REFRESH_OLD");
    otherConnection.ConnectionId = Guid.NewGuid();
    Require(!AppStore.MyDrCredentialsMatch(rotationBase, otherConnection),
        "Dane innego połączenia MyDR zostały uznane za niezmienione.");
    Require(!AppStore.MyDrCredentialsMatch(null, rotationBase) && !AppStore.MyDrCredentialsMatch(rotationBase, null),
        "Brak zapisanych danych MyDR został uznany za niezmieniony plik.");
}

static async Task TestMyDrProtocolAsync()
{
    var clientId = "TEST_ONLY_CLIENT_" + Guid.NewGuid().ToString("N");
    var clientSecret = "TEST_ONLY_SECRET_" + Guid.NewGuid().ToString("N");
    var refreshToken = "TEST_ONLY_REFRESH_" + Guid.NewGuid().ToString("N");
    var rotatedRefreshToken = "TEST_ONLY_ROTATED_" + Guid.NewGuid().ToString("N");
    var accessToken = "TEST_ONLY_ACCESS_" + Guid.NewGuid().ToString("N");
    var tokenRequestCount = 0;
    var requestedPages = new List<int>();
    var serviceRequestCount = 0;
    string? immediatelyPersistedRefreshToken = null;

    using var handler = new DelegateHandler(async (message, cancellationToken) =>
    {
        Require(message.RequestUri?.Host == "edm.mydr.pl", "Klient MyDR nie używa produkcyjnego hosta.");
        var path = message.RequestUri?.AbsolutePath ?? string.Empty;
        if (path.EndsWith("/o/token/", StringComparison.Ordinal))
        {
            tokenRequestCount++;
            Require(message.Method == HttpMethod.Post, "OAuth MyDR nie używa POST.");
            var form = ParseForm(await message.Content!.ReadAsStringAsync(cancellationToken));
            Require(form.Count == 4 &&
                    form["grant_type"] == "refresh_token" &&
                    form["client_id"] == clientId &&
                    form["client_secret"] == clientSecret &&
                    form["refresh_token"] == refreshToken,
                "Żądanie OAuth MyDR nie zawiera dokładnie wymaganych danych.");
            return Json(HttpStatusCode.OK,
                $$"""{"expires_in":36000,"access_token":"{{accessToken}}","token_type":"Bearer","scope":"profile external_api","refresh_token":"{{rotatedRefreshToken}}","requires_2fa":false}""");
        }

        Require(message.Headers.Authorization?.Scheme == "Bearer" &&
                message.Headers.Authorization.Parameter == accessToken,
            "Zapytanie MyDR nie używa uzyskanego Bearer tokena.");
        if (path.EndsWith("/visits/", StringComparison.Ordinal))
        {
            var query = ParseForm((message.RequestUri?.Query ?? string.Empty).TrimStart('?'));
            Require(query["visit_kind"] == "Prywatna" && query["date_from"] == "2026-08-01" &&
                    query["date_to"] == "2026-08-31" && query["page_size"] == "500",
                "Lista wizyt MyDR nie używa poprawnego rodzaju lub zakresu dat.");
            var page = int.Parse(query["page"], CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            return page == 1
                ? Json(HttpStatusCode.OK, """{"current_page":1,"last_page":2,"count":2,"next":"https://niezaufany.example/strona/2","results":[{"id":11,"doctor":"71","doctor_name":"Anna","doctor_surname":"Kowalska","date":"2026-08-02","state":"Do rozliczenia","visit_kind":"Prywatna","latest_modification":"2026-08-02T12:00:00"}]}""")
                : Json(HttpStatusCode.OK, """{"current_page":2,"last_page":2,"count":2,"next":null,"results":[{"id":12,"doctor":null,"date":"2026-08-03","state":"Zaplanowana","visit_kind":"Prywatna","latest_modification":"2026-08-02T13:00:00"}]}""");
        }

        if (path.EndsWith("/visits/11/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK,
                """[{"id":"101","name":{"historyczny_format":true},"quantity":"2.00","base_price":100.00,"discount":10.00,"value":190.00},{"id":102,"insurer_service_code":12345,"quantity":1,"base_price":"50.00","discount":null,"value":"50.00"}]""");
        }

        if (path.EndsWith("/visits/12/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK,
                """[{"id":201,"quantity":2,"base_price":"100.00","discount":"10.00","value":"190.00"}]""");
        }

        if (path.EndsWith("/visits/13/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK,
                """{"count":1,"next":null,"results":[{"id":301,"value":"190.00"}]}""");
        }

        if (path.EndsWith("/visits/14/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK,
                """[{"id":401,"name":"DANE_MEDYCZNE_TEST","value":"DANE_MEDYCZNE_TEST"}]""");
        }

        if (path.EndsWith("/visits/15/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK, """[{"id":501,"value":null}]""");
        }

        if (path.EndsWith("/visits/16/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK, """[{"id":601,"value":-10.50},{"id":602,"value":"-0.50"}]""");
        }

        if (path.EndsWith("/visits/17/services/", StringComparison.Ordinal))
        {
            serviceRequestCount++;
            return Json(HttpStatusCode.OK, "[]");
        }

        return Json(HttpStatusCode.NotFound, """{"detail":"Nieobsłużona ścieżka testowa"}""");
    });

    var credentials = new MyDrCredentials
    {
        ClientId = clientId,
        ClientSecret = clientSecret,
        RefreshToken = refreshToken
    };
    using var client = new MyDrApiClient(
        credentials,
        handler,
        rotated => immediatelyPersistedRefreshToken = rotated,
        TimeSpan.Zero);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = await client.AuthenticateAsync(timeout.Token);
    Require(tokenRequestCount == 1 && token.RotatedRefreshToken == rotatedRefreshToken &&
            immediatelyPersistedRefreshToken == rotatedRefreshToken &&
            client.TakeRotatedRefreshToken() == rotatedRefreshToken && client.TakeRotatedRefreshToken() is null,
        "Klient MyDR nie przekazał rotacji Refresh Tokena do natychmiastowego zapisu.");
    var visits = await client.GetPrivateVisitsAsync(new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31), timeout.Token);
    Require(requestedPages.SequenceEqual([1, 2]) && visits.Select(visit => visit.Id).SequenceEqual([11L, 12L]),
        "Klient MyDR nie obsłużył bezpiecznie paginacji lub filtra wizyt prywatnych.");
    Require(visits[0].DoctorId == 71 && visits[0].DoctorName == "Anna" && visits[0].DoctorSurname == "Kowalska" &&
            visits[1].DoctorId is null && !visits[1].IsPerformed,
        "Klient MyDR nie odczytał osoby realizującej albo odrzucił niewykonaną wizytę bez przypisanej osoby.");
    var services = await client.GetVisitServicesAsync(11, timeout.Token);
    Require(serviceRequestCount == 1 &&
            services.Select(service => service.Id).SequenceEqual([101L, 102L]) &&
            services.Sum(MyDrApiClient.GetServiceGrossValue) == 240m,
        "Klient MyDR nie obsłużył produkcyjnego wariantu liczba/tekst w polach usług.");
    var documentedServices = await client.GetVisitServicesAsync(12, timeout.Token);
    Require(documentedServices.Sum(MyDrApiClient.GetServiceGrossValue) == 190m,
        "Klient MyDR przestał obsługiwać udokumentowany tekstowy format kwot.");
    var corrections = await client.GetVisitServicesAsync(16, timeout.Token);
    Require(corrections.Sum(MyDrApiClient.GetServiceGrossValue) == -11m,
        "Klient MyDR nie zachował ujemnych wartości korekt.");
    var emptyServices = await client.GetVisitServicesAsync(17, timeout.Token);
    Require(emptyServices.Count == 0,
        "Klient MyDR nie zaakceptował poprawnej pustej listy usług.");

    try
    {
        _ = await client.GetVisitServicesAsync(13, timeout.Token);
        throw new InvalidOperationException("Klient MyDR zaakceptował nieudokumentowany obiekt zamiast tablicy usług.");
    }
    catch (MyDrApiException exception)
    {
        Require(exception.Message.Contains("otrzymano obiekt", StringComparison.Ordinal),
            "Błąd struktury usług nie wskazuje bezpiecznie rodzaju odpowiedzi.");
    }

    try
    {
        _ = await client.GetVisitServicesAsync(14, timeout.Token);
        throw new InvalidOperationException("Klient MyDR zaakceptował niepoprawną kwotę usługi.");
    }
    catch (MyDrApiException exception)
    {
        Require(!exception.Message.Contains("DANE_MEDYCZNE_TEST", StringComparison.Ordinal),
            "Wyjątek parsera MyDR ujawnił treść odpowiedzi medycznej.");
    }

    var missingValue = await client.GetVisitServicesAsync(15, timeout.Token);
    try
    {
        _ = MyDrApiClient.GetServiceGrossValue(missingValue.Single());
        throw new InvalidOperationException("Klient MyDR potraktował brak kwoty jako zero.");
    }
    catch (MyDrApiException exception)
    {
        Require(exception.Message.Contains("kwoty brutto", StringComparison.OrdinalIgnoreCase),
            "Brak kwoty usługi nie zwrócił bezpiecznego komunikatu.");
    }

    Require(tokenRequestCount == 1 && requestedPages.Count == 2 && serviceRequestCount == 7,
        "Klient MyDR wykonał nadmiarowe logowanie, stronę listy albo pobranie usług.");

}

static async Task TestMyDrRetryAndPacingAsync()
{
    var tokenRequests = 0;
    var visitOneRequests = 0;
    var visitTwoRequests = 0;
    var accessToken = string.Empty;
    var requestTimes = new List<DateTimeOffset>();

    using var handler = new DelegateHandler((message, _) =>
    {
        var path = message.RequestUri?.AbsolutePath ?? string.Empty;
        if (path.EndsWith("/o/token/", StringComparison.Ordinal))
        {
            tokenRequests++;
            accessToken = $"access-{tokenRequests}";
            return Task.FromResult(Json(HttpStatusCode.OK,
                $$"""{"expires_in":36000,"access_token":"{{accessToken}}","token_type":"Bearer","scope":"external_api","requires_2fa":false}"""));
        }

        Require(message.Headers.Authorization?.Parameter == accessToken,
            "Ponowione żądanie MyDR nie użyło nowego Access Tokena.");
        requestTimes.Add(DateTimeOffset.UtcNow);
        if (path.EndsWith("/visits/1/services/", StringComparison.Ordinal))
        {
            visitOneRequests++;
            return Task.FromResult(visitOneRequests == 1
                ? Json(HttpStatusCode.Unauthorized, "{}")
                : Json(HttpStatusCode.OK, "[]"));
        }

        if (path.EndsWith("/visits/2/services/", StringComparison.Ordinal))
        {
            visitTwoRequests++;
            var limited = Json(HttpStatusCode.TooManyRequests, "{}");
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(31));
            return Task.FromResult(limited);
        }

        return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
    });

    var credentials = new MyDrCredentials
    {
        ClientId = "client",
        ClientSecret = "secret",
        RefreshToken = "refresh"
    };
    using var client = new MyDrApiClient(credentials, handler, minimumRequestInterval: TimeSpan.FromMilliseconds(40));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await client.AuthenticateAsync(timeout.Token);
    _ = await client.GetVisitServicesAsync(1, timeout.Token);
    Require(tokenRequests == 2 && visitOneRequests == 2,
        "HTTP 401 MyDR nie wykonał dokładnie jednego odnowienia tokena i jednej ponownej próby.");

    try
    {
        _ = await client.GetVisitServicesAsync(2, timeout.Token);
        throw new InvalidOperationException("Klient MyDR zignorował HTTP 429.");
    }
    catch (MyDrApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.TooManyRequests &&
                exception.RetryAfter is { TotalSeconds: >= 30 and <= 31 } &&
                visitTwoRequests == 1,
            "MyDR 429 został ponowiony albo utracono Retry-After.");
    }

    Require(requestTimes.Count == 3 &&
            requestTimes.Zip(requestTimes.Skip(1), (left, right) => right - left)
                .All(interval => interval >= TimeSpan.FromMilliseconds(30)),
        "Klient MyDR nie rozkłada kolejnych żądań API w czasie.");
}

static Dictionary<string, string> ParseForm(string value) => value
    .Split('&', StringSplitOptions.RemoveEmptyEntries)
    .Select(part => part.Split('=', 2))
    .ToDictionary(
        part => Uri.UnescapeDataString(part[0].Replace('+', ' ')),
        part => Uri.UnescapeDataString((part.Length > 1 ? part[1] : string.Empty).Replace('+', ' ')),
        StringComparer.Ordinal);

static async Task TestKsefProtocolAsync()
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=KSeF Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var generator = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);
    using var certificate = request.Create(
        request.SubjectName,
        generator,
        DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow.AddDays(1),
        RandomNumberGenerator.GetBytes(16));
    var certificateBase64 = Convert.ToBase64String(certificate.Export(X509ContentType.Cert));
    var publicKeyId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    const long timestampMs = 1785600000000;
    const string secret = "testowy-token-ksef";
    var querySeen = false;
    var invoiceDownloadSeen = false;
    var rateLimitNext = false;
    var badRequestNext = false;
    var missingHwmNext = false;
    var unauthorizedMetadataResponses = 0;
    var unauthorizedXmlResponses = 0;
    var xmlReservations = 0;
    var pagedMode = false;
    string? damagedField = null;
    var requestedPages = new List<int>();
    HttpStatusCode? refreshFailureStatus = null;
    var expectedAccessToken = "access-token";
    var refreshSequence = 0;
    var requestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
    var metadataRanges = new List<(DateTimeOffset From, DateTimeOffset? To, bool RestrictToHwm)>();
    var metadataRequestTimes = new List<DateTimeOffset>();
    var metadataProtocolReservations = 0;

    using var handler = new DelegateHandler(async (message, cancellationToken) =>
    {
        var path = message.RequestUri?.AbsolutePath ?? string.Empty;
        requestCounts[path] = requestCounts.GetValueOrDefault(path) + 1;
        if (path.EndsWith("/security/public-key-certificates", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, $$"""[{"certificate":"{{certificateBase64}}","publicKeyId":"{{publicKeyId}}","validFrom":"2025-01-01T00:00:00Z","validTo":"2030-01-01T00:00:00Z","usage":["KsefTokenEncryption"]}]""");

        if (path.EndsWith("/auth/challenge", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, $$"""{"challenge":"20260801-CR-TEST","timestamp":"2026-08-01T00:00:00Z","timestampMs":{{timestampMs}}}""");

        if (path.EndsWith("/auth/ksef-token", StringComparison.Ordinal))
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(cancellationToken));
            var encrypted = Convert.FromBase64String(body.RootElement.GetProperty("encryptedToken").GetString()!);
            var clear = Encoding.UTF8.GetString(rsa.Decrypt(encrypted, RSAEncryptionPadding.OaepSHA256));
            Require(clear == $"{secret}|{timestampMs}", "Niepoprawne szyfrowanie tokena KSeF.");
            Require(body.RootElement.GetProperty("contextIdentifier").GetProperty("value").GetString() == "5265877635", "Niepoprawny kontekst NIP.");
            Require(body.RootElement.GetProperty("publicKeyId").GetString() == publicKeyId, "Brak selektora publicKeyId.");
            return Json(HttpStatusCode.Accepted, """{"referenceNumber":"AUTH-REF","authenticationToken":{"token":"auth-token","validUntil":"2030-01-01T00:00:00Z"}}""");
        }

        if (path.EndsWith("/auth/AUTH-REF", StringComparison.Ordinal))
        {
            Require(message.Headers.Authorization?.Parameter == "auth-token", "Brak AuthenticationToken przy sprawdzeniu statusu.");
            return Json(HttpStatusCode.OK, """{"authenticationMethod":"Token","authenticationMethodInfo":{"category":"Token","code":"token","displayName":"Token"},"startDate":"2026-08-01T00:00:00Z","status":{"code":200,"description":"OK"}}""");
        }

        if (path.EndsWith("/auth/token/redeem", StringComparison.Ordinal))
        {
            Require(message.Headers.Authorization?.Parameter == "auth-token", "Brak AuthenticationToken przy redeem.");
            return Json(HttpStatusCode.OK, """{"accessToken":{"token":"access-token","validUntil":"2030-01-01T00:00:00Z"},"refreshToken":{"token":"refresh-token","validUntil":"2030-01-02T00:00:00Z"}}""");
        }

        if (path.EndsWith("/auth/token/refresh", StringComparison.Ordinal))
        {
            Require(message.Headers.Authorization?.Parameter == "refresh-token", "Brak RefreshToken przy odnowieniu sesji KSeF.");
            if (refreshFailureStatus is { } failureStatus)
            {
                refreshFailureStatus = null;
                var failure = Json(failureStatus, """{"detail":"Chwilowy błąd odnowienia"}""");
                if (failureStatus == HttpStatusCode.TooManyRequests)
                    failure.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(37));
                return failure;
            }
            expectedAccessToken = $"access-token-refreshed-{++refreshSequence}";
            return Json(HttpStatusCode.OK,
                JsonSerializer.Serialize(new
                {
                    accessToken = new { token = expectedAccessToken, validUntil = "2030-01-01T00:00:00Z" }
                }));
        }

        if (path.EndsWith("/invoices/query/metadata", StringComparison.Ordinal))
        {
            if (pagedMode || damagedField is not null)
            {
                var query = message.RequestUri!.Query;
                var offsetText = query.Split('&').Single(x => x.TrimStart('?').StartsWith("pageOffset=", StringComparison.Ordinal));
                var offset = int.Parse(offsetText.Split('=')[1], CultureInfo.InvariantCulture);
                requestedPages.Add(offset);
                var invoice = new Dictionary<string, object?>
                {
                    ["ksefNumber"] = $"resume-{offset}", ["invoiceNumber"] = $"FV/{offset}",
                    ["issueDate"] = "2026-08-01", ["permanentStorageDate"] = "2026-08-01T10:02:00Z",
                    ["netAmount"] = 100m, ["vatAmount"] = 23m, ["grossAmount"] = 123m, ["currency"] = "PLN"
                };
                if (damagedField is not null) invoice.Remove(damagedField);
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    hasMore = pagedMode && offset < 2, isTruncated = false,
                    permanentStorageHwmDate = "2026-08-01T12:00:00Z", invoices = new[] { invoice }
                }));
            }
            metadataRequestTimes.Add(DateTimeOffset.UtcNow);
            Require(message.Headers.Authorization?.Parameter == expectedAccessToken, "Brak aktualnego AccessToken przy pobieraniu metadanych.");
            if (unauthorizedMetadataResponses > 0)
            {
                unauthorizedMetadataResponses--;
                return Json(HttpStatusCode.Unauthorized, "{}");
            }
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(cancellationToken));
            Require(body.RootElement.GetProperty("subjectType").GetString() == "Subject2", "Zapytanie nie dotyczy faktur otrzymanych.");
            var dateRange = body.RootElement.GetProperty("dateRange");
            Require(dateRange.GetProperty("dateType").GetString() == "PermanentStorage", "Zapytanie nie używa PermanentStorage.");
            var restrictToHwm = dateRange.GetProperty("restrictToPermanentStorageHwmDate").GetBoolean();
            var rangeFrom = dateRange.GetProperty("from").GetDateTimeOffset();
            var rangeTo = dateRange.TryGetProperty("to", out var toElement) ? toElement.GetDateTimeOffset() : (DateTimeOffset?)null;
            metadataRanges.Add((rangeFrom, rangeTo, restrictToHwm));
            querySeen = true;
            if (badRequestNext)
            {
                badRequestNext = false;
                return Json(HttpStatusCode.BadRequest, """
                {
                  "title":"Bad Request","status":400,"detail":"Żądanie jest nieprawidłowe.",
                  "errors":[{"code":21183,"description":"Zakres filtrowania wykracza poza dostępny zakres danych.",
                    "details":["Parametr dateRange.from jest późniejszy niż PermanentStorageHwmDate."]}]
                }
                """);
            }
            if (rateLimitNext)
            {
                rateLimitNext = false;
                var limited = Json(HttpStatusCode.TooManyRequests, """{"detail":"Limit żądań"}""");
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
                return limited;
            }
            if (missingHwmNext)
            {
                missingHwmNext = false;
                return Json(HttpStatusCode.OK, """{"hasMore":false,"isTruncated":false,"invoices":[]}""");
            }
            return Json(HttpStatusCode.OK, """
            {
              "hasMore":false,"isTruncated":false,"permanentStorageHwmDate":"2026-08-01T12:00:00Z",
              "invoices":[{
                "ksefNumber":"5265877635-20260801-TEST","invoiceNumber":"FV/TEST/1","issueDate":"2026-08-01",
                "invoicingDate":"2026-08-01T10:00:00Z","acquisitionDate":"2026-08-01T10:01:00Z","permanentStorageDate":"2026-08-01T10:02:00Z",
                "seller":{"nip":"1111111111","name":"Test Sp. z o.o."},"buyer":{"identifier":{"type":"Nip","value":"5265877635"},"name":"Nabywca"},
                "netAmount":100.00,"vatAmount":23.00,"grossAmount":123.00,"currency":"PLN","invoiceType":"Vat",
                "formCode":{"systemCode":"FA (3)","schemaVersion":"1-0E","value":"FA"},"invoicingMode":"Online","hasAttachment":false,"isSelfInvoicing":false,"invoiceHash":"abc"
              }]
            }
            """);
        }

        if (path.EndsWith("/invoices/ksef/5265877635-20260801-TEST", StringComparison.Ordinal))
        {
            if (unauthorizedXmlResponses-- > 0) return Json(HttpStatusCode.Unauthorized, "{}");
            Require(message.Headers.Authorization?.Parameter == expectedAccessToken, "Brak AccessToken przy pobieraniu XML faktury.");
            invoiceDownloadSeen = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<Faktura><Fa><P_2>FV/TEST/1</P_2></Fa></Faktura>", Encoding.UTF8, "application/xml")
            };
        }

        return Json(HttpStatusCode.NotFound, """{"detail":"Nieobsłużona ścieżka testowa"}""");
    });

    var settings = new AppSettings { Nip = "5265877635" };
    using var client = new KsefApiClient(
        settings,
        secret,
        handler,
        metadataRequestInterval: TimeSpan.Zero,
        metadataRequestReservation: _ =>
        {
            metadataProtocolReservations++;
            return Task.CompletedTask;
        },
        invoiceRequestReservation: _ =>
        {
            xmlReservations++;
            return Task.CompletedTask;
        });
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await client.AuthenticateAsync(timeout.Token);
    Require(CountRequests(requestCounts, "/security/public-key-certificates") == 1 &&
            CountRequests(requestCounts, "/auth/challenge") == 1 &&
            CountRequests(requestCounts, "/auth/ksef-token") == 1 &&
            CountRequests(requestCounts, "/auth/AUTH-REF") == 1 &&
            CountRequests(requestCounts, "/auth/token/redeem") == 1,
        "Pełne uwierzytelnienie KSeF wykonało nadmiarową liczbę żądań.");
    await client.VerifyInvoiceReadAccessAsync(timeout.Token);
    Require(metadataRanges.Count == 1 && !metadataRanges[0].RestrictToHwm,
        "Test uprawnienia InvoiceRead może fałszywie zwrócić błąd HWM 21183.");
    metadataRanges.Clear();
    var result = await client.QueryReceivedInvoicesAsync(
        DateTimeOffset.Parse("2026-07-01T00:00:00+02:00", CultureInfo.InvariantCulture),
        timeout.Token);
    Require(querySeen, "Nie wysłano zapytania o metadane.");
    Require(result.Invoices.Count == 1, "Nie odczytano metadanych z API.");
    Require(result.Invoices[0].SellerName == "Test Sp. z o.o.", "Nie odczytano nazwy sprzedawcy z API.");
    Require(result.Invoices[0].GrossAmount == 123.00m, "Nie odczytano kwoty brutto z API.");
    var downloadedXml = await client.DownloadInvoiceXmlAsync("5265877635-20260801-TEST", timeout.Token);
    Require(invoiceDownloadSeen && downloadedXml.Contains("FV/TEST/1", StringComparison.Ordinal),
        "Klient nie pobrał pełnego XML faktury po numerze KSeF.");
    unauthorizedXmlResponses = 1;
    _ = await client.DownloadInvoiceXmlAsync("5265877635-20260801-TEST", timeout.Token);
    Require(xmlReservations == 3 && CountRequests(requestCounts, "/invoices/ksef/5265877635-20260801-TEST") == 3,
        "Retry XML po 401 nie zarezerwowało osobnego żądania.");

    foreach (var field in new[] { "grossAmount", "netAmount", "vatAmount", "issueDate", "currency", "ksefNumber" })
    {
        damagedField = field;
        var rejected = false;
        try { _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-1), timeout.Token); }
        catch (KsefApiException) { rejected = true; }
        Require(rejected, $"Zaakceptowano niepełne metadane bez pola {field}.");
    }
    damagedField = null;
    pagedMode = true;
    requestedPages.Clear();
    MetadataQueryCheckpoint? checkpoint = null;
    var resumeFrom = DateTimeOffset.UtcNow.AddMinutes(-1);
    try
    {
        _ = await client.QueryReceivedInvoicesAsync(resumeFrom, timeout.Token, saveCheckpoint: next =>
        {
            checkpoint = JsonSerializer.Deserialize<MetadataQueryCheckpoint>(JsonSerializer.Serialize(next));
            throw new OperationCanceledException("Symulowany restart po pierwszej stronie.");
        });
    }
    catch (OperationCanceledException) { }
    Require(checkpoint?.PageOffset == 1, "Nie zapisano kursora kolejnej strony przed restartem.");
    var resumed = await client.QueryReceivedInvoicesAsync(resumeFrom, timeout.Token, checkpoint, next =>
    {
        checkpoint = next;
        return Task.CompletedTask;
    });
    Require(requestedPages.Count == 3 && requestedPages[0] == 0 && requestedPages[1] == 1 &&
            requestedPages[2] == 2 && resumed.Invoices.Count == 3,
        "Wznowienie powtórzyło odebrane strony lub zgubiło dokumenty.");
    _ = await client.QueryReceivedInvoicesAsync(resumeFrom, timeout.Token, checkpoint, _ => Task.CompletedTask);
    Require(requestedPages.Count == 3, "Ukończony checkpoint niepotrzebnie ponownie odpytuje KSeF.");
    pagedMode = false;

    metadataRanges.Clear();
    var longRangeFrom = DateTimeOffset.UtcNow.AddMonths(-3);
    var longRangeResult = await client.QueryReceivedInvoicesAsync(longRangeFrom, timeout.Token);
    Require(metadataRanges.Count == 2, "Zakres dłuższy niż limit KSeF nie został podzielony na dwa okna.");
    Require(metadataRanges.All(range => range.RestrictToHwm), "Synchronizacja nie ogranicza wszystkich okien do stabilnego HWM.");
    Require(metadataRanges[0].From == longRangeFrom && metadataRanges[0].To == longRangeFrom.AddMonths(2),
        "Pierwsze okno metadanych nie ma bezpiecznej długości dwóch miesięcy.");
    Require(metadataRanges[0].To is { } firstWindowEnd &&
            metadataRanges[1].From == firstWindowEnd && metadataRanges[1].To is null,
        "Okna metadanych nie są przylegające lub ostatnie okno ma zbędną datę końcową.");
    Require(longRangeResult.Invoices.Count == 1, "Deduplikacja faktur na granicach okien nie działa.");

    // Otwarte okno zapisane przed tygodniami (aplikacja długo wyłączona) musi
    // zostać zamknięte na limicie dwóch miesięcy, inaczej KSeF odrzuci zakres.
    metadataRanges.Clear();
    var staleFrom = DateTimeOffset.UtcNow.AddMonths(-3);
    var staleCheckpoint = new MetadataQueryCheckpoint
    {
        From = staleFrom, WindowFrom = staleFrom, RangeFrom = staleFrom, WindowTo = null, PageOffset = 1
    };
    var staleResult = await client.QueryReceivedInvoicesAsync(staleFrom, timeout.Token, staleCheckpoint, _ => Task.CompletedTask);
    Require(metadataRanges.Count == 2 &&
            metadataRanges[0].From == staleFrom && metadataRanges[0].To == staleFrom.AddMonths(2) &&
            metadataRanges[1].From == staleFrom.AddMonths(2) && metadataRanges[1].To is null &&
            staleResult.Invoices.Count == 1,
        "Przeterminowany otwarty punkt wznowienia KSeF nie został podzielony na dozwolone okna.");

    var fullAuthRequestsBeforeRefreshFailure = CountFullKsefAuthenticationRequests(requestCounts);
    var refreshRequestsBefore = CountRequests(requestCounts, "/auth/token/refresh");
    var metadataRequestsBefore = CountRequests(requestCounts, "/invoices/query/metadata");
    unauthorizedMetadataResponses = 1;
    refreshFailureStatus = HttpStatusCode.TooManyRequests;
    try
    {
        await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient KSeF zignorował 429 podczas odnowienia tokena.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.TooManyRequests &&
                exception.RetryAfter is { TotalSeconds: >= 36 and <= 37 },
            "Odnowienie KSeF utraciło HTTP 429 lub Retry-After.");
    }
    Require(CountRequests(requestCounts, "/auth/token/refresh") == refreshRequestsBefore + 1 &&
            CountRequests(requestCounts, "/invoices/query/metadata") == metadataRequestsBefore + 1 &&
            CountFullKsefAuthenticationRequests(requestCounts) == fullAuthRequestsBeforeRefreshFailure,
        "Błąd 429 refresh tokena uruchomił zbędne pełne logowanie KSeF.");

    // Po chwilowym błędzie refresh token pozostaje użyteczny; następna próba
    // wymaga dokładnie jednego refresh i jednego żądania docelowego.
    refreshRequestsBefore = CountRequests(requestCounts, "/auth/token/refresh");
    metadataRequestsBefore = CountRequests(requestCounts, "/invoices/query/metadata");
    _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
    Require(CountRequests(requestCounts, "/auth/token/refresh") == refreshRequestsBefore + 1 &&
            CountRequests(requestCounts, "/invoices/query/metadata") == metadataRequestsBefore + 1,
        "Ciepłe odnowienie KSeF wykonało więcej niż jedno żądanie refresh lub metadata.");

    refreshRequestsBefore = CountRequests(requestCounts, "/auth/token/refresh");
    metadataRequestsBefore = CountRequests(requestCounts, "/invoices/query/metadata");
    unauthorizedMetadataResponses = 1;
    _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
    Require(CountRequests(requestCounts, "/auth/token/refresh") == refreshRequestsBefore + 1 &&
            CountRequests(requestCounts, "/invoices/query/metadata") == metadataRequestsBefore + 2,
        "HTTP 401 KSeF nie wykonał dokładnie jednego refresh i jednej ponownej próby.");

    refreshRequestsBefore = CountRequests(requestCounts, "/auth/token/refresh");
    metadataRequestsBefore = CountRequests(requestCounts, "/invoices/query/metadata");
    unauthorizedMetadataResponses = 2;
    try
    {
        _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient KSeF wykonał więcej niż jedną ponowną próbę po 401.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.Unauthorized,
            "Drugi HTTP 401 KSeF nie został zwrócony do harmonogramu.");
    }
    Require(CountRequests(requestCounts, "/auth/token/refresh") == refreshRequestsBefore + 1 &&
            CountRequests(requestCounts, "/invoices/query/metadata") == metadataRequestsBefore + 2,
        "Klient KSeF ponowił żądanie więcej niż jeden raz po 401.");

    fullAuthRequestsBeforeRefreshFailure = CountFullKsefAuthenticationRequests(requestCounts);
    unauthorizedMetadataResponses = 1;
    refreshFailureStatus = HttpStatusCode.ServiceUnavailable;
    try
    {
        _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient KSeF zignorował 503 podczas odnowienia tokena.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.ServiceUnavailable,
            "Odnowienie KSeF utraciło HTTP 503.");
    }
    Require(CountFullKsefAuthenticationRequests(requestCounts) == fullAuthRequestsBeforeRefreshFailure,
        "Błąd 503 refresh tokena uruchomił zbędne pełne logowanie KSeF.");

    badRequestNext = true;
    try
    {
        await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient zignorował odpowiedź HTTP 400.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.BadRequest, "Nie zachowano kodu HTTP 400.");
        Require(exception.HasErrorCode(21183), "Nie odczytano kodu 21183 z Problem Details.");
        Require(exception.Message.Contains("Parametr dateRange.from", StringComparison.Ordinal),
            "Komunikat zgubił właściwe szczegóły błędu KSeF.");
        Require(!exception.Message.EndsWith("Żądanie jest nieprawidłowe.", StringComparison.Ordinal),
            "Komunikat nadal pokazuje wyłącznie ogólny opis Problem Details.");
    }

    rateLimitNext = true;
    try
    {
        await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient zignorował odpowiedź HTTP 429.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.StatusCode == HttpStatusCode.TooManyRequests, "Nie zachowano kodu HTTP 429.");
        Require(exception.RetryAfter is { TotalSeconds: >= 41 and <= 42 }, "Nie odczytano nagłówka Retry-After.");
    }

    missingHwmNext = true;
    try
    {
        _ = await client.QueryReceivedInvoicesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), timeout.Token);
        throw new InvalidOperationException("Klient KSeF zaakceptował metadane bez punktu HWM.");
    }
    catch (KsefApiException exception)
    {
        Require(exception.Message.Contains("niepełną odpowiedź", StringComparison.OrdinalIgnoreCase),
            "Brak HWM nie został zgłoszony jako niepełna odpowiedź KSeF.");
    }

    Require(metadataProtocolReservations == CountRequests(requestCounts, "/invoices/query/metadata"),
        "Nie każde fizyczne żądanie metadanych KSeF, w tym retry po 401, zarezerwowało osobny limit.");

    metadataRequestTimes.Clear();
    expectedAccessToken = "access-token";
    var metadataReservations = 0;
    using var pacingClient = new KsefApiClient(
        settings,
        secret,
        handler,
        metadataRequestInterval: TimeSpan.FromMilliseconds(40),
        metadataRequestReservation: _ =>
        {
            metadataReservations++;
            return Task.CompletedTask;
        });
    using var pacingTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await pacingClient.AuthenticateAsync(pacingTimeout.Token);
    await pacingClient.VerifyInvoiceReadAccessAsync(pacingTimeout.Token);
    await pacingClient.VerifyInvoiceReadAccessAsync(pacingTimeout.Token);
    Require(metadataReservations == 2 && metadataRequestTimes.Count == 2 &&
            metadataRequestTimes[1] - metadataRequestTimes[0] >= TimeSpan.FromMilliseconds(30),
        "Klient KSeF nie rezerwuje lub nie rozkłada kolejnych zapytań o metadane w czasie.");
}

static int CountRequests(IReadOnlyDictionary<string, int> counts, string pathSuffix) =>
    counts.Where(pair => pair.Key.EndsWith(pathSuffix, StringComparison.Ordinal)).Sum(pair => pair.Value);

static int CountFullKsefAuthenticationRequests(IReadOnlyDictionary<string, int> counts) =>
    CountRequests(counts, "/security/public-key-certificates") +
    CountRequests(counts, "/auth/challenge") +
    CountRequests(counts, "/auth/ksef-token") +
    CountRequests(counts, "/auth/AUTH-REF") +
    CountRequests(counts, "/auth/token/redeem");

static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
{
    Content = new StringContent(json, Encoding.UTF8, "application/json")
};

sealed class DelegateHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _handler(request, cancellationToken);
}
