using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Huishoudboek.Web;

public enum ToolbarPeriod { None, Month, Year, Today, Independent, History }

public static class UiNavigation
{
    internal const string RecurringViewParameter = "weergave";
    internal const string RecurringPlansView = "planningen";
    internal const string RecurringPlansPath = "vaste-posten?" + RecurringViewParameter + "=" + RecurringPlansView;
    internal static bool IsRecurringPlans(string? view) => string.Equals(view, RecurringPlansView, StringComparison.OrdinalIgnoreCase);

    public static DateOnly ActualThrough(DateOnly end)
    { var today = DateOnly.FromDateTime(DateTime.Today); return end < today ? end : today; }
    public static ToolbarPeriod Period(string relativePath)
    {
        var parts = relativePath.Split('#', 2)[0].Split('?', 2);
        return parts[0].Trim('/') switch
        {
            "vaste-posten" when parts.Length == 2 && QueryHelpers.ParseQuery(parts[1]).TryGetValue(RecurringViewParameter, out var view)
                && IsRecurringPlans(view.FirstOrDefault()) => ToolbarPeriod.None,
            "" or "maand" or "budgetten" or "vaste-posten" or "vooruitblik" => ToolbarPeriod.Month,
            "jaar" => ToolbarPeriod.Year,
            "rekeningen" or "beleggingen" or "hypotheek" or "weekcontrole" or "abonnementen" => ToolbarPeriod.Today,
            "transacties" or "categorietrends" or "kalender" => ToolbarPeriod.Independent,
            "inzichten" => ToolbarPeriod.History,
            _ => ToolbarPeriod.None
        };
    }

    // Relative links remain inside the Home Assistant ingress base path.
    public static string Transactions(Guid? category = null, Guid? account = null, DateOnly? from = null,
        DateOnly? through = null, Guid? transaction = null, Guid? owner = null)
    {
        var query = new List<string> { "allDates=true" };
        void Add(string key, string? value) { if (value != null) query.Add(key + "=" + Uri.EscapeDataString(value)); }
        Add("categorie", category?.ToString("D")); Add("account", account?.ToString("D"));
        Add("from", from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("through", through?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("transaction", transaction?.ToString("D")); Add("owner", owner?.ToString("D"));
        return "transacties?" + string.Join("&", query);
    }
}
