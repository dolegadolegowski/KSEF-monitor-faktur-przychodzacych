using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AutomationProperties = System.Windows.Automation.AutomationProperties;

namespace KsefMonitor;

// Zakładka „Raporty”: szybki przegląd kondycji firmy w ostatnich miesiącach.
// Wybrany miesiąc jest wspólny z listą faktur (strzałki w nagłówku, Alt+←/→),
// a kliknięcie słupka na wykresie przełącza szczegóły bez dodatkowych okien.
[SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Widok raportu jest granicą UI i zamienia każdy błąd na komunikat zamiast zamykać aplikację.")]
internal sealed class ReportsView : UserControl
{
    internal static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    internal static readonly Brush Accent = Freeze(new SolidColorBrush(Color.FromRgb(20, 73, 122)));
    internal static readonly Brush RevenueBrush = Freeze(new SolidColorBrush(Color.FromRgb(46, 138, 87)));
    internal static readonly Brush DoctorCostBrush = Freeze(new SolidColorBrush(Color.FromRgb(214, 137, 16)));
    internal static readonly Brush OtherCostBrush = Freeze(new SolidColorBrush(Color.FromRgb(132, 150, 176)));
    internal static readonly Brush NegativeBrush = Freeze(new SolidColorBrush(Color.FromRgb(192, 57, 43)));
    internal static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(91, 102, 116)));
    internal static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(31, 45, 61)));
    private static readonly Brush CardBorder = Freeze(new SolidColorBrush(Color.FromRgb(225, 229, 235)));
    private static readonly Brush SubtleFill = Freeze(new SolidColorBrush(Color.FromRgb(238, 242, 247)));

    private static readonly IReadOnlyDictionary<string, Brush> CategoryBrushes = new Dictionary<string, Brush>
    {
        [CostCategory.Doctors] = DoctorCostBrush,
        [CostCategory.Medical] = Freeze(new SolidColorBrush(Color.FromRgb(91, 141, 201))),
        [CostCategory.Premises] = Freeze(new SolidColorBrush(Color.FromRgb(140, 109, 179))),
        [CostCategory.Services] = Freeze(new SolidColorBrush(Color.FromRgb(62, 160, 160))),
        [CostCategory.Other] = OtherCostBrush
    };

    private const int CollapsedSupplierCount = 12;

    private readonly AppStore _store;
    private readonly SynchronizationService _ksef;
    private readonly MyDrSynchronizationService _myDr;
    // Raporty mają własny wybór miesiąca, niezależny od listy faktur.
    // null = bieżący miesiąc (także po północy na przełomie miesięcy).
    private DateOnly? _selectedMonth;
    private readonly Button _previousMonth = new() { Content = "←", Width = 28, Height = 28, Cursor = Cursors.Hand, ToolTip = "Poprzedni miesiąc. Alt+strzałka w lewo" };
    private readonly Button _nextMonth = new() { Content = "→", Width = 28, Height = 28, Cursor = Cursors.Hand, ToolTip = "Następny miesiąc. Alt+strzałka w prawo" };
    private readonly ReportSettings _settings;
    private readonly StackPanel _content = new() { Margin = new Thickness(24, 12, 24, 24) };
    private readonly Dictionary<int, Button> _periodButtons = new();
    private readonly MonthlyFinanceChart _chart = new() { Height = 280, Margin = new Thickness(0, 8, 0, 0) };
    private readonly WrapPanel _kpis = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _selectedTitle = new() { FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = TextBrush };
    private readonly TextBlock _periodSummary = new() { FontSize = 12.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Grid _detailGrid = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly Border _categoryCard;
    private readonly StackPanel _categoryContent = new();
    private readonly Border _doctorCard;
    private readonly StackPanel _doctorContent = new();
    private readonly StackPanel _supplierContent = new();
    private readonly StackPanel _notes = new();
    private readonly Button _historyButton = new();
    private readonly Button _exportButton = new();
    private readonly TextBlock _historyStatus = new() { FontSize = 11.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 12, 0), MaxWidth = 380 };
    private BusinessReport? _report;
    private bool _dirty = true;
    private bool _showAllSuppliers;
    private bool _historyRunning;
    private CancellationTokenSource? _historyCancellation;
    // Wynik ostatniego uzupełniania historii zostaje widoczny także po
    // przeliczeniu widoku, aby użytkownik zobaczył sukces albo przyczynę błędu.
    // Tylko w dniu, w którym powstał (aplikacja działa tygodniami w zasobniku);
    // błąd znika też, gdy historia stała się kompletna (np. po synchronizacji).
    private string? _historyResultText;
    private bool _historyResultIsSuccess;
    private DateOnly _historyResultDate;
    private string _ksefGapReason = string.Empty;
    private bool _twoColumns;

    public ReportsView(
        AppStore store,
        SynchronizationService ksef,
        MyDrSynchronizationService myDr)
    {
        _store = store;
        _ksef = ksef;
        _myDr = myDr;
        _settings = store.LoadReportSettings();

        _categoryCard = CreateCard("Struktura kosztów", _categoryContent);
        _doctorCard = CreateCard("Lekarze: przychód z MyDR a faktury kosztowe", _doctorContent);

        _content.Children.Add(BuildToolbar());
        _content.Children.Add(BuildSelectedMonthSection());
        _content.Children.Add(BuildChartCard());
        _detailGrid.ColumnDefinitions.Add(new ColumnDefinition());
        _detailGrid.ColumnDefinitions.Add(new ColumnDefinition());
        _detailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detailGrid.Children.Add(_categoryCard);
        _detailGrid.Children.Add(_doctorCard);
        _content.Children.Add(_detailGrid);
        _content.Children.Add(CreateCard("Dostawcy i kategorie kosztów", _supplierContent, new Thickness(0, 14, 0, 0)));
        _content.Children.Add(CreateCard("Jak liczone są raporty", _notes, new Thickness(0, 14, 0, 0)));
        ApplyDetailLayout(twoColumns: true);

        Content = new ScrollViewer
        {
            Content = _content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };

        _chart.MonthClicked += (_, month) => SelectMonth(new DateOnly(month.Year, month.Month, 1));
        _previousMonth.Click += (_, _) => ChangeMonth(-1);
        _nextMonth.Click += (_, _) => ChangeMonth(1);
        AutomationProperties.SetName(_previousMonth, "Poprzedni miesiąc raportu");
        AutomationProperties.SetName(_nextMonth, "Następny miesiąc raportu");
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _dirty) Rebuild();
        };
        SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 1000;
            if (wide != _twoColumns) ApplyDetailLayout(wide);
        };
    }

    // Zmiana miesiąca w obrębie wybranego okresu (3 lub 6 ostatnich miesięcy,
    // licząc od bieżącego). Używane przez strzałki i Alt+strzałki.
    public void ChangeMonth(int offset)
    {
        var (oldest, current) = GetPeriodWindow();
        var selected = ClampToWindow(_selectedMonth ?? current, oldest, current);
        SelectMonth(selected.AddMonths(offset));
    }

    private void SelectMonth(DateOnly month)
    {
        var (oldest, current) = GetPeriodWindow();
        var clamped = ClampToWindow(month, oldest, current);
        _selectedMonth = clamped == current ? null : clamped;
        Rebuild();
    }

    private (DateOnly Oldest, DateOnly Current) GetPeriodWindow()
    {
        var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 1);
        return (current.AddMonths(-(_settings.PeriodMonths - 1)), current);
    }

    private static DateOnly ClampToWindow(DateOnly month, DateOnly oldest, DateOnly current) =>
        month < oldest ? oldest : month > current ? current : month;

    // Wywoływane przy zmianie faktur, MyDR, miesiąca lub dnia. Gdy zakładka
    // jest niewidoczna, odkładamy przeliczenie do jej otwarcia.
    public void Invalidate()
    {
        _dirty = true;
        if (IsVisible) Dispatcher.BeginInvoke(() =>
        {
            if (_dirty && IsVisible) Rebuild();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private UIElement BuildToolbar()
    {
        var bar = new DockPanel { LastChildFill = false };
        var period = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        period.Children.Add(new TextBlock
        {
            Text = "Okres wykresu:",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = MutedBrush,
            Margin = new Thickness(0, 0, 8, 0)
        });
        foreach (var months in ReportSettings.AllowedPeriods)
        {
            var button = new Button
            {
                Content = $"{months} mies.",
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                Tag = months
            };
            AutomationProperties.SetName(button, $"Pokaż ostatnie {months} miesięcy");
            button.Click += (_, _) =>
            {
                _settings.PeriodMonths = months;
                SaveSettings();
                Rebuild();
            };
            _periodButtons[months] = button;
            period.Children.Add(button);
        }
        DockPanel.SetDock(period, Dock.Left);
        bar.Children.Add(period);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _historyButton.Content = "Uzupełnij historię MyDR";
        _historyButton.Padding = new Thickness(10, 4, 10, 4);
        _historyButton.Margin = new Thickness(0, 0, 6, 0);
        _historyButton.Cursor = Cursors.Hand;
        _historyButton.ToolTip = $"Jednorazowo pobiera z MyDR obrót tylko tych miesięcy z ostatnich {ReportSettings.AllowedPeriods.Max()}, których brakuje w historii, aby wykres był kompletny.";
        _historyButton.Click += async (_, _) => await ToggleHistoryAsync().ConfigureAwait(true);
        actions.Children.Add(_historyStatus);
        actions.Children.Add(_historyButton);
        _exportButton.Content = "Eksport CSV";
        _exportButton.Padding = new Thickness(10, 4, 10, 4);
        _exportButton.Cursor = Cursors.Hand;
        _exportButton.ToolTip = "Zapisz zestawienie miesięczne do pliku CSV (Excel).";
        _exportButton.Click += (_, _) => ExportCsv();
        actions.Children.Add(_exportButton);
        DockPanel.SetDock(actions, Dock.Right);
        bar.Children.Add(actions);
        return bar;
    }

    private UIElement BuildSelectedMonthSection()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        _selectedTitle.VerticalAlignment = VerticalAlignment.Center;
        _selectedTitle.Margin = new Thickness(10, 0, 10, 0);
        title.Children.Add(_previousMonth);
        title.Children.Add(_selectedTitle);
        title.Children.Add(_nextMonth);
        panel.Children.Add(title);
        panel.Children.Add(_kpis);
        panel.Children.Add(_periodSummary);
        return panel;
    }

    private UIElement BuildChartCard()
    {
        var body = new StackPanel();
        var legend = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        legend.Children.Add(LegendItem(RevenueBrush, "Przychód (MyDR)"));
        legend.Children.Add(LegendItem(DoctorCostBrush, "Koszty: lekarze"));
        legend.Children.Add(LegendItem(OtherCostBrush, "Koszty: pozostałe"));
        legend.Children.Add(LegendItem(Accent, "Dochód", line: true));
        legend.Children.Add(new TextBlock
        {
            Text = "Kliknij miesiąc, aby zobaczyć szczegóły.",
            Foreground = MutedBrush,
            FontSize = 11.5,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        body.Children.Add(legend);
        body.Children.Add(_chart);
        return CreateCard("Przychód, koszty i dochód", body, new Thickness(0, 14, 0, 0));
    }

    private void ApplyDetailLayout(bool twoColumns)
    {
        _twoColumns = twoColumns;
        Grid.SetColumn(_categoryCard, 0);
        Grid.SetRow(_categoryCard, 0);
        Grid.SetColumn(_doctorCard, twoColumns ? 1 : 0);
        Grid.SetRow(_doctorCard, twoColumns ? 0 : 1);
        Grid.SetColumnSpan(_categoryCard, twoColumns ? 1 : 2);
        Grid.SetColumnSpan(_doctorCard, twoColumns ? 1 : 2);
        _categoryCard.Margin = new Thickness(0, 0, twoColumns ? 7 : 0, 0);
        _doctorCard.Margin = new Thickness(twoColumns ? 7 : 0, twoColumns ? 0 : 14, 0, 0);
    }

    private void Rebuild()
    {
        _dirty = false;
        try
        {
            var today = MyDrDailySchedule.GetWarsawDate(DateTimeOffset.UtcNow);
            var (oldestMonth, currentMonth) = GetPeriodWindow();
            var selectedMonth = ClampToWindow(_selectedMonth ?? currentMonth, oldestMonth, currentMonth);
            _selectedMonth = selectedMonth == currentMonth ? null : selectedMonth;
            _previousMonth.IsEnabled = selectedMonth > oldestMonth;
            _nextMonth.IsEnabled = selectedMonth < currentMonth;
            var invoices = _ksef.GetInvoicesSnapshot();
            var allMyDr = _myDr.GetAllMonthSummaries();
            var knownDoctors = allMyDr
                .Where(summary => summary.DoctorBreakdownAvailable)
                .SelectMany(summary => summary.DoctorTurnovers)
                .ToList();
            var categories = _settings.SellerCategories;
            // Miesiące sprzed pełnej historii KSeF (albo wszystkie, gdy KSeF nie
            // był jeszcze zsynchronizowany) mają nieznane koszty zamiast zera.
            var ksefCoverage = _ksef.GetCostCoverageFromMonth();
            var costsCompleteFrom = ksefCoverage ?? DateOnly.MaxValue;
            _ksefGapReason = ksefCoverage is not null
                ? "Pobrana historia faktur KSeF jest jeszcze niepełna (trwa jej uzupełnianie albo miesiąc jest poza 12-miesięcznym zakresem)."
                : _ksef.IsConfigured
                    ? "Faktury KSeF nie zostały jeszcze pobrane — poczekaj na pierwszą synchronizację."
                    : "KSeF nie jest skonfigurowany — koszty z faktur nie są dostępne.";

            _report = BusinessReportCalculator.Build(invoices, _myDr.GetMonthSummary, currentMonth,
                _settings.PeriodMonths, categories, today, knownDoctors, costsCompleteFrom);
            var detail = BusinessReportCalculator.Build(invoices, _myDr.GetMonthSummary, selectedMonth, 2,
                categories, today, knownDoctors, costsCompleteFrom);
            var month = detail.Months[^1];
            var previous = detail.Months[0];

            foreach (var (months, button) in _periodButtons)
            {
                var active = months == _settings.PeriodMonths;
                button.Background = active ? Accent : Brushes.White;
                button.Foreground = active ? Brushes.White : TextBrush;
                button.BorderBrush = active ? Accent : CardBorder;
                button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }

            _chart.SetData(_report.Months, selectedMonth);
            RenderSelectedMonth(month, previous);
            RenderPeriodSummary(_report);
            RenderCategories(month);
            RenderDoctors(month);
            RenderSuppliers(month);
            RenderNotes(_report, month);
            UpdateHistoryButton();
        }
        catch (Exception exception)
        {
            _store.Log.Error("Raporty", "Nie udało się przygotować raportu.", exception);
            _selectedTitle.Text = "Nie udało się przygotować raportu. Szczegóły zapisano w dzienniku.";
        }
    }

    private void RenderSelectedMonth(ReportMonth month, ReportMonth previous)
    {
        var name = Polish.TextInfo.ToTitleCase(new DateTime(month.Year, month.Month, 1).ToString("MMMM yyyy", Polish));
        _selectedTitle.Text = month.IsCurrentMonth ? $"{name} (miesiąc w toku)" : name;
        _kpis.Children.Clear();

        _kpis.Children.Add(KpiCard(
            "Przychód (MyDR)",
            month.Revenue is { } revenue ? Money(revenue) : "brak danych",
            month.Revenue is null ? "Brak obrotu MyDR dla tego miesiąca." : Change(month.Revenue, previous.Revenue, "m/m"),
            RevenueBrush,
            ChangeTone(month.Revenue, previous.Revenue, higherIsBetter: true)));
        // Poprzedni miesiąc bez pełnych danych KSeF (np. przycięty z cache)
        // nie może służyć do porównania kosztów ani dochodu.
        decimal? previousCosts = previous.CostsKnown ? previous.Costs : null;
        _kpis.Children.Add(month.CostsKnown
            ? KpiCard(
                "Koszty (faktury KSeF)",
                Money(month.Costs),
                $"{month.InvoiceCount} faktur  •  {Change(month.Costs, previousCosts, "m/m")}",
                OtherCostBrush,
                ChangeTone(month.Costs, previousCosts, higherIsBetter: false))
            : KpiCard("Koszty (faktury KSeF)", "brak danych KSeF", _ksefGapReason, OtherCostBrush, 0));
        var income = month.Income;
        _kpis.Children.Add(KpiCard(
            "Dochód",
            income is { } value ? Money(value) : "—",
            month.Margin is { } margin ? $"marża {Percent(margin)}  •  {Change(income, previous.Income, "m/m")}"
                : income is not null ? Change(income, previous.Income, "m/m")
                : month.Revenue is null ? "Wymaga danych z MyDR."
                : "Wymaga pełnych danych KSeF.",
            income is < 0 ? NegativeBrush : Accent,
            income is null ? 0 : income < 0 ? -1 : ChangeTone(income, previous.Income, higherIsBetter: true),
            valueBrush: income is < 0 ? NegativeBrush : null));
        _kpis.Children.Add(month.CostsKnown
            ? KpiCard(
                "Faktury od lekarzy",
                Money(month.DoctorCosts),
                month.Revenue is > 0 ? $"{Percent(month.DoctorCosts / month.Revenue.Value)} przychodu  •  pozostałe {Money(month.OtherCosts)}"
                    : $"pozostałe koszty {Money(month.OtherCosts)}",
                DoctorCostBrush,
                0)
            : KpiCard("Faktury od lekarzy", "brak danych KSeF", "Udział w przychodzie wymaga pełnych danych KSeF.", DoctorCostBrush, 0));
        _kpis.Children.Add(KpiCard(
            "Wizyty",
            month.Revenue is null ? "—" : month.VisitCount.ToString("N0", Polish),
            month.RevenuePerVisit is { } perVisit ? $"śr. {Money(perVisit)} na wizytę  •  {Change(month.VisitCount, previous.VisitCount, "m/m")}" : "Brak danych MyDR.",
            MutedBrush,
            0));
    }

    private void RenderPeriodSummary(BusinessReport report)
    {
        var count = report.Months.Count;
        var withRevenue = report.MonthsWithRevenue;
        var withCosts = report.MonthsWithCosts;
        var withIncome = report.MonthsWithIncome;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Ostatnie {count} mies.: ");
        // Przychód i koszty mogą obejmować różne miesiące, więc przy
        // niepełnych danych podajemy, z ilu miesięcy pochodzi każda suma.
        text.Append("przychód ").Append(Money(report.TotalRevenue));
        if (withRevenue < count) text.Append(CultureInfo.InvariantCulture, $" ({withRevenue} mies.)");
        if (withCosts > 0)
        {
            text.Append("  •  koszty ").Append(Money(report.TotalCosts));
            if (withCosts < count) text.Append(CultureInfo.InvariantCulture, $" ({withCosts} mies.)");
        }
        else
        {
            text.Append("  •  koszty: brak danych KSeF");
        }
        if (report.TotalIncome is { } income)
        {
            text.Append("  •  dochód ").Append(Money(income));
            text.Append("  •  średnio ").Append(Money(income / withIncome)).Append(" / mies.");
        }
        if (report.DoctorCostShare is { } doctorShare)
            text.Append("  •  faktury lekarzy ").Append(Percent(doctorShare)).Append(" przychodu");
        if (withIncome < count)
            text.Append(CultureInfo.InvariantCulture, $"  •  dochód i udział lekarzy liczone z {withIncome} mies. z danymi MyDR i KSeF");
        _periodSummary.Text = text.ToString();
    }

    private void RenderCategories(ReportMonth month)
    {
        _categoryContent.Children.Clear();
        var rows = month.CostsByCategory
            .Where(pair => pair.Value != 0m)
            .OrderByDescending(pair => pair.Value)
            .ToList();
        if (!month.CostsKnown)
            _categoryContent.Children.Add(Message(
                "Brak pełnych danych KSeF dla tego miesiąca. " + _ksefGapReason +
                (rows.Count > 0 ? " Poniższe kwoty mogą być niepełne." : string.Empty),
                new Thickness(0, 0, 0, rows.Count > 0 ? 8 : 0)));
        if (rows.Count == 0)
        {
            if (month.CostsKnown) _categoryContent.Children.Add(Message("Brak faktur kosztowych w PLN w tym miesiącu."));
            return;
        }

        var max = rows.Max(pair => Math.Abs(pair.Value));
        foreach (var (category, amount) in rows)
        {
            var share = month.Costs != 0m ? amount / month.Costs : 0m;
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = category, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var fraction = max == 0m ? 0d : (double)(Math.Abs(amount) / max);
            var bar = new Grid { Height = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 10, 0) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, fraction), GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1 - fraction), GridUnitType.Star) });
            bar.Children.Add(new Border
            {
                Background = CategoryBrushes.TryGetValue(category, out var brush) ? brush : OtherCostBrush,
                CornerRadius = new CornerRadius(3)
            });
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);
            var value = new TextBlock
            {
                Text = $"{Money(amount)}  ({Percent(share)})",
                Foreground = TextBrush,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            _categoryContent.Children.Add(row);
        }

        _categoryContent.Children.Add(Message(
            $"Razem {Money(month.Costs)} brutto  •  netto {Money(month.CostsNet)}  •  VAT {Money(month.CostsVat)}" +
            (month.CorrectionCount > 0 ? $"  •  korekty: {month.CorrectionCount}" : string.Empty),
            new Thickness(0, 8, 0, 0)));
    }

    private void RenderDoctors(ReportMonth month)
    {
        _doctorContent.Children.Clear();
        var doctors = month.Doctors.Where(d => d.Revenue != 0m || d.InvoiceCost != 0m).ToList();
        if (doctors.Count == 0)
        {
            _doctorContent.Children.Add(Message(month.Revenue is null
                ? "Brak danych MyDR dla tego miesiąca. Użyj „Uzupełnij historię MyDR” albo poczekaj na codzienną synchronizację."
                : month.CostsKnown
                    ? "Brak obrotu lekarzy i faktur od lekarzy w tym miesiącu."
                    : "Brak obrotu lekarzy w tym miesiącu. Brak pełnych danych KSeF o fakturach lekarzy."));
            return;
        }

        var table = CreateTable(["Lekarz", "Przychód", "Wizyty", "Faktury", "Wynik", "Koszt/przychód"], [1.6, 1, 0.6, 1, 1, 0.9]);
        var row = 1;
        foreach (var doctor in doctors)
        {
            AddRow(table, row++,
                Cell(doctor.Name, tooltip: doctor.PersonnelId is null ? "Faktura lekarza bez dopasowania do osoby z MyDR. Sprawdź nazwę lub kategorię dostawcy." : null,
                    foreground: doctor.PersonnelId is null ? MutedBrush : null),
                Cell(!doctor.RevenueKnown ? "brak danych" : doctor.Revenue == 0m ? "—" : Money(doctor.Revenue), right: true,
                    foreground: doctor.RevenueKnown ? null : MutedBrush),
                Cell(!doctor.RevenueKnown || doctor.VisitCount == 0 ? "—" : doctor.VisitCount.ToString("N0", Polish), right: true),
                Cell(!doctor.CostKnown ? "brak danych" : doctor.InvoiceCost == 0m ? "—" : Money(doctor.InvoiceCost), right: true,
                    foreground: doctor.CostKnown ? null : MutedBrush),
                // Nieznany obrót albo koszt to „brak danych”, nie strata na czerwono.
                doctor.Result is { } result
                    ? Cell(Money(result), right: true, bold: true, foreground: result < 0 ? NegativeBrush : null)
                    : Cell("brak danych", right: true, foreground: MutedBrush),
                Cell(doctor.CostShare is { } share ? Percent(share) : "—", right: true));
        }
        _doctorContent.Children.Add(table);
        if (month.Doctors.Any(doctor => doctor.PersonnelId is not null && !doctor.RevenueKnown))
            _doctorContent.Children.Add(Message(
                "Brak podziału obrotu MyDR na lekarzy w tym miesiącu – pokazano tylko faktury.",
                new Thickness(0, 8, 0, 0)));
        if (!month.CostsKnown)
            _doctorContent.Children.Add(Message(
                "Brak pełnych danych KSeF dla tego miesiąca – wynik lekarzy nie jest liczony.",
                new Thickness(0, 8, 0, 0)));
        _doctorContent.Children.Add(Message(
            "Wynik = obrót lekarza w MyDR − faktury wystawione przez lekarza. Faktury są przypisywane po imieniu i nazwisku w nazwie sprzedawcy; " +
            "kategorię dostawcy możesz zmienić poniżej.",
            new Thickness(0, 8, 0, 0)));
    }

    private void RenderSuppliers(ReportMonth month)
    {
        _supplierContent.Children.Clear();
        if (!month.CostsKnown)
            _supplierContent.Children.Add(Message(
                "Brak pełnych danych KSeF dla tego miesiąca. " + _ksefGapReason +
                (month.Suppliers.Count > 0 ? " Lista dostawców może być niepełna." : string.Empty),
                new Thickness(0, 0, 0, month.Suppliers.Count > 0 ? 8 : 0)));
        if (month.Suppliers.Count == 0)
        {
            if (month.CostsKnown) _supplierContent.Children.Add(Message("Brak faktur kosztowych w PLN w tym miesiącu."));
            return;
        }

        var visible = _showAllSuppliers ? month.Suppliers : month.Suppliers.Take(CollapsedSupplierCount).ToList();
        var table = CreateTable(["Dostawca", "NIP", "Kategoria", "Faktury", "Brutto", "Udział"], [2.2, 0.9, 1.5, 0.6, 1, 0.6]);
        var row = 1;
        foreach (var supplier in visible)
        {
            var categoryPicker = new ComboBox
            {
                ItemsSource = CostCategory.All,
                SelectedItem = supplier.Category,
                MinWidth = 150,
                Margin = new Thickness(0, 1, 4, 1),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = supplier.IsManualCategory
                    ? "Kategoria ustawiona ręcznie. Wybierz „↺”, aby przywrócić rozpoznawanie automatyczne."
                    : supplier.MatchedDoctor is { } doctor
                        ? $"Rozpoznano automatycznie: lekarz {doctor} (MyDR)."
                        : "Kategoria rozpoznana automatycznie. Zmiana dotyczy wszystkich faktur tego dostawcy."
            };
            AutomationProperties.SetName(categoryPicker, $"Kategoria kosztów dostawcy {supplier.Name}");
            var key = supplier.Key;
            categoryPicker.SelectionChanged += (_, _) =>
            {
                if (categoryPicker.SelectedItem is not string category) return;
                _settings.SellerCategories[key] = category;
                SaveSettings();
                Invalidate();
            };
            var categoryCell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            categoryCell.Children.Add(categoryPicker);
            if (supplier.IsManualCategory)
            {
                var reset = new Button
                {
                    Content = "↺",
                    ToolTip = "Przywróć kategorię rozpoznawaną automatycznie",
                    Padding = new Thickness(6, 0, 6, 0),
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(reset, $"Przywróć automatyczną kategorię dla {supplier.Name}");
                reset.Click += (_, _) =>
                {
                    _settings.SellerCategories.Remove(key);
                    SaveSettings();
                    Invalidate();
                };
                categoryCell.Children.Add(reset);
            }
            else
            {
                categoryCell.Children.Add(new TextBlock { Text = "auto", FontSize = 10.5, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center });
            }

            AddRow(table, row++,
                Cell(supplier.Name),
                Cell(string.IsNullOrWhiteSpace(supplier.Nip) ? "—" : supplier.Nip, foreground: MutedBrush),
                categoryCell,
                Cell(supplier.InvoiceCount.ToString("N0", Polish), right: true),
                Cell(Money(supplier.GrossAmount), right: true, bold: true),
                Cell(month.Costs != 0m ? Percent(supplier.GrossAmount / month.Costs) : "—", right: true));
        }
        _supplierContent.Children.Add(table);

        if (month.Suppliers.Count > CollapsedSupplierCount)
        {
            var toggle = new Button
            {
                Content = _showAllSuppliers ? "Pokaż mniej" : $"Pokaż wszystkich ({month.Suppliers.Count})",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(0, 8, 0, 0),
                Cursor = Cursors.Hand
            };
            toggle.Click += (_, _) =>
            {
                _showAllSuppliers = !_showAllSuppliers;
                RenderSuppliers(month);
            };
            _supplierContent.Children.Add(toggle);
        }
    }

    private void RenderNotes(BusinessReport report, ReportMonth month)
    {
        _notes.Children.Clear();
        _notes.Children.Add(Message(
            "Przychód: obrót wizyt prywatnych z MyDR według daty wizyty (kwoty brutto usług). " +
            "Koszty: faktury otrzymane w KSeF w PLN według daty wystawienia (brutto, korekty pomniejszają koszty). " +
            "Dochód = przychód − koszty z KSeF; nie obejmuje kosztów spoza KSeF, np. wynagrodzeń, ZUS, podatków czy przychodów spoza MyDR."));
        var foreign = report.Months.Sum(item => item.ForeignCurrencyInvoiceCount);
        if (foreign > 0)
            _notes.Children.Add(Message($"Pominięto faktury w walutach obcych: {foreign}. Są widoczne na liście faktur.", new Thickness(0, 6, 0, 0)));
        var missing = report.Months.Where(item => item.Revenue is null).Select(item => MonthShort(item.FirstDay)).ToList();
        if (missing.Count > 0)
            _notes.Children.Add(Message(
                $"Brak danych MyDR dla: {string.Join(", ", missing)}. Codzienna synchronizacja przelicza bieżący i poprzedni miesiąc, " +
                $"a starsze zachowuje w archiwum. Brakującą historię (do {ReportSettings.AllowedPeriods.Max()} miesięcy wstecz) pobierzesz przyciskiem „Uzupełnij historię MyDR”.",
                new Thickness(0, 6, 0, 0)));
        var missingKsef = report.Months.Where(item => !item.CostsKnown).Select(item => MonthShort(item.FirstDay)).ToList();
        if (missingKsef.Count > 0)
            _notes.Children.Add(Message(
                $"Brak danych KSeF dla: {string.Join(", ", missingKsef)}. {_ksefGapReason} " +
                "Koszty, dochód i marża tych miesięcy nie są liczone ani wliczane do sum okresu.",
                new Thickness(0, 6, 0, 0)));
        if (month.IsCurrentMonth)
            _notes.Children.Add(Message("Bieżący miesiąc jest w toku — kwoty będą rosły wraz z kolejnymi wizytami i fakturami.", new Thickness(0, 6, 0, 0)));
    }

    private void UpdateHistoryButton()
    {
        var status = _myDr.GetStatusSnapshot();
        _historyButton.Visibility = status.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        if (_historyRunning)
        {
            _historyButton.Content = "Przerwij pobieranie";
            _historyButton.IsEnabled = true;
            return;
        }
        _historyButton.Content = "Uzupełnij historię MyDR";
        if (_historyResultText is not null && _historyResultDate != DateOnly.FromDateTime(DateTime.Now))
            _historyResultText = null;
        if (status.IsConfigured && _myDr.GetMissingHistoryMonths().Count == 0)
        {
            // Wszystkie miesiące okna raportów są w archiwum: przycisk nic by nie
            // zrobił, więc go chowamy i mówimy dlaczego. Dawny błąd lub prośba
            // o ponowienie przy ukrytym przycisku tylko by myliły.
            if (!_historyResultIsSuccess) _historyResultText = null;
            _historyButton.Visibility = Visibility.Collapsed;
            _historyStatus.Text = _historyResultText ??
                $"Historia MyDR z ostatnich {ReportSettings.AllowedPeriods.Max()} miesięcy jest kompletna — uzupełnianie nie jest potrzebne.";
            return;
        }
        _historyButton.IsEnabled = status.IsConfigured && !status.IsSynchronizing;
        _historyStatus.Text = status.IsSynchronizing ? "Trwa synchronizacja MyDR…" : _historyResultText ?? string.Empty;
    }

    private async Task ToggleHistoryAsync()
    {
        if (_historyRunning)
        {
            _historyCancellation?.Cancel();
            await _myDr.CancelCurrentSynchronizationAsync().ConfigureAwait(true);
            return;
        }

        var owner = Window.GetWindow(this) ?? Application.Current.MainWindow;
        MyDrRequestEstimate estimate;
        try
        {
            estimate = _myDr.EstimateHistoryFill();
        }
        catch (Exception exception)
        {
            _store.Log.Warning("Raporty", "Nie udało się oszacować kosztu uzupełnienia historii MyDR.", exception);
            SetHistoryResult("Nie udało się przygotować uzupełniania historii. Spróbuj ponownie.", success: false);
            UpdateHistoryButton();
            return;
        }
        if (!estimate.IsNeeded)
        {
            SetHistoryResult(null, success: false);
            UpdateHistoryButton();
            return;
        }

        var monthsText = string.Join(", ", estimate.Months.Select(MonthShort));
        var usageLine = estimate.UsageLine;
        if (!estimate.WithinManualLimit)
        {
            MessageBox.Show(
                owner,
                $"Brakujące miesiące: {monthsText}.\n\n" +
                estimate.RefusalMessage + "\n\n" + usageLine,
                "Uzupełnianie historii MyDR",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // Szacunek: ok. 1 zapytanie na każdą wykonaną wizytę brakujących
        // miesięcy (średnia z archiwum) + strony listy + ewentualne logowanie.
        var answer = MessageBox.Show(
            owner,
            $"Aplikacja pobierze z MyDR tylko brakujące lub niepełne miesiące: {monthsText}. Miesiące kompletne w historii nie są pobierane ponownie " +
            "(niepełny to miesiąc policzony ostatni raz przed swoim końcem, np. gdy aplikacja nie działała przez cały kolejny miesiąc).\n\n" +
            $"Szacowany koszt: ok. {estimate.EstimatedRequests} zapytań — ok. 1 zapytanie na każdą wykonaną wizytę brakujących miesięcy plus strony listy wizyt.\n" +
            $"{usageLine}\n" +
            $"Bezpłatny pakiet MyDR to mniej niż {MyDrRequestBudget.MonthlyQuota} zapytań miesięcznie, a pobieranie może potrwać kilkanaście–kilkadziesiąt minut. " +
            "Wystarczy zrobić to raz — później aplikacja sama zachowuje kolejne miesiące.\n\nKontynuować?",
            "Uzupełnianie historii MyDR",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        _historyRunning = true;
        SetHistoryResult(null, success: false);
        _historyCancellation = new CancellationTokenSource(TimeSpan.FromHours(4));
        _historyStatus.Text = "Pobieranie historii MyDR… postęp widać na dolnym pasku. Możesz dalej korzystać z aplikacji.";
        UpdateHistoryButton();
        try
        {
            var filledMonths = await _myDr.RefreshHistoryAsync(_historyCancellation.Token, ConfirmHigherHistoryCost).ConfigureAwait(true);
            if (filledMonths > 0)
                SetHistoryResult($"Historia MyDR uzupełniona ({DateTime.Now:HH:mm}).", success: true);
            else if (_myDr.GetMissingHistoryMonths().Count == 0)
                SetHistoryResult("Historia MyDR jest już kompletna — nie wysłano żadnego zapytania.", success: true);
            else
                SetHistoryResult("Nie uzupełniono historii MyDR (operację przerwano). Spróbuj ponownie.", success: false);
        }
        catch (OperationCanceledException)
        {
            SetHistoryResult("Przerwano pobieranie historii. Już przeliczone wizyty zostaną wykorzystane przy kolejnej próbie dzisiaj.", success: false);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("już trwa", StringComparison.Ordinal))
        {
            SetHistoryResult("Trwa inna synchronizacja MyDR. Spróbuj ponownie za chwilę.", success: false);
        }
        catch (Exception exception)
        {
            _store.Log.Warning("Raporty", "Nie udało się uzupełnić historii MyDR.", exception);
            SetHistoryResult(UserFacingErrors.ForMyDrSynchronization(exception), success: false);
        }
        finally
        {
            _historyRunning = false;
            _historyCancellation.Dispose();
            _historyCancellation = null;
            UpdateHistoryButton();
            Invalidate();
        }
    }

    private void SetHistoryResult(string? text, bool success)
    {
        _historyResultText = text;
        _historyResultIsSuccess = text is not null && success;
        _historyResultDate = DateOnly.FromDateTime(DateTime.Now);
    }

    // Wywoływane z wątku synchronizacji, gdy po liście wizyt koszt wyraźnie
    // przekracza potwierdzony szacunek (średnia z archiwum bywa zaniżona).
    private bool ConfirmHigherHistoryCost(int estimatedRequests, int exactRequests)
    {
        try
        {
            return Dispatcher.Invoke(() =>
            {
                var owner = Window.GetWindow(this) ?? Application.Current.MainWindow;
                return MessageBox.Show(
                    owner,
                    MyDrRequestBudget.HigherCostQuestion(estimatedRequests, exactRequests, _myDr.GetRequestUsage()),
                    "Uzupełnianie historii MyDR",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
        {
            // Aplikacja się zamyka: bez zgody nie kontynuujemy.
            return false;
        }
    }

    private void ExportCsv()
    {
        if (_report is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Zapisz raport miesięczny",
            Filter = "Plik CSV (*.csv)|*.csv",
            FileName = $"KSeF-Monitor-raport-{DateTime.Now:yyyy-MM-dd}.csv",
            AddExtension = true,
            OverwritePrompt = true
        };
        var owner = Window.GetWindow(this) ?? Application.Current.MainWindow;
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            // BOM pozwala Excelowi poprawnie odczytać polskie znaki.
            File.WriteAllText(dialog.FileName, BusinessReportCalculator.ToCsv(_report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception exception)
        {
            _store.Log.Warning("Raporty", "Nie zapisano pliku CSV.", exception);
            MessageBox.Show(owner, "Nie udało się zapisać pliku. Sprawdź, czy plik nie jest otwarty w innym programie.",
                "Eksport CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveSettings()
    {
        try
        {
            _store.SaveReportSettings(_settings);
        }
        catch (Exception exception)
        {
            _store.Log.Warning("Raporty", "Nie zapisano ustawień raportów.", exception);
        }
    }

    private static Border KpiCard(string title, string value, string detail, Brush accent, int tone, Brush? valueBrush = null)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 11.5, Foreground = MutedBrush });
        panel.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = valueBrush ?? TextBrush,
            Margin = new Thickness(0, 2, 0, 2)
        });
        panel.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = tone > 0 ? RevenueBrush : tone < 0 ? NegativeBrush : MutedBrush
        });
        // Pasek w kolorze serii po lewej ułatwia skojarzenie karty z wykresem.
        var layout = new DockPanel();
        var stripe = new Border { Width = 4, Background = accent, CornerRadius = new CornerRadius(5, 0, 0, 5) };
        DockPanel.SetDock(stripe, Dock.Left);
        layout.Children.Add(stripe);
        layout.Children.Add(new Border { Padding = new Thickness(11, 9, 12, 10), Child = panel });
        return new Border
        {
            Background = Brushes.White,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 8, 10, 0),
            Width = 214,
            Child = layout
        };
    }

    private static Border CreateCard(string title, UIElement body, Thickness? margin = null)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(body);
        return new Border
        {
            Background = Brushes.White,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 14),
            Margin = margin ?? new Thickness(0),
            Child = panel
        };
    }

    private static UIElement LegendItem(Brush brush, string text, bool line = false)
    {
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
        item.Children.Add(new Border
        {
            Width = line ? 16 : 11,
            Height = line ? 3 : 11,
            Background = brush,
            CornerRadius = new CornerRadius(line ? 1 : 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        });
        item.Children.Add(new TextBlock { Text = text, FontSize = 11.5, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
        return item;
    }

    private static Grid CreateTable(IReadOnlyList<string> headers, IReadOnlyList<double> widths)
    {
        var table = new Grid();
        for (var index = 0; index < headers.Count; index++)
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[index], GridUnitType.Star) });
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var index = 0; index < headers.Count; index++)
        {
            var header = new TextBlock
            {
                Text = headers[index],
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = MutedBrush,
                TextAlignment = index == 0 ? TextAlignment.Left : TextAlignment.Right,
                Margin = new Thickness(index == 0 ? 0 : 8, 0, 0, 6),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (headers[index] == "Kategoria") header.TextAlignment = TextAlignment.Left;
            Grid.SetColumn(header, index);
            table.Children.Add(header);
        }
        return table;
    }

    private static void AddRow(Grid table, int row, params UIElement[] cells)
    {
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var stripe = new Border
        {
            Background = row % 2 == 0 ? SubtleFill : Brushes.Transparent,
            CornerRadius = new CornerRadius(3)
        };
        Grid.SetRow(stripe, row);
        Grid.SetColumnSpan(stripe, table.ColumnDefinitions.Count);
        table.Children.Add(stripe);
        for (var index = 0; index < cells.Length; index++)
        {
            if (cells[index] is FrameworkElement element && index > 0 && element.Margin == default)
                element.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetRow(cells[index], row);
            Grid.SetColumn(cells[index], index);
            table.Children.Add(cells[index]);
        }
    }

    private static TextBlock Cell(string text, bool right = false, bool bold = false, Brush? foreground = null, string? tooltip = null) => new()
    {
        Text = text,
        TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = foreground ?? TextBrush,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        Padding = new Thickness(0, 5, 0, 5),
        ToolTip = tooltip ?? (text.Length > 28 ? text : null)
    };

    private static TextBlock Message(string text, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = MutedBrush,
        TextWrapping = TextWrapping.Wrap,
        Margin = margin ?? new Thickness(0)
    };

    internal static string Money(decimal value) => $"{value.ToString("N0", Polish)} zł";

    internal static string MoneyExact(decimal value) => $"{value.ToString("N2", Polish)} zł";

    internal static string Percent(decimal value) => (value * 100m).ToString("0.#", Polish) + "%";

    internal static string MonthShort(DateOnly month) =>
        Polish.TextInfo.ToTitleCase(new DateTime(month.Year, month.Month, 1).ToString("MMM yy", Polish)).Replace(".", string.Empty, StringComparison.Ordinal);

    private static string Change(decimal? current, decimal? previous, string suffix)
    {
        if (current is not { } now || previous is not { } before) return $"brak porównania {suffix}";
        if (before == 0m) return now == 0m ? $"bez zmian {suffix}" : $"brak porównania {suffix}";
        var change = (now - before) / Math.Abs(before);
        return $"{(change >= 0 ? "▲" : "▼")} {Percent(Math.Abs(change))} {suffix}";
    }

    private static string Change(int current, int previous, string suffix) => Change((decimal)current, previous == 0 ? null : previous, suffix);

    private static int ChangeTone(decimal? current, decimal? previous, bool higherIsBetter)
    {
        if (current is not { } now || previous is not { } before || before == 0m || now == before) return 0;
        var up = now > before;
        return up == higherIsBetter ? 1 : -1;
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}

// Wykres słupkowy rysowany bezpośrednio (bez zewnętrznych bibliotek):
// przychód, koszty ułożone w stos (lekarze + pozostałe) oraz linia dochodu.
internal sealed class MonthlyFinanceChart : FrameworkElement
{
    private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(230, 234, 240));
    private static readonly Brush SelectedBrush = new SolidColorBrush(Color.FromRgb(228, 238, 250));
    private static readonly Brush HoverBrush = new SolidColorBrush(Color.FromRgb(242, 246, 251));
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private IReadOnlyList<ReportMonth> _months = [];
    private DateOnly _selected;
    private int _hover = -1;
    private Rect _plot;
    private readonly ToolTip _toolTip = new() { Placement = PlacementMode.Mouse };

    public MonthlyFinanceChart()
    {
        Cursor = Cursors.Hand;
        Focusable = true;
        ToolTip = _toolTip;
        ToolTipService.SetInitialShowDelay(this, 150);
        ToolTipService.SetShowDuration(this, 60000);
        AutomationProperties.SetName(this, "Wykres miesięczny: przychód, koszty i dochód. Strzałki zmieniają miesiąc.");
        _toolTip.Opened += (_, _) => UpdateToolTip();
    }

    public event EventHandler<DateOnly>? MonthClicked;

    public void SetData(IReadOnlyList<ReportMonth> months, DateOnly selected)
    {
        _months = months;
        _selected = selected;
        UpdateToolTip();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (_months.Count == 0 || ActualWidth < 80 || ActualHeight < 80) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        _plot = new Rect(68, 12, Math.Max(10, ActualWidth - 68 - 10), Math.Max(10, ActualHeight - 12 - 34));
        // Niepełne koszty (brak danych KSeF) nie mogą wpływać na skalę osi.
        var values = _months.SelectMany(month => month.CostsKnown
            ? new[] { month.Revenue ?? 0m, month.Costs, month.Income ?? 0m, month.DoctorCosts, month.OtherCosts }
            : new[] { month.Revenue ?? 0m }).ToList();
        var (min, max, step) = NiceScale((double)values.Min(), (double)values.Max());
        double Y(decimal value) => _plot.Bottom - ((double)value - min) / (max - min) * _plot.Height;

        for (var tick = min; tick <= max + step / 2; tick += step)
        {
            var y = Math.Round(_plot.Bottom - (tick - min) / (max - min) * _plot.Height) + 0.5;
            var isZero = Math.Abs(tick) < step / 1000;
            dc.DrawLine(new Pen(isZero ? ReportsView.MutedBrush : GridBrush, isZero ? 1 : 1), new Point(_plot.Left, y), new Point(_plot.Right, y));
            var label = Text(FormatAxis(tick), 11, ReportsView.MutedBrush, dpi);
            dc.DrawText(label, new Point(_plot.Left - 8 - label.Width, y - label.Height / 2));
        }

        var columnWidth = _plot.Width / _months.Count;
        var barWidth = Math.Clamp(columnWidth * 0.26, 5, 34);
        var incomePoints = new List<(Point Point, bool Negative)?>();
        for (var index = 0; index < _months.Count; index++)
        {
            var month = _months[index];
            var x0 = _plot.Left + index * columnWidth;
            var center = x0 + columnWidth / 2;
            if (month.FirstDay == _selected)
                dc.DrawRoundedRectangle(SelectedBrush, null, new Rect(x0 + 2, _plot.Top, Math.Max(0, columnWidth - 4), _plot.Height), 4, 4);
            else if (index == _hover)
                dc.DrawRoundedRectangle(HoverBrush, null, new Rect(x0 + 2, _plot.Top, Math.Max(0, columnWidth - 4), _plot.Height), 4, 4);

            var zero = Y(0m);
            var revenueLeft = center - barWidth - 1.5;
            var costLeft = center + 1.5;
            void DrawMissing(double middle)
            {
                var missing = Text("brak", 10, ReportsView.MutedBrush, dpi);
                dc.DrawText(missing, new Point(middle - missing.Width / 2, zero - missing.Height - 2));
            }
            if (month.Revenue is { } revenue)
                DrawBar(dc, ReportsView.RevenueBrush, revenueLeft, barWidth, zero, Y(revenue));
            else if (month.CostsKnown)
                DrawMissing(revenueLeft + barWidth / 2);

            if (!month.CostsKnown)
            {
                // Brak obu źródeł: jeden napis, aby dwa nie nachodziły na siebie.
                DrawMissing(month.Revenue is null ? center : costLeft + barWidth / 2);
            }
            else if (month.DoctorCosts >= 0 && month.OtherCosts >= 0)
            {
                DrawBar(dc, ReportsView.DoctorCostBrush, costLeft, barWidth, zero, Y(month.DoctorCosts));
                DrawBar(dc, ReportsView.OtherCostBrush, costLeft, barWidth, Y(month.DoctorCosts), Y(month.DoctorCosts + month.OtherCosts));
            }
            else
            {
                DrawBar(dc, ReportsView.OtherCostBrush, costLeft, barWidth, zero, Y(month.Costs));
            }

            incomePoints.Add(month.Income is { } income ? (new Point(center, Y(income)), income < 0) : null);

            var name = Text(ReportsView.MonthShort(month.FirstDay) + (month.IsCurrentMonth ? "*" : string.Empty), 11,
                month.FirstDay == _selected ? ReportsView.TextBrush : ReportsView.MutedBrush, dpi, month.FirstDay == _selected);
            dc.DrawText(name, new Point(center - name.Width / 2, _plot.Bottom + 8));
        }

        var linePen = new Pen(ReportsView.Accent, 2) { LineJoin = PenLineJoin.Round };
        for (var index = 1; index < incomePoints.Count; index++)
            if (incomePoints[index - 1] is { } from && incomePoints[index] is { } to)
                dc.DrawLine(linePen, from.Point, to.Point);
        foreach (var point in incomePoints)
            if (point is { } value)
                dc.DrawEllipse(Brushes.White, new Pen(value.Negative ? ReportsView.NegativeBrush : ReportsView.Accent, 2), value.Point, 4, 4);
    }

    private static void DrawBar(DrawingContext dc, Brush brush, double left, double width, double y1, double y2)
    {
        var top = Math.Min(y1, y2);
        var height = Math.Abs(y2 - y1);
        if (height < 0.5) return;
        dc.DrawRoundedRectangle(brush, null, new Rect(left, top, width, height), 2, 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = IndexAt(e.GetPosition(this));
        if (index == _hover) return;
        _hover = index;
        UpdateToolTip();
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Focus();
        var index = IndexAt(e.GetPosition(this));
        if (index >= 0) MonthClicked?.Invoke(this, _months[index].FirstDay);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Left or Key.Right) || _months.Count == 0) return;
        var current = _months.ToList().FindIndex(month => month.FirstDay == _selected);
        var next = Math.Clamp((current < 0 ? _months.Count - 1 : current) + (e.Key == Key.Left ? -1 : 1), 0, _months.Count - 1);
        MonthClicked?.Invoke(this, _months[next].FirstDay);
        e.Handled = true;
    }

    private int IndexAt(Point point)
    {
        if (_months.Count == 0 || _plot.Width <= 0 || point.X < _plot.Left || point.X > _plot.Right) return -1;
        return Math.Clamp((int)((point.X - _plot.Left) / (_plot.Width / _months.Count)), 0, _months.Count - 1);
    }

    private void UpdateToolTip()
    {
        var month = _hover >= 0 && _hover < _months.Count ? _months[_hover]
            : _months.FirstOrDefault(item => item.FirstDay == _selected);
        if (month is null)
        {
            _toolTip.Content = null;
            return;
        }
        var title = ReportsView.Polish.TextInfo.ToTitleCase(month.FirstDay.ToDateTime(TimeOnly.MinValue).ToString("MMMM yyyy", ReportsView.Polish));
        var lines = new List<string>
        {
            title + (month.IsCurrentMonth ? " (w toku)" : string.Empty),
            "Przychód MyDR: " + (month.Revenue is { } revenue ? ReportsView.MoneyExact(revenue) : "brak danych"),
            month.CostsKnown
                ? $"Koszty: {ReportsView.MoneyExact(month.Costs)} (lekarze {ReportsView.MoneyExact(month.DoctorCosts)}, pozostałe {ReportsView.MoneyExact(month.OtherCosts)})"
                : "Koszty: brak danych KSeF",
            "Dochód: " + (month.Income is { } income ? ReportsView.MoneyExact(income) : "—") +
            (month.Margin is { } margin ? $"  •  marża {ReportsView.Percent(margin)}" : string.Empty),
            $"Faktury: {(month.CostsKnown ? month.InvoiceCount.ToString(ReportsView.Polish) : "—")}  •  wizyty: {(month.Revenue is null ? "—" : month.VisitCount.ToString(ReportsView.Polish))}"
        };
        _toolTip.Content = string.Join(Environment.NewLine, lines);
    }

    private FormattedText Text(string text, double size, Brush brush, double dpi, bool bold = false) =>
        new(text, ReportsView.Polish, FlowDirection.LeftToRight, bold ? BoldFace : LabelFace, size, brush, dpi);

    internal static (double Min, double Max, double Step) NiceScale(double min, double max)
    {
        min = Math.Min(0, min);
        max = Math.Max(0, max);
        // Minimalny zakres 100 zł daje krok co najmniej 20 zł, więc etykiety
        // osi bez miejsc po przecinku nie powtarzają się przy braku danych.
        if (max - min < 100) max = min + 100;
        var rawStep = (max - min) / 5;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var normalized = rawStep / magnitude;
        var step = (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10) * magnitude;
        return (Math.Floor(min / step) * step, Math.Ceiling(max / step) * step, step);
    }

    private static string FormatAxis(double value)
    {
        var absolute = Math.Abs(value);
        if (absolute >= 1_000_000) return (value / 1_000_000).ToString("0.#", ReportsView.Polish) + " mln";
        if (absolute >= 1_000) return (value / 1_000).ToString("0.#", ReportsView.Polish) + " tys.";
        return value.ToString("0", ReportsView.Polish);
    }
}
