using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Web;

public sealed record CryptoImportDraft(Guid Id, CryptoImportReview Review);

public interface ICryptoAdministration
{
    Task<bool> EnabledAsync();
    Task SetEnabledAsync(bool enabled);
    Task<CryptoSyncSettings> SyncSettingsAsync();
    Task<CryptoSyncSettings> SetSyncEnabledAsync(bool enabled);
    Task<CryptoCatalog?> CatalogAsync();
    Task<CryptoTrendSnapshot?> TrendAsync(CryptoSeries series);
    Task<CryptoImportDraft> ReviewAsync(CryptoSeries series, Stream source, CancellationToken token);
    Task<int> ImportAsync(Guid id);
    Task<CryptoRun> RunAsync(CryptoReplayRequest request);
    Task<CryptoRun> ReadRunAsync(Guid id);
}
