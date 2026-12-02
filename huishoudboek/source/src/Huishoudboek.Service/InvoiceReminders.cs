using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

internal sealed class InvoiceReminders(AdministrationCoordinator coordinator, HomeAssistantOptions host, HttpClient http)
{
    private readonly SemaphoreSlim _delivery = new(1, 1);
    private string? _defaultPanel;
    public string Error { get; private set; } = "";

    public async Task ConfigureAsync(Guid generation, InvoiceReminderSettings settings)
    {
        var path = settings.PanelPath.Trim().TrimEnd('/');
        if (!host.Enabled || settings.DaysBefore is < 1 or > 30 || path.Length > 200 || path.Length > 0 &&
            !Regex.IsMatch(path, @"^/(?:app/|hassio/ingress/)?[a-z0-9][a-z0-9_-]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150)))
            throw new InvalidOperationException("Kies 1–30 dagen en gebruik een lokaal Home Assistant-app-pad, bijvoorbeeld /app/local_huishoudboek.");
        await _delivery.WaitAsync();
        try
        {
            Change(generation, data => { data.Reminders = settings with { PanelPath = path }; return true; });
            Error = "";
        }
        finally { _delivery.Release(); }
    }

    public async Task MarkPaidAsync(Guid generation, Guid id)
    {
        await _delivery.WaitAsync();
        try
        {
            Change(generation, data =>
            {
                var index = data.Invoices.FindIndex(i => i.Id == id);
                if (index < 0) throw new InvalidOperationException("De factuur is niet gevonden.");
                if (data.Invoices[index].PaidOn != null) return false;
                data.Invoices[index] = data.Invoices[index] with { PaidOn = DateOnly.FromDateTime(DateTime.Today) };
                return true;
            });
        }
        finally { _delivery.Release(); }
    }

    public async Task EditAsync(Guid generation, PayableInvoice previous, PayableInvoice invoice)
    {
        await _delivery.WaitAsync();
        try
        {
            Change(generation, data =>
            {
                var index = data.Invoices.FindIndex(i => i.Id == invoice.Id && i.PaidOn == null);
                if (index < 0) throw new InvalidOperationException("Alleen een open factuur kan worden gewijzigd.");
                var current = data.Invoices[index];
                if (previous with { IsNew = current.IsNew } != current) throw new AdministrationConflictException();
                data.Invoices[index] = PayableInvoices.Confirm(data, invoice with { PaidOn = null, BankTransactionId = null, DocumentHash = previous.DocumentHash }) with
                { RegisteredOn = previous.RegisteredOn, IsNew = current.IsNew };
                return true;
            });
        }
        finally { _delivery.Release(); }
    }

    public async Task LinkBankPaymentAsync(Guid generation, PayableInvoice previous, Guid? transactionId)
    {
        await _delivery.WaitAsync();
        try
        {
            if (!coordinator.LinkInvoicePayment(generation, previous, transactionId)) throw new AdministrationConflictException();
        }
        finally { _delivery.Release(); }
    }

    public async Task TestAsync()
    {
        if (!host.Enabled) throw new InvalidOperationException("Testmeldingen zijn beschikbaar in de Home Assistant-app.");
        try
        {
            await SendAsync(coordinator.ReadInvoices().Data.Reminders, null, "Testmelding van Huishoudboek. Open Huishoudboek.", "test", CancellationToken.None);
            Error = "";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException or IOException)
        { throw new InvalidOperationException("Home Assistant heeft de testmelding niet bevestigd. Controleer de app en de meldingautomatisering."); }
    }

    public async Task RunAsync(CancellationToken token)
    {
        if (!host.Enabled) return;
        try
        {
            var (generation, data) = coordinator.ReadInvoices();
            if (!data.Reminders.Enabled) return;
            foreach (var id in data.Invoices.Where(i => PayableInvoices.DueReminder(i, data.Reminders, DateOnly.FromDateTime(DateTime.Today)) != null).Select(i => i.Id))
            {
                await _delivery.WaitAsync(token);
                try { await DispatchAsync(generation, id, token); }
                catch (HttpRequestException) { Error = "Home Assistant heeft een factuurherinnering niet bevestigd."; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { Error = "Home Assistant antwoordde niet op tijd op een factuurherinnering."; }
                finally { _delivery.Release(); }
            }
        }
        catch (AdministrationConflictException) { }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        { Error = "Een factuurherinnering kon niet worden verwerkt. Controleer de Home Assistant-verbinding."; }
    }

    private async Task DispatchAsync(Guid generation, Guid id, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var (current, data) = coordinator.ReadInvoices();
        if (generation != current) return;
        var invoice = data.Invoices.SingleOrDefault(i => i.Id == id);
        if (invoice == null || PayableInvoices.DueReminder(invoice, data.Reminders, today) is not { } mark || data.ReminderMarks.Contains(mark)) return;
        // Resolve the link before reserving delivery. A restart after a possible delivery must not dispatch the same reminder twice.
        var panel = await PanelPathAsync(data.Reminders, token);
        Change(generation, state => { state.ReminderMarks.Add(mark); return true; });
        var days = mark.Deadline.DayNumber - today.DayNumber;
        var message = days switch
        {
            0 => "Een factuur vervalt vandaag. Open Huishoudboek.",
            1 => "Een factuur vervalt morgen. Open Huishoudboek.",
            _ => $"Een factuur vervalt over {days} dagen. Open Huishoudboek."
        };
        try
        {
            await SendAsync(data.Reminders with { PanelPath = panel }, invoice.Id, message, mark.OnDueDate ? "due" : "before", token);
            Error = "";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status && (int)status < 500)
        {
            // A definite HTTP rejection did not deliver the event; allow another attempt within the window.
            Change(generation, state => state.ReminderMarks.Remove(mark));
            throw;
        }
    }

    private async Task SendAsync(InvoiceReminderSettings settings, Guid? invoice, string message, string stage, CancellationToken token)
    {
        var panel = await PanelPathAsync(settings, token);
        using var request = Request(HttpMethod.Post, "core/api/events/huishoudboek_invoice_reminder");
        request.Content = JsonContent.Create(new
        {
            message,
            url = panel + "/facturen" + (invoice is { } id ? "/" + id.ToString("D") : ""),
            tag = "huishoudboek-invoice-" + (invoice?.ToString("N") ?? "setup") + "-" + stage
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    private async Task<string> PanelPathAsync(InvoiceReminderSettings settings, CancellationToken token)
    {
        if (settings.PanelPath.Length > 0) return settings.PanelPath;
        if (_defaultPanel != null) return _defaultPanel;
        using var request = Request(HttpMethod.Get, "addons/self/info");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var info = JsonDocument.Parse(await InvoiceAdministration.ReadLimitedAsync(stream, 65536, timeout.Token));
        if (!info.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("slug", out var value) || value.GetString() is not { } slug ||
            !Regex.IsMatch(slug, "^[a-z0-9_][a-z0-9_-]{0,100}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150)))
            throw new InvalidOperationException("Het Home Assistant-app-pad kon niet worden bepaald.");
        return _defaultPanel = "/app/" + slug;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path)
    {
        var token = Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN");
        if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Home Assistant Supervisor heeft geen app-token verstrekt.");
        var request = new HttpRequestMessage(method, "http://supervisor/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private void Change(Guid generation, Func<InvoiceData, bool> change)
    {
        if (!coordinator.UpdateInvoices(generation, change)) throw new AdministrationConflictException();
    }
}

internal sealed class InvoiceReminderWorker(InvoiceReminders reminders) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do { await reminders.RunAsync(stoppingToken); } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
