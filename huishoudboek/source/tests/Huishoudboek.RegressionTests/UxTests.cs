using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Web;
using Huishoudboek.Web.Components.Pages;
using Huishoudboek.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

internal static class UxTests
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Toolbar scopes hide irrelevant month controls and booking links remain ingress-relative", () =>
        {
            Equal(ToolbarPeriod.Month, UiNavigation.Period("maand?test=1"));
            Equal(ToolbarPeriod.Year, UiNavigation.Period("/jaar"));
            Equal(ToolbarPeriod.Independent, UiNavigation.Period("kalender"));
            Equal(ToolbarPeriod.Independent, UiNavigation.Period("categorietrends"));
            Equal(ToolbarPeriod.None, UiNavigation.Period("categoriseren?inbox=true"));
            Equal(ToolbarPeriod.Today, UiNavigation.Period("rekeningen"));
            Equal(ToolbarPeriod.History, UiNavigation.Period("inzichten"));
            Equal(ToolbarPeriod.None, UiNavigation.Period("beheer"));
            Equal(ToolbarPeriod.Month, UiNavigation.Period("vaste-posten#koppelen"));
            Equal(ToolbarPeriod.Month, UiNavigation.Period("vaste-posten?weergave=onbekend"));
            Equal(ToolbarPeriod.None, UiNavigation.Period("vaste-posten?weergave=planningen"));
            var id = Guid.NewGuid();
            var url = UiNavigation.Transactions(category: Guid.Empty, account: id, from: new(2026, 11, 1), through: new(2026, 11, 23), transaction: id, owner: id);
            True(url.StartsWith("transacties?allDates=true&")); True(url.Contains("from=2026-11-01"));
            True(url.Contains("through=2026-11-23")); True(url.Contains("categorie=" + Guid.Empty));
            True(url.Contains("owner=" + id)); True(url.Contains("transaction=" + id));
        });
        yield return ("Category identity colours remain stable across rank, language and aggregation", () => WithCultures(() =>
        {
            var id = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
            Equal(CategoryColors.For(id), CategoryColors.For(Guid.Parse(id.ToString())));
            True(Regex.IsMatch(CategoryColors.For(id), "^#[0-9a-f]{6}$"));
            Equal(CategoryColors.Uncategorized, CategoryColors.For(Guid.Empty));
            True(CategoryColors.Other != CategoryColors.Uncategorized);
        }));
        yield return ("Transaction category filters follow splits and inherited refund categories without editing bank data", () =>
        {
            var s = Fixture(); var account = s.Data.Accounts[0]; var food = s.Data.Categories[0]; var other = s.Data.Categories[1];
            var debit = new Transaction { AccountId = account.Id, Date = new(2026, 11, 10), Description = "Shop", Amount = -100 };
            var refund = new Transaction { AccountId = account.Id, Date = new(2026, 11, 12), Description = "Refund", Amount = 10 };
            s.Data.Transactions.AddRange([debit, refund]);
            var split = new TransactionAllocation { TransactionId = debit.Id, CategoryId = food.Id, Amount = -40 };
            s.Data.TransactionAllocations.AddRange([split, new() { TransactionId = debit.Id, CategoryId = other.Id, Amount = -60 },
                new() { TransactionId = refund.Id, Amount = 10, Treatment = AllocationTreatment.Refund, OriginalTransactionId = debit.Id, OriginalAllocationId = split.Id }]);
            var snapshot = JsonSerializer.Serialize(s.Data);
            var rows = new TransactionFilter(CategoryId: food.Id, From: new(2026, 11, 1), Through: new(2026, 11, 30)).Apply(s.Data, s.Scope);
            Equal(2, rows.Count); Equal(refund.Id, rows[0].Id);
            Equal(1, new TransactionFilter(CategoryId: other.Id, Search: "shop").Apply(s.Data, s.Scope).Count);
            Equal(0, new TransactionFilter(Uncategorized: true).Apply(s.Data, s.Scope).Count);
            Equal(snapshot, JsonSerializer.Serialize(s.Data));
        });
        yield return ("Transaction bank-direction filters use the selected side of transfers and never expand owner scope", () =>
        {
            var s = Fixture(); var a = s.Data.Accounts[0]; var b = new Account { Name = "Savings", OwnerIds = a.OwnerIds };
            s.Data.Accounts.Add(b);
            var transfer = new Transaction { AccountId = a.Id, CounterAccountId = b.Id, Kind = TransactionKind.Transfer, Amount = -50, Date = new(2026, 11, 2) };
            var privateAccount = new Account { Name = "Other person", OwnerIds = [Guid.NewGuid()] }; s.Data.Accounts.Add(privateAccount);
            s.Data.Transactions.AddRange([transfer, new() { AccountId = privateAccount.Id, Amount = 100, Date = transfer.Date }]);
            s.OwnerId = a.OwnerIds[0];
            var filter = new TransactionFilter(AccountId: b.Id, Direction: "credit");
            Equal(transfer.Id, filter.Apply(s.Data, s.Scope).Single().Id); Equal(50m, filter.Effect(transfer, s.Scope));
            Equal(0m, new TransactionFilter().Effect(transfer, s.Scope));
            Equal(0, new TransactionFilter(AccountId: privateAccount.Id).Apply(s.Data, s.Scope).Count);
            Equal(0, new TransactionFilter(AccountId: b.Id, Direction: "debit").Apply(s.Data, s.Scope).Count);
        });
        yield return ("Transaction amount and date filters reject malformed input rather than silently widening the result", () =>
        {
            foreach (var input in new[] { "12,34", "12.34", "0", "" }) True(TransactionFilter.TryAmount(input, out _));
            foreach (var input in new[] { "-1", "1e3", "12,345", "1.234,56", "invalid" }) True(!TransactionFilter.TryAmount(input, out _));
            True(TransactionFilter.TryDate("2026-11-23", out _));
            foreach (var input in new[] { "23-11-2026", "2026-02-30", "1899-12-31", "2201-01-01" }) True(!TransactionFilter.TryDate(input, out _));
        });
        yield return ("Budget pace distinguishes early spending, closed months, fixed bills and missing coverage", () =>
        {
            var s = Fixture(); var a = s.Data.Accounts[0]; var c = s.Data.Categories[0]; var today = new DateOnly(2026, 11, 15);
            BudgetPaceResult Pace(decimal spent, DateOnly date) => BudgetPace.Describe(s.Data, c.Id, spent, 1000, 2026, 11, date, s.Scope);
            Equal("BudgetPaceIncomplete", Pace(200, today).StatusKey);
            BankImportCoverage.ConfirmAccountPeriod(s.Data, a.Id, new(2026, 11, 1), new(2026, 11, 30), new(2026, 11, 30));
            Equal("BudgetPaceAhead", Pace(200, new(2026, 11, 1)).StatusKey);
            Equal("BudgetPaceOnTrack", Pace(200, today).StatusKey);
            Equal(50m, Pace(200, today).ExpectedUsage!.Value);
            Equal("BudgetPaceCompleted", Pace(900, new(2026, 12, 1)).StatusKey);
            Equal("Exceeded", Pace(1200, today).StatusKey); Equal(120m, Pace(1200, today).Usage);
            s.Data.RecurringPayments.Add(new() { AccountId = a.Id, CategoryId = c.Id, Name = "Bill", Amount = -100, DayOfMonth = 20, StartDate = new(2026, 1, 1) });
            Equal("BudgetPaceScheduled", Pace(200, today).StatusKey);
            Equal("BudgetPaceNotStarted", Pace(0, new(2026, 10, 31)).StatusKey);
        });
        yield return ("Cash timeline preserves forecast balances and omits undated reserves from payment markers", () =>
        {
            var today = new DateOnly(2026, 11, 23); var account = new Account { Name = "Current", MinimumCashBuffer = 100 };
            var day = new DailyBalance(today.AddDays(1), 500, 1000, 200, 10, 290, 1290);
            var events = new CashFlowEvent[] { new(account.Id, day.Date, day.Date, "Payday", 1000, null, null),
                new(account.Id, day.Date, day.Date, "Rent", -200, null, null),
                new(account.Id, day.Date, today.AddDays(-3), "Uncertain", -50, null, null, IsUncertain: true),
                new(account.Id, day.Date, day.Date, "Already purchased", -30, null, null) { PurchaseDate = today } };
            var forecast = new AccountCashFlow(account, 500, day.Date, day.Date, 100, 290, day.Date, 10, today, today, false, false, [], events, [day, day with { Date = today.AddDays(31) }]);
            var original = JsonSerializer.Serialize(forecast); var points = CashTimeline.Points(forecast, today, 30);
            Equal(2, points.Count); Equal(500m, points[0].Closing); Equal(290m, points[1].Lowest); Equal(1290m, points[1].Closing);
            Equal("Payday", points[1].Income.Single()); Equal("Rent", points[1].Payments.Single());
            Equal(1000m, points[1].IncomeAmount); Equal(200m, points[1].PaymentAmount);
            Equal(original, JsonSerializer.Serialize(forecast)); Equal(3, CashTimeline.Points(forecast, today, 90).Count);
        });
        yield return ("Shared editor validation is field-specific, culture-independent and presentation-only", () => WithCultures(() =>
        {
            var s = Fixture(); var snapshot = JsonSerializer.Serialize(s.Data); var draft = EditorDraft.SimpleTransaction(s);
            var fingerprint = draft.Fingerprint;
            True(!draft.ValidateFields()); True(draft.Fields.Single(f => f.Key == "description").Error.Length > 0);
            True(draft.Fields.Single(f => f.Key == "amount").Error.Length > 0);
            draft.Fields.Single(f => f.Key == "description").Value = "Shop";
            draft.Fields.Single(f => f.Key == "amount").Value = "12,34";
            True(draft.ValidateFields()); Equal(12.34m, draft.Number("amount")); True(draft.Fingerprint != fingerprint);
            draft.Fields.Single(f => f.Key == "amount").Value = "12.345"; True(!draft.ValidateFields());
            draft.Fields.Single(f => f.Key == "amount").Value = "12.34"; True(draft.ValidateFields());
            Equal(snapshot, JsonSerializer.Serialize(s.Data));
        }));
        yield return ("Shared field errors provide explicit ARIA states and associated error descriptions", () => WithCultures(() =>
        {
            var s = Fixture(); var draft = EditorDraft.SimpleTransaction(s); draft.ValidateFields();
            var html = Render<Editor>(s, new Dictionary<string, object?> { [nameof(Editor.Draft)] = draft });
            True(html.Contains("aria-invalid=\"true\"")); True(html.Contains("aria-describedby=\"description-error\""));
            True(html.Contains("id=\"description-error\""));
        }));
        yield return ("Import review groups invalid, uncategorized, future and unlinked rows without selecting invalid records", () =>
        {
            var today = new DateOnly(2026, 11, 23);
            var source = new PreviewRow(1, today, "Shop", -20, null, true, true, "Ready", Guid.NewGuid(), null, "Normal");
            True(!new ImportReviewRow(source).NeedsReview(today));
            foreach (var row in new[] { source with { IsValid = false }, source with { CategoryId = null }, source with { Date = today.AddDays(1) },
                source with { AmbiguousIdentity = true }, source with { HasPlannedIdentity = true }, source with { Include = false } })
                True(new ImportReviewRow(row).NeedsReview(today));
            True(!new ImportReviewRow(source with { IsValid = false, Include = true }).Include);
        });
        yield return ("Dashboard quick entry, transaction filters and source links render translated controls in both languages", () => WithCultures(() =>
        {
            var s = Fixture(); s.Data.Transactions.Add(new() { AccountId = s.Data.Accounts[0].Id, Date = new(2026, 11, 12), Amount = -20, Description = "Shop", CategoryId = s.Data.Categories[0].Id });
            var home = WebUtility.HtmlDecode(Render<Home>(s)); True(home.Contains(UiCulture.Text("QuickActions")));
            True(home.Contains(UiCulture.Text("AddExpense"))); True(home.Contains("transaction=" + s.Data.Transactions[0].Id));
            var transactions = WebUtility.HtmlDecode(Render<Transactions>(s));
            True(transactions.Contains(UiCulture.Text("AdvancedFilters"))); True(transactions.Contains(UiCulture.Text("BankDirection")));
            True(transactions.Contains(UiCulture.Text("FilterTotalsNote"))); True(transactions.Contains(UiCulture.Text("AllCategories")));
            True(!transactions.Contains(">AllCategories<"));
        }));
        yield return ("Savings transaction type follows the category and appears once per presentation", () => WithCultures(() =>
        {
            var state = Fixture();
            var savings = new Category { Name = "Holiday fund", Purpose = CategoryPurpose.Savings };
            state.Data.Categories.Add(savings);
            state.Data.Transactions.Add(new() { AccountId = state.Data.Accounts[0].Id, Date = new(2026, 11, 12),
                Amount = -82.50m, Description = "Savings sample", CategoryId = savings.Id });

            var html = WebUtility.HtmlDecode(Render<Transactions>(state));
            var desktop = Regex.Match(html, "<div class=\"transaction-category\"[^>]*>.*?</td>", RegexOptions.Singleline).Value;
            var mobile = Regex.Match(html, "<span class=\"transaction-meta transaction-category\"[^>]*>.*?</summary>", RegexOptions.Singleline).Value;
            var label = UiCulture.Text("SavingsPurpose");
            True(desktop.Contains(savings.Name));
            Equal(1, Regex.Matches(desktop, Regex.Escape($"aria-label=\"{UiCulture.Text("InfoAbout", label)}\"")).Count);
            True(!desktop.Contains("class=\"badge\""));
            True(mobile.Contains(savings.Name));
            Equal(1, Regex.Matches(mobile, Regex.Escape(label)).Count);
            True(mobile.IndexOf(savings.Name, StringComparison.Ordinal) < mobile.IndexOf(label, StringComparison.Ordinal));
        }));
        yield return ("Nested dialogs and mobile navigation have distinct accessible label and submenu targets", () => WithCultures(() =>
        {
            var s = Fixture(); var modalA = Render<Modal>(s); var modalB = Render<Modal>(s);
            var idA = Regex.Match(modalA, "aria-labelledby=\"([^\"]+)\"").Groups[1].Value;
            var idB = Regex.Match(modalB, "aria-labelledby=\"([^\"]+)\"").Groups[1].Value;
            True(idA != idB); True(modalA.Contains("id=\"" + idA + "\""));
            var desktop = Render<MainNavigation>(s); var mobile = Render<MainNavigation>(s, new Dictionary<string, object?> { [nameof(MainNavigation.IdPrefix)] = "mobile" });
            True(desktop.Contains("id=\"nav-overviews\"")); True(mobile.Contains("id=\"mobile-nav-overviews\""));
            True(mobile.Contains("aria-controls=\"mobile-nav-overviews\""));
        }));
        yield return ("Task navigation keeps specialist destinations and account checks reachable in both languages", () => WithCultures(() =>
        {
            var state = Fixture();
            var nav = WebUtility.HtmlDecode(Render<MainNavigation>(state));
            Equal(7, Regex.Matches(nav, "<li class=\"nav-section\">").Count);
            foreach (var target in new[] { "transacties", "vooruitblik", "vaste-posten", "facturen", "meer", "budgetten" }) True(nav.Contains($"href=\"{target}\""));
            var weekly = WebUtility.HtmlDecode(Render<WeeklyReview>(state));
            var account = state.Data.Accounts[0].Id;
            True(weekly.Contains($"href=\"importeren?account={account:D}\""));
            True(weekly.Contains($"href=\"rekeningen#balance-checks-{account:D}\""));
            True(weekly.Contains("href=\"categoriseren?inbox=true\""));
        }));
        yield return ("Invoice menu shows independent new and deadline statuses, including on an invoice detail route", () => WithCultures(() =>
        {
            var path = "facturen/" + Guid.NewGuid();
            var nav = WebUtility.HtmlDecode(Render<MainNavigation>(Fixture(), new Dictionary<string, object?>
            {
                [nameof(MainNavigation.IdPrefix)] = "mobile",
                [nameof(MainNavigation.InvoiceStatus)] = new InvoiceMenuStatus(true, InvoiceMenuDeadline.Due)
            }, path: path));
            var link = Regex.Match(nav, "<a [^>]*href=\"facturen\"[^>]*>.*?</a>", RegexOptions.Singleline).Value;
            True(link.Contains("invoice-menu-due invoice-menu-new active"));
            True(link.Contains("aria-current=\"page\""));
            True(link.Contains($"aria-label=\"{UiCulture.Text("PayableInvoicesTitle")} · {UiCulture.Text("InvoiceMenuNew")} · {UiCulture.Text("InvoiceMenuDue")}\""));
        }));
        yield return ("Invoice status icons distinguish manual links, automatic matches, and missing bank transactions", () => WithCultures(() =>
        {
            var bill = new PayableInvoice { PaidOn = new DateOnly(2026, 11, 5) };
            var transaction = Guid.NewGuid();
            var confirmed = new Dictionary<Guid, Guid> { [bill.Id] = transaction };
            var empty = new Dictionary<Guid, Guid>();

            void Check(PayableInvoice invoice, IReadOnlyDictionary<Guid, Guid> matches, HashSet<Guid> ambiguous, string key, string? detail = null)
            {
                var html = WebUtility.HtmlDecode(Render<InvoiceBankStatus>(Fixture(), new Dictionary<string, object?>
                {
                    [nameof(InvoiceBankStatus.Invoice)] = invoice,
                    [nameof(InvoiceBankStatus.Bank)] = new InvoiceBankEvidence(matches, ambiguous)
                }));
                var label = UiCulture.Text(key);
                True(html.Contains($"aria-label=\"{UiCulture.Text("InfoAbout", label)}\""));
                True(Regex.IsMatch(html, "<button[^>]+popovertarget=\"([^\"]+)\"[^>]*>\\s*<svg.*?</button>\\s*<div id=\"\\1\" class=\"info-popover\" popover=\"auto\">", RegexOptions.Singleline));
                if (detail != null) True(html.Contains(UiCulture.Text(detail)));
            }

            Check(bill with { BankTransactionId = transaction }, confirmed, [], "InvoiceBankLinked");
            Check(bill, confirmed, [], "InvoiceBankAutoStatus");
            Check(bill, empty, [], "InvoiceBankUnlinked");
            Check(bill with { BankTransactionId = transaction }, empty, [], "InvoiceBankReview", "InvoiceBankLinkUnavailable");
            Check(bill, empty, [bill.Id], "InvoiceBankReview", "InvoiceBankLinkAmbiguous");
        }));
        yield return ("More links directly to every available app page exactly once in both languages", () => WithCultures(() =>
        {
            var html = WebUtility.HtmlDecode(Render<More>(Fixture(), cryptoEnabled: true));
            var links = Regex.Matches(html, "href=\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToArray();
            var routes = typeof(More).Assembly.GetTypes().Where(type => type != typeof(More))
                .SelectMany(type => type.GetCustomAttributes(typeof(RouteAttribute), inherit: false).Cast<RouteAttribute>())
                .Where(route => !route.Template.Contains('{'))
                .Select(route => route.Template == "/" ? "./" : route.Template.Trim('/')).Distinct().Order(StringComparer.Ordinal);
            var destinations = links.Where(link => !link.Contains('#')).Order(StringComparer.Ordinal);
            Equal(string.Join(", ", routes), string.Join(", ", destinations));
            True(html.Contains(UiCulture.Text("AllPages"))); True(html.Contains(UiCulture.Text("NavigationBanking")));
            True(links.Contains("beheer#importgeschiedenis")); True(links.Contains("beheer#dashboardkaarten"));
            var defaultIndex = Render<More>(Fixture());
            True(defaultIndex.Contains("href=\"instellingen\"")); True(!defaultIndex.Contains("href=\"cryptomonitor\""));
        }));
        yield return ("Monthly recurring payments compare linked bank dates and amounts independently", () => WithCultures(() =>
        {
            var state = Fixture();
            var account = state.Data.Accounts[0];
            var due = new DateOnly(2026, 11, 5);
            var monthlyPayment = new RecurringPayment { Name = "Monthly sample", AccountId = account.Id,
                Amount = -20, StartDate = new(2026, 1, 1), DayOfMonth = 5 };
            state.Data.RecurringPayments.AddRange([
                monthlyPayment,
                new() { Name = "Annual sample", AccountId = account.Id, Amount = -100, StartDate = new(2026, 10, 1), DayOfMonth = 5, Frequency = PaymentFrequency.Yearly }
            ]);
            string Monthly(string html) => Regex.Match(WebUtility.HtmlDecode(html),
                "<section class=\"card\" id=\"payment-status\"[^>]*>.*?</section>", RegexOptions.Singleline).Value;
            string Trigger(string key) => $"aria-label=\"{UiCulture.Text("InfoAbout", UiCulture.Text(key))}\"";
            var html = Render<Recurring>(state);
            var unlinked = Monthly(html);
            True(unlinked.Contains("Monthly sample")); True(!unlinked.Contains("Annual sample"));
            True(unlinked.Contains(UiCulture.Text("RecurringStatusNote")));
            True(unlinked.Contains("href=\"vaste-posten#koppelen\""));
            True(html.Contains("id=\"koppelen\"")); True(!html.Contains("id=\"payment-plans\""));
            foreach (var key in new[] { "RecurringDateMatches", "RecurringDateDiffers", "RecurringAmountMatches", "RecurringAmountDiffers" })
                True(!unlinked.Contains(Trigger(key)));

            var entry = new Transaction { AccountId = account.Id, RecurringPaymentId = monthlyPayment.Id, RecurringOccurrenceDate = due,
                Date = due.AddDays(-1), Amount = monthlyPayment.Amount };
            state.Data.Transactions.Add(entry);
            var early = Monthly(Render<Recurring>(state));
            True(early.Contains(Trigger("RecurringStatusRecognized")));
            True(early.Contains(Trigger("RecurringDateDiffers")) && !early.Contains(Trigger("RecurringDateMatches")));
            True(early.Contains(UiCulture.Text("RecurringActualDate", "04-11-2026")));
            True(early.Contains(Trigger("RecurringAmountMatches")) && !early.Contains(Trigger("RecurringAmountDiffers")));

            state.Data.Transactions[0] = entry with { Date = due, Amount = -20.01m };
            var changedAmount = Monthly(Render<Recurring>(state));
            True(changedAmount.Contains(Trigger("RecurringStatusRecognized")));
            True(changedAmount.Contains(Trigger("RecurringDateMatches")) && !changedAmount.Contains(Trigger("RecurringDateDiffers")));
            True(changedAmount.Contains(Trigger("RecurringAmountDiffers")) && !changedAmount.Contains(Trigger("RecurringAmountMatches")));
            True(changedAmount.Contains(UiCulture.Text("RecurringActualAmount", UiCulture.Euro(-20.01m))));
        }));
        yield return ("Settings opens Crypto and Invoices separately and keeps invoice controls disabled in preview", () => WithCultures(() =>
        {
            var state = Fixture();
            const string invoicePath = "instellingen?weergave=facturen";
            var crypto = WebUtility.HtmlDecode(Render<Settings>(state, path: "instellingen"));
            True(Regex.Replace(crypto, "<svg\\b[^>]*>.*?</svg>", "", RegexOptions.Singleline)
                .Contains($"href=\"instellingen\" aria-current=\"page\">{UiCulture.Text("SettingsCrypto")}</a>"));
            True(Regex.Replace(crypto, "<svg\\b[^>]*>.*?</svg>", "", RegexOptions.Singleline)
                .Contains($"href=\"{invoicePath}\">{UiCulture.Text("SettingsInvoices")}</a>"));
            True(crypto.Contains("id=\"crypto-setting-help\""));
            True(crypto.Contains("id=\"crypto-sync-help\""));
            True(!crypto.Contains("id=\"facturen-per-email\""));

            var invoices = WebUtility.HtmlDecode(Render<Settings>(state, path: invoicePath));
            True(Regex.Replace(invoices, "<svg\\b[^>]*>.*?</svg>", "", RegexOptions.Singleline)
                .Contains($"href=\"{invoicePath}\" aria-current=\"page\">{UiCulture.Text("SettingsInvoices")}</a>"));
            True(!invoices.Contains("id=\"crypto-setting-help\""));
            Equal(2, Regex.Matches(invoices, "<fieldset class=\"page-fieldset\" disabled\\b").Count);
            True(invoices.Contains("id=\"facturen-per-email\""));
            True(invoices.Contains("Dit is de lokale preview."));
            True(invoices.Contains("Afzonderlijk Gmail-adres"));
            True(invoices.Contains("id=\"factuurherinneringen\""));
            True(invoices.Contains("for=\"gmail-authorization-file\""));
            True(invoices.Contains(UiCulture.Text("InvoiceAuthorizationHelp")));

            var homeAssistant = Render<Settings>(state, path: invoicePath, hostSettings: new(HomeAssistant: true));
            True(homeAssistant.Contains("id=\"facturen-per-email\""));
            True(!Regex.IsMatch(homeAssistant, "<fieldset class=\"page-fieldset\" disabled\\b"));

            var standalone = Render<Settings>(state, path: invoicePath, hostSettings: new());
            True(standalone.Contains("id=\"crypto-setting-help\""));
            True(!standalone.Contains("settings-views"));
            True(!standalone.Contains("id=\"facturen-per-email\""));
        }));
    }

    private static WebState Fixture()
    {
        var s = new WebState(null!) { Year = 2026, Month = 11 };
        var owner = new Owner { Name = "Owner" }; s.Data.Owners.Add(owner);
        s.Data.Accounts.Add(new() { Name = "Current", OwnerIds = [owner.Id], OpeningDate = new(2026, 1, 1) });
        s.Data.Categories.Clear(); s.Data.Categories.AddRange([new() { Name = "Food", MonthlyBudget = 1000 }, new() { Name = "Other" }]);
        return s;
    }
    internal static string Render<T>(WebState state, IDictionary<string, object?>? parameters = null, bool cryptoEnabled = false,
        string path = "", WebHostSettings? hostSettings = null) where T : IComponent
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddLocalization(); services.AddSingleton(state);
        services.AddSingleton(hostSettings ?? new WebHostSettings(LocalPreview: true));
        services.AddSupplyValueFromQueryProvider();
        services.AddSingleton<IInvestmentAdministration>(new NoInvestments());
        services.AddSingleton<IReceiptAdministration>(new NoReceipts());
        services.AddSingleton<ICryptoAdministration>(new TestCrypto(cryptoEnabled));
        services.AddSingleton<IInvoiceAdministration>(new NoInvoices());
        services.AddSingleton<IJSRuntime>(new NoJs()); services.AddSingleton<UiPreferences>(); services.AddSingleton<NavigationManager>(new TestNavigation(path));
        using var provider = services.BuildServiceProvider(); return Run().GetAwaiter().GetResult();
        async Task<string> Run()
        {
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters ?? new Dictionary<string, object?>()))).ToHtmlString());
        }
    }
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation(string path) => Initialize("http://localhost/ingress/", "http://localhost/ingress/" + path);
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => ValueTask.FromResult(default(T)!);
    }
    private sealed class NoReceipts : IReceiptAdministration
    {
        public Task<ReceiptScan> RecognizeAsync(Stream source, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SaveAsync(string revision, PurchaseReceipt receipt, IReadOnlyList<PurchaseReceiptItem> items,
            bool keepDocument, Guid? uploadId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void DiscardUpload(Guid uploadId) { }
    }
    private sealed class NoInvestments : IInvestmentAdministration
    {
        public Task<InvestmentMarketSnapshot> ReadAsync() => throw new UnauthorizedAccessException();
        public Task SaveSettingsAsync(InvestmentQuoteSettings settings, string? key, bool removeKey = false) => throw new NotSupportedException();
        public Task TestAsync() => throw new NotSupportedException();
        public Task TestAmznAsync() => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<InvestmentSymbol>> SearchAsync(string keywords) => throw new NotSupportedException();
    }
    private sealed class TestCrypto(bool enabled) : ICryptoAdministration
    {
        public Task<bool> EnabledAsync() => Task.FromResult(enabled);
        public Task SetEnabledAsync(bool value) => throw new NotSupportedException();
        public Task<CryptoSyncSettings> SyncSettingsAsync() => Task.FromResult(new CryptoSyncSettings(enabled, false, []));
        public Task<CryptoSyncSettings> SetSyncEnabledAsync(bool value) => throw new NotSupportedException();
        public Task<CryptoCatalog?> CatalogAsync() => throw new NotSupportedException();
        public Task<CryptoTrendSnapshot?> TrendAsync(CryptoSeries series) => throw new NotSupportedException();
        public Task<CryptoImportDraft> ReviewAsync(CryptoSeries series, Stream source, CancellationToken token) => throw new NotSupportedException();
        public Task<int> ImportAsync(Guid id) => throw new NotSupportedException();
        public Task<CryptoRun> RunAsync(CryptoReplayRequest request) => throw new NotSupportedException();
        public Task<CryptoRun> ReadRunAsync(Guid id) => throw new NotSupportedException();
    }
    private sealed class NoInvoices : IInvoiceAdministration
    {
        public Task<InvoiceMenuStatus> ReadMenuAsync() => Task.FromResult(default(InvoiceMenuStatus));
        public Task<bool> MarkViewedAsync(InvoiceOverview overview) => Task.FromResult(false);
        public Task<InvoiceOverview> ReadAsync() => Task.FromResult(new InvoiceOverview(Guid.Empty, new(), new(new Dictionary<Guid, Guid>(), new HashSet<Guid>())));
        public Task<InvoiceScan> ScanAsync(Stream source, string name, CancellationToken token) => throw new NotSupportedException();
        public Task SaveAsync(Guid generation, IReadOnlyList<PayableInvoice> invoices, string? mailbox, string? messageId, bool keepSeparate) => throw new NotSupportedException();
        public Task IgnoreAsync(Guid generation, string mailbox, string messageId) => throw new NotSupportedException();
        public Task EditAsync(Guid generation, PayableInvoice previous, PayableInvoice invoice) => throw new NotSupportedException();
        public Task MarkPaidAsync(Guid generation, Guid id) => throw new NotSupportedException();
        public Task LinkBankPaymentAsync(Guid generation, PayableInvoice previous, Guid? transactionId) => throw new NotSupportedException();
        public Task DeletePaidAsync(Guid generation, Guid id) => throw new NotSupportedException();
        public Task SaveProviderAsync(Guid generation, InvoiceProvider provider, InvoiceProvider? previous = null) => throw new NotSupportedException();
        public Task DeleteProviderAsync(Guid generation, InvoiceProvider provider) => throw new NotSupportedException();
        public Task SaveMailSettingsAsync(Guid generation, InvoiceMailSettings settings) => throw new NotSupportedException();
        public Task SaveSenderAsync(Guid generation, InvoiceSender? previous, InvoiceSender sender) => throw new NotSupportedException();
        public Task DeleteSenderAsync(Guid generation, InvoiceSender sender) => throw new NotSupportedException();
        public Task ConnectAsync(Guid generation, string mailbox, Stream source) => throw new NotSupportedException();
        public Task DisconnectAsync(Guid generation) => throw new NotSupportedException();
        public Task<InvoiceSyncStatus> StatusAsync() => Task.FromResult(new InvoiceSyncStatus(false, null, "", ""));
        public Task SyncAsync() => throw new NotSupportedException();
        public Task RecheckAsync(Guid generation, string mailbox, string messageId, CancellationToken token) => throw new NotSupportedException();
        public Task SaveRemindersAsync(Guid generation, InvoiceReminderSettings settings) => throw new NotSupportedException();
        public Task TestReminderAsync() => throw new NotSupportedException();
    }
    private static void WithCultures(Action run)
    {
        var culture = CultureInfo.CurrentCulture; var ui = CultureInfo.CurrentUICulture;
        try { foreach (var name in new[] { "nl-NL", "en-GB" }) { CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name); run(); } }
        finally { CultureInfo.CurrentCulture = culture; CultureInfo.CurrentUICulture = ui; }
    }
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}."); }
    private static void True(bool value) { if (!value) throw new Exception("Assertion failed."); }
}
