using System.Globalization;
using Huishoudboek.Core;

namespace Huishoudboek.Web;

internal static class CryptoDisplay
{
    public static string Date(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
    public static string Price(decimal? amount) => amount is { } value ? value.ToString("0.00######", UiCulture.Culture) + " USD" : "—";
    public static string Ratio(decimal? ratio) => ratio is { } value ? value.ToString("0.00", UiCulture.Culture) + "×" : "—";
    public static string Percent(decimal? ratio) => ratio?.ToString("P2", UiCulture.Culture) ?? "—";
    public static string EvidenceValue(CryptoEvidence evidence) => evidence.Kind switch
    {
        CryptoEvidenceKind.DailyBreak or CryptoEvidenceKind.RangeBreak => Price(evidence.Value),
        CryptoEvidenceKind.Volume or CryptoEvidenceKind.Volatility => Ratio(evidence.Value),
        _ => Percent(evidence.Value)
    };
}
