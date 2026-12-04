using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KsefMonitor;

// Zrzuty ekranu prawdziwego GUI z fikcyjnymi danymi. Uruchamiane tylko na
// czystej maszynie CI (--screenshots <katalog>), bo zapisuje dane w
// %LOCALAPPDATA%\KSeF Monitor. Ostatnia synchronizacja jest ustawiona na
// „teraz”, więc w czasie zrzutów nie ma zapytań do KSeF ani MyDR.
internal static class Screenshots
{
    private const string DemoNip = "1234563218";

    public static int Run(string outputDirectory)
    {
        if (Directory.Exists(AppPaths.Root) && Directory.EnumerateFileSystemEntries(AppPaths.Root).Any())
            throw new InvalidOperationException("Zrzuty wymagają pustego folderu danych, aby nie nadpisać prawdziwej konfiguracji.");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(AppPaths.Root);

        var log = new ApplicationLog(AppPaths.LogFile);
        var store = new AppStore(log);
        Seed(store);

        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var synchronization = new SynchronizationService(store);
        var myDr = new MyDrSynchronizationService(store);
        var updates = new AppUpdateService(log);
        var window = new MainWindow(store, synchronization, myDr, updates)
        {
            Width = 1360,
            Height = 900,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0
        };
        Application.Current.MainWindow = window;
        window.Show();
        window.WindowState = WindowState.Normal;
        window.Width = 1360;
        window.Height = 900;
        Settle(window, 4);

        Save(window, Path.Combine(outputDirectory, "1-faktury.png"));

        var tabs = Descendants<TabControl>(window).First();
        tabs.SelectedIndex = 1;
        Settle(window, 2);
        // Bieżący miesiąc trwa dopiero kilka dni, więc raport pokazujemy dla poprzedniego, pełnego miesiąca.
        var reports = Descendants<ReportsView>(window).First();
        reports.ChangeMonth(-1);
        Settle(window, 3);
        Save(window, Path.Combine(outputDirectory, "2-raporty.png"));

        var scroll = Descendants<ScrollViewer>(reports).OrderByDescending(view => view.ExtentHeight).First();
        if (scroll.Content is FrameworkElement content)
            SaveElement(content, Path.Combine(outputDirectory, "3-raporty-calosc.png"));

        tabs.SelectedIndex = 0;
        Settle(window, 1);
        try
        {
            var settings = new SettingsWindow(store, synchronization, myDr, updates) { Owner = window, Width = 900, Height = 760 };
            settings.Show();
            Settle(settings, 3);
            Save(settings, Path.Combine(outputDirectory, "4-ustawienia.png"));
            // Zakładka MyDR pokazuje licznik zapytań i akcje kosztujące limit API.
            if (Descendants<TabControl>(settings).FirstOrDefault() is { Items.Count: > 1 } settingsTabs)
            {
                settingsTabs.SelectedIndex = 1;
                Settle(settings, 2);
                Save(settings, Path.Combine(outputDirectory, "5-ustawienia-mydr.png"));
            }
            settings.Close();
        }
        catch (Exception exception)
        {
            Console.WriteLine("Pominięto zrzut ustawień: " + exception.Message);
        }

        Console.WriteLine("KSeFMonitor screenshots: OK");
        Console.Out.Flush();
        Environment.Exit(0);
        return 0;
    }

