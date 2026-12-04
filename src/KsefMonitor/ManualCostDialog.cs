using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AutomationProperties = System.Windows.Automation.AutomationProperties;

namespace KsefMonitor;

internal enum RecurringDeleteChoice
{
    Cancel,
    EndFromMonth,
    DeleteAll
}

// Okno dodawania i edycji kosztu własnego (spoza KSeF). Wynik w Result;
// zapis i przeliczenie raportu wykonuje ReportsView.
internal sealed class ManualCostDialog : Window
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private readonly ManualCost? _existing;
    private readonly TextBox _name = new() { MaxLength = ManualCosts.MaxNameLength, Padding = new Thickness(4, 3, 4, 3) };
    private readonly ComboBox _kind = new() { ItemsSource = ManualCostKind.All };
    private readonly TextBox _amount = new() { Padding = new Thickness(4, 3, 4, 3) };
    private readonly ComboBox _startMonth = MonthPicker();
    private readonly ComboBox _startYear = new() { MinWidth = 80 };
    private readonly CheckBox _recurring = new() { Content = "_Powtarzaj co miesiąc", Margin = new Thickness(0, 4, 0, 0) };
    private readonly CheckBox _hasEnd = new() { Content = "_Do miesiąca (włącznie):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _endMonth = MonthPicker();
    private readonly ComboBox _endYear = new() { MinWidth = 80 };
    private readonly TextBlock _error = new()
    {
        Foreground = ReportsView.NegativeBrush,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 10, 0, 0),
        Visibility = Visibility.Collapsed
    };

    public ManualCostDialog(ManualCost? existing, DateOnly defaultMonth)
    {
        _existing = existing;
        Title = existing is null ? "Dodaj koszt własny" : "Edytuj koszt własny";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = TrayIconFactory.CreateImageSource();

        var start = existing?.StartMonth ?? ManualCosts.FirstDay(defaultMonth);
        var end = existing?.EndMonth;
        var years = new[] { defaultMonth.Year, start.Year, end?.Year ?? start.Year };
        var yearItems = Enumerable.Range(years.Min() - 3, years.Max() - years.Min() + 7).ToList();
        _startYear.ItemsSource = yearItems;
        _endYear.ItemsSource = yearItems;

        _name.Text = existing?.Name ?? string.Empty;
        _kind.SelectedItem = existing is null ? ManualCostKind.Social : ManualCostKind.Normalize(existing.Kind);
        _amount.Text = existing is null ? string.Empty : existing.Amount.ToString("N2", Polish);
        _startMonth.SelectedIndex = start.Month - 1;
        _startYear.SelectedItem = start.Year;
        _recurring.IsChecked = existing?.Recurring ?? false;
        _hasEnd.IsChecked = end is not null;
        var endDefault = end ?? start;
        _endMonth.SelectedIndex = endDefault.Month - 1;
        _endYear.SelectedItem = endDefault.Year;

        _recurring.Checked += (_, _) => UpdateEndState();
        _recurring.Unchecked += (_, _) => UpdateEndState();
        _hasEnd.Checked += (_, _) => UpdateEndState();
        _hasEnd.Unchecked += (_, _) => UpdateEndState();
        UpdateEndState();

        AutomationProperties.SetName(_startMonth, "Miesiąc kosztu");
        AutomationProperties.SetName(_startYear, "Rok kosztu");
        AutomationProperties.SetName(_endMonth, "Ostatni miesiąc kosztu powtarzanego");
        AutomationProperties.SetName(_endYear, "Rok ostatniego miesiąca kosztu powtarzanego");

        Content = BuildContent();
        Loaded += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    public ManualCost? Result { get; private set; }

    private UIElement BuildContent()
    {
        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        root.Children.Add(new TextBlock
        {
            Text = "Koszt bez faktury w KSeF, np. ZUS, podatek, wynagrodzenie albo rata leasingu. Kwota brutto w złotych.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = ReportsView.MutedBrush,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        // target: kontrolka, do której Alt+litera przenosi fokus (dla paneli
        // ich pierwszy element).
        void AddField(string label, UIElement field, UIElement? target = null)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = new Label
            {
                Content = label,
                Target = target ?? field,
                Padding = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 4)
            };
            Grid.SetRow(caption, row);
            grid.Children.Add(caption);
            if (field is FrameworkElement element) element.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(field, row);
            Grid.SetColumn(field, 1);
            grid.Children.Add(field);
            row++;
        }

        AddField("_Nazwa:", _name);
        AddField("_Rodzaj:", _kind);
        AddField("_Kwota (zł):", _amount);
        var startPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _startMonth.Margin = new Thickness(0, 0, 6, 0);
        startPanel.Children.Add(_startMonth);
        startPanel.Children.Add(_startYear);
        AddField("_Miesiąc:", startPanel, _startMonth);
        root.Children.Add(grid);

        AutomationProperties.SetName(_name, "Nazwa kosztu");
        AutomationProperties.SetName(_kind, "Rodzaj kosztu");
        AutomationProperties.SetName(_amount, "Kwota kosztu w złotych");
        _amount.ToolTip = "Np. 1 800,50 albo 1800.50";

        root.Children.Add(_recurring);
        var endPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 6, 0, 0) };
        _endMonth.Margin = new Thickness(0, 0, 6, 0);
        endPanel.Children.Add(_hasEnd);
        endPanel.Children.Add(_endMonth);
        endPanel.Children.Add(_endYear);
        root.Children.Add(endPanel);
        root.Children.Add(new TextBlock
        {
            Text = "Bez miesiąca końcowego koszt powtarza się bezterminowo.",
            FontSize = 11.5,
            Foreground = ReportsView.MutedBrush,
            Margin = new Thickness(22, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });

        if (_existing is not null)
        {
            root.Children.Add(new TextBlock
            {
                Text = _existing.Recurring
                    ? "Zmiany dotyczą wszystkich wystąpień tego kosztu, także w poprzednich miesiącach."
                    : "Zmiany dotyczą tego kosztu we wszystkich miejscach raportu.",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ReportsView.TextBrush,
                Margin = new Thickness(0, 12, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }

        root.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var save = new Button { Content = "Zapisz", IsDefault = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Anuluj", IsCancel = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4) };
        save.Click += (_, _) => Save();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        return root;
    }

    private void UpdateEndState()
    {
        var recurring = _recurring.IsChecked == true;
        _hasEnd.IsEnabled = recurring;
        _endMonth.IsEnabled = recurring && _hasEnd.IsChecked == true;
        _endYear.IsEnabled = _endMonth.IsEnabled;
    }

    private void Save()
    {
        if (!ManualCosts.TryParseAmount(_amount.Text, out var amount, out var amountError))
        {
            ShowError(amountError, _amount);
            return;
        }
        if (_startMonth.SelectedIndex < 0 || _startYear.SelectedItem is not int startYear)
        {
            ShowError("Wybierz miesiąc i rok.", _startMonth);
            return;
        }
        var recurring = _recurring.IsChecked == true;
        DateOnly? end = null;
        if (recurring && _hasEnd.IsChecked == true)
        {
            if (_endMonth.SelectedIndex < 0 || _endYear.SelectedItem is not int endYear)
            {
                ShowError("Wybierz miesiąc końcowy i rok albo odznacz „Do miesiąca”.", _endMonth);
                return;
            }
            end = new DateOnly(endYear, _endMonth.SelectedIndex + 1, 1);
        }

        if (_kind.SelectedItem is not string kind)
        {
            ShowError("Wybierz rodzaj kosztu.", _kind);
            return;
        }
        var cost = new ManualCost
        {
            Id = _existing?.Id ?? Guid.NewGuid(),
            Name = _name.Text.Trim(),
            // Rodzaj nieznany tej wersji (zapisany przez nowszą) pokazujemy jako
            // „Inne” i zachowujemy, dopóki użytkownik świadomie go nie zmieni.
            Kind = _existing is not null && !ManualCostKind.IsKnown(_existing.Kind) && kind == ManualCostKind.Other
                ? _existing.Kind
                : kind,
            Amount = amount,
            StartMonth = new DateOnly(startYear, _startMonth.SelectedIndex + 1, 1),
            Recurring = recurring,
            EndMonth = end
        };
        var check = cost.Clone();
        check.Kind = ManualCostKind.Normalize(check.Kind);
        if (ManualCosts.Validate(check) is { } error)
        {
            ShowError(error.Message, error.Field switch
            {
                ManualCostField.Name => _name,
                ManualCostField.Kind => _kind,
                ManualCostField.StartMonth => _startMonth,
                ManualCostField.EndMonth => _endMonth,
                _ => _amount
            });
            return;
        }
        Result = cost;
        DialogResult = true;
    }

    private void ShowError(string message, Control focus)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
        focus.Focus();
    }

    private static ComboBox MonthPicker() => new()
    {
        ItemsSource = Polish.DateTimeFormat.MonthNames
            .Take(12)
            .Select(name => Polish.TextInfo.ToTitleCase(name))
            .ToList(),
        MinWidth = 130
    };

    // Usuwanie kosztu powtarzanego: zakończenie od wybranego miesiąca (wcześniejsze
    // miesiące zostają) albo usunięcie wszystkich wystąpień.
    public static RecurringDeleteChoice AskRecurringDelete(Window? owner, ManualCost cost, DateOnly month)
    {
        ArgumentNullException.ThrowIfNull(cost);
        var choice = RecurringDeleteChoice.Cancel;
        var first = ManualCosts.FirstDay(month);
        var window = new Window
        {
            Title = "Usuń koszt własny",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner,
            Icon = TrayIconFactory.CreateImageSource()
        };
        var panel = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        panel.Children.Add(new TextBlock
        {
            Text = $"„{cost.Name}” — {ReportsView.MoneyExact(cost.Amount)}, {ManualCosts.DescribeSchedule(cost)}.",
            FontWeight = FontWeights.SemiBold,
            Foreground = ReportsView.TextBrush,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = first <= cost.StartMonth
                ? "Koszt zaczyna się w tym miesiącu, więc zakończenie od tego miesiąca usunie go w całości."
                : $"„Zakończ od tego miesiąca” zostawi koszt do miesiąca: {ManualCosts.MonthName(first.AddMonths(-1))}. " +
                  "„Usuń wszystkie wystąpienia” usunie go także z wcześniejszych miesięcy.",
            Foreground = ReportsView.MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        Button MakeButton(string text, RecurringDeleteChoice result, bool isDefault = false, bool isCancel = false)
        {
            var button = new Button
            {
                Content = text,
                IsDefault = isDefault,
                IsCancel = isCancel,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 90,
                Cursor = Cursors.Hand
            };
            button.Click += (_, _) =>
            {
                choice = result;
                window.DialogResult = result != RecurringDeleteChoice.Cancel;
            };
            buttons.Children.Add(button);
            return button;
        }
        var end = MakeButton("Zakończ od tego miesiąca", RecurringDeleteChoice.EndFromMonth, isDefault: true);
        MakeButton("Usuń wszystkie wystąpienia", RecurringDeleteChoice.DeleteAll);
        MakeButton("Anuluj", RecurringDeleteChoice.Cancel, isCancel: true);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) => end.Focus();
        window.ShowDialog();
        return choice;
    }
}