    private static void Seed(AppStore store)
    {
        var now = DateTimeOffset.UtcNow;
        var lastSync = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
        var currentMonth = KsefHistoryWindow.GetCurrentMonth(now);
        var today = MyDrDailySchedule.GetWarsawDate(now);

        store.SaveSettings(new AppSettings { Nip = DemoNip, NotificationsEnabled = true });
        store.SaveToken("demo-token-tylko-do-zrzutow-ekranu");

        var doctors = new (long Id, string Name, string Nip, decimal Revenue, decimal Invoice)[]
        {
            (101, "Anna Kowalska", "5213456786", 38000m, 21500m),
            (102, "Piotr Nowak", "7781234569", 31000m, 17800m),
            (103, "Ewa Wiśniewska", "6762345672", 24000m, 15200m),
            (104, "Marek Zieliński", "9512345671", 17500m, 9900m),
        };
        var suppliers = new (string Name, string Nip, decimal Gross)[]
        {
            ("Medi-Hurt Materiały Medyczne Sp. z o.o.", "8992345675", 6900m),
            ("Tauron Sprzedaż Sp. z o.o.", "6762213645", 1450m),
            ("Orange Polska S.A.", "5260250995", 389m),
            ("Biuro Rachunkowe Bilans s.c.", "5272345674", 1845m),
            ("Wynajem Nieruchomości Centrum Sp. z o.o.", "5252345671", 9840m),
            ("Laboratorium Diagnostyczne Analityk", "7272345671", 3120m),
        };

        var state = new AppState
        {
            ContextNip = DemoNip,
            HistoryMonthsBack = SynchronizationService.VisibleHistoryMonthsBack,
            LastSuccessfulSyncUtc = lastSync,
            LastMetadataSyncAttemptUtc = lastSync,
            PermanentStorageHwmDate = lastSync.AddMinutes(-20)
        };
        var myDrState = new MyDrState
        {
            ConnectionId = Guid.NewGuid(),
            DoctorTurnoverSchemaVersion = MyDrState.CurrentDoctorTurnoverSchemaVersion,
            LastCheckLocalDate = today,
            LastAttemptUtc = lastSync,
            LastSuccessfulSyncUtc = lastSync
        };

        var counter = 0;
        for (var back = SynchronizationService.VisibleHistoryMonthsBack; back >= 0; back--)
        {
            var month = currentMonth.AddMonths(-back);
            var isCurrent = back == 0;
            // Łagodny trend i sezonowość, aby wykres wyglądał jak prawdziwe dane.
            var factor = isCurrent ? 0.22m : 0.86m + 0.03m * (11 - back) + (month.Month is 7 or 8 ? -0.14m : 0m);
            var lastDay = isCurrent ? today.Day : DateTime.DaysInMonth(month.Year, month.Month);

            var turnovers = new List<MyDrDoctorTurnover>();
            foreach (var doctor in doctors)
            {
                var revenue = decimal.Round(doctor.Revenue * factor / 10m, 0) * 10m;
                turnovers.Add(new MyDrDoctorTurnover
                {
                    PersonnelId = doctor.Id,
                    DisplayName = doctor.Name,
                    GrossAmount = revenue,
                    VisitCount = (int)(revenue / 230m)
                });
            }
            myDrState.Months[MyDrMonthKey.Create(month.Year, month.Month)] = new MyDrMonthSummary
            {
                Year = month.Year,
                Month = month.Month,
                GrossAmount = turnovers.Sum(item => item.GrossAmount),
                VisitCount = turnovers.Sum(item => item.VisitCount),
                ServiceCount = turnovers.Sum(item => item.VisitCount) + 40,
                UpdatedAtUtc = lastSync,
                DoctorBreakdownAvailable = true,
                DoctorTurnovers = turnovers
            };

            if (isCurrent)
            {
                // Bieżący miesiąc: dwie faktury z dzisiaj (NOWA), reszta z ostatnich dni.
                AddInvoice(state, ref counter, month, Math.Max(1, lastDay - 2), "Medi-Hurt Materiały Medyczne Sp. z o.o.", "8992345675", 2350.40m, lastSync.AddDays(-2), true);
                AddInvoice(state, ref counter, month, Math.Max(1, lastDay - 1), "Orange Polska S.A.", "5260250995", 389.00m, lastSync.AddDays(-1), true);
                AddInvoice(state, ref counter, month, lastDay, "Gabinet Lekarski Anna Kowalska", "5213456786", 5400.00m, lastSync.AddMinutes(-35), false);
                AddInvoice(state, ref counter, month, lastDay, "Tauron Sprzedaż Sp. z o.o.", "6762213645", 1287.65m, lastSync.AddMinutes(-35), false);
                continue;
            }

            var day = 3;
            foreach (var doctor in doctors)
                AddInvoice(state, ref counter, month, Math.Min(lastDay, day += 2), PracticeName(doctor.Name), doctor.Nip,
                    decimal.Round(doctor.Invoice * factor, 2), Discovered(month, day), true);
            foreach (var supplier in suppliers)
                AddInvoice(state, ref counter, month, Math.Min(lastDay, day += 1), supplier.Name, supplier.Nip,
                    decimal.Round(supplier.Gross * (0.9m + 0.02m * (counter % 7)), 2), Discovered(month, day), true);
        }

        store.SaveState(state);
        store.SaveKsefHistoryCoverage(new KsefHistoryCoverage(KsefHistoryWindow.GetOldestVisibleMonth(now), lastSync));
        store.SaveMyDrCredentials(new MyDrCredentials
        {
            ConnectionId = myDrState.ConnectionId,
            ClientId = "demo-client",
            ClientSecret = "demo-secret",
            RefreshToken = "demo-refresh"
        });
        store.SaveMyDrState(myDrState);

        // Koszty własne spoza KSeF: stały ZUS, zmienny PIT-5 za poprzednie
        // miesiące i jednorazowa księgowość w miesiącu pokazanym na zrzucie.
        var manualCosts = new List<ManualCost>
        {
            new()
            {
                Id = Guid.NewGuid(), Name = "ZUS właściciela", Kind = ManualCostKind.Social, Amount = 1815.40m,
                StartMonth = currentMonth.AddMonths(-SynchronizationService.VisibleHistoryMonthsBack), Recurring = true
            },
            new()
            {
                Id = Guid.NewGuid(), Name = "Księgowość roczna", Kind = ManualCostKind.Other, Amount = 2400m,
                StartMonth = currentMonth.AddMonths(-1)
            }
        };
        for (var back = 1; back <= SynchronizationService.VisibleHistoryMonthsBack; back++)
            manualCosts.Add(new ManualCost
            {
                Id = Guid.NewGuid(), Name = "Podatek PIT-5", Kind = ManualCostKind.Taxes,
                Amount = 2100m + 260m * (back % 4), StartMonth = currentMonth.AddMonths(-back)
            });
        store.SaveManualCosts(manualCosts);
    }

    private static string PracticeName(string doctor) => doctor switch
    {
        "Piotr Nowak" => "Piotr Nowak Indywidualna Praktyka Lekarska",
        "Ewa Wiśniewska" => "Specjalistyczna Praktyka Lekarska Ewa Wiśniewska",
        _ => "Gabinet Lekarski " + doctor
    };

    private static DateTimeOffset Discovered(DateOnly month, int day) =>
        new(month.Year, month.Month, Math.Min(day + 1, DateTime.DaysInMonth(month.Year, month.Month)), 9, 15, 0, TimeSpan.Zero);

    private static void AddInvoice(AppState state, ref int counter, DateOnly month, int day, string seller, string sellerNip,
        decimal gross, DateTimeOffset discovered, bool viewed)
    {
        counter++;
        var issue = new DateOnly(month.Year, month.Month, day);
        var net = decimal.Round(gross / 1.23m, 2);
        var key = $"{sellerNip}-{issue:yyyyMMdd}-DEMO-{counter:D4}";
        state.Invoices[key] = new StoredInvoice
        {
            KsefNumber = key,
            InvoiceNumber = $"FV/{counter:D3}/{issue:MM}/{issue:yyyy}",
            IssueDate = issue,
            InvoicingDate = discovered,
            AcquisitionDate = discovered,
            PermanentStorageDate = discovered,
            SellerName = seller,
            SellerNip = sellerNip,
            BuyerName = "Centrum Medyczne Demo Sp. z o.o.",
            BuyerIdentifier = DemoNip,
            NetAmount = net,
            VatAmount = gross - net,
            GrossAmount = gross,
            Currency = "PLN",
            InvoiceType = "VAT",
            FormCode = "FA (3)",
            InvoicingMode = "Online",
            DiscoveredAtUtc = discovered,
            ViewedAtUtc = viewed ? discovered.AddHours(2) : null,
            NotifiedAtUtc = discovered
        };
    }

    private static void Settle(Window window, int seconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
        var idle = new DispatcherFrame();
        window.Dispatcher.BeginInvoke(() => idle.Continue = false, DispatcherPriority.ApplicationIdle);
        Dispatcher.PushFrame(idle);
    }

    private static void Save(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        SaveElement(root, path);
    }

    private static void SaveElement(FrameworkElement element, string path)
    {
        var width = (int)Math.Ceiling(element.ActualWidth);
        var height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0) throw new InvalidOperationException($"Element do zrzutu {path} ma zerowy rozmiar.");
        // Tło okna nie należy do treści, więc dorysowujemy je pod spodem.
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"Zapisano {path} ({width}×{height})");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
