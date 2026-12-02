using System.Text;
using Huishoudboek.Core;
using Huishoudboek.Infrastructure;
using Huishoudboek.Web;
using Microsoft.AspNetCore.Components.Authorization;

namespace Huishoudboek.Service;

public sealed class CryptoAdministration(AdministrationCoordinator coordinator, AuthenticationStateProvider authentication,
    WebsiteSessions sessions) : ICryptoAdministration
{
    private sealed record Draft(Guid Id, DateTimeOffset Expires, string Revision, CryptoSeries Series, CryptoCsvFile File);
    private Draft? _draft;

    private async Task AuthorizeAsync()
    {
        if (!sessions.Valid((await authentication.GetAuthenticationStateAsync()).User)) throw new UnauthorizedAccessException();
    }

    private void RequireEnabled()
    {
        if (!coordinator.CryptoEnabled()) throw new InvalidOperationException(UiCulture.Text("CryptoDisabled"));
    }

    public async Task<bool> EnabledAsync()
    {
        await AuthorizeAsync();
        return coordinator.CryptoEnabled();
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        await AuthorizeAsync();
        coordinator.SetCryptoEnabled(enabled);
        _draft = null;
    }

    public async Task<CryptoSyncSettings> SyncSettingsAsync()
    {
        await AuthorizeAsync();
        return coordinator.ReadCryptoSyncSettings();
    }

    public async Task<CryptoSyncSettings> SetSyncEnabledAsync(bool enabled)
    {
        await AuthorizeAsync();
        if (enabled) RequireEnabled();
        return coordinator.SetCryptoSyncEnabled(enabled);
    }

    public async Task<CryptoCatalog?> CatalogAsync()
    {
        await AuthorizeAsync();
        return await Task.Run(coordinator.ReadCryptoCatalog);
    }

    public async Task<CryptoImportDraft> ReviewAsync(CryptoSeries series, Stream source, CancellationToken token)
    {
        await AuthorizeAsync();
        RequireEnabled();
        _draft = null;
        var clean = series with { Source = series.Source.Trim().ToLowerInvariant() };
        if (!CryptoSeries.ValidManualSource(clean.Source) || !Enum.IsDefined(clean.Pair))
            throw new InvalidDataException(UiCulture.Text("CryptoSourceInvalid"));
        CryptoCsvFile file;
        try { file = await CryptoCsv.ReadAsync(source, DateOnly.FromDateTime(DateTime.UtcNow), token); }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
        { throw new InvalidDataException(UiCulture.Text("CryptoCsvInvalid"), ex); }
        await AuthorizeAsync();
        token.ThrowIfCancellationRequested();
        var (revision, review) = await Task.Run(() => coordinator.ReviewCrypto(clean, file), token);
        var draft = new Draft(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(15), revision, clean, file);
        _draft = draft;
        return new(draft.Id, review);
    }

    public async Task<int> ImportAsync(Guid id)
    {
        await AuthorizeAsync();
        RequireEnabled();
        if (_draft is not { } draft || draft.Id != id || draft.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException(UiCulture.Text("CryptoReviewExpired"));
        _draft = null;
        return await Task.Run(() => coordinator.ImportCrypto(draft.Revision, draft.Series, draft.File));
    }

    public async Task<CryptoRun> RunAsync(CryptoReplayRequest request)
    {
        await AuthorizeAsync();
        RequireEnabled();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (!CryptoSeries.ValidSource(request.Series.Source) || !Enum.IsDefined(request.Series.Pair) ||
            request.From < CryptoMarket.Earliest || request.Through < CryptoMarket.Earliest || request.From >= today || request.Through >= today)
            throw new InvalidDataException(UiCulture.Text("CryptoWindowInvalid"));
        try { return await Task.Run(() => coordinator.RunCrypto(request, now)); }
        catch (ArgumentException) { throw new InvalidDataException(UiCulture.Text("CryptoWindowInvalid")); }
    }

    public async Task<CryptoRun> ReadRunAsync(Guid id)
    {
        await AuthorizeAsync();
        RequireEnabled();
        return await Task.Run(() => coordinator.ReadCryptoRun(id));
    }

    public async Task<CryptoTrendSnapshot?> TrendAsync(CryptoSeries series)
    {
        await AuthorizeAsync();
        RequireEnabled();
        if (!CryptoSeries.ValidSource(series.Source) || !Enum.IsDefined(series.Pair))
            throw new InvalidDataException(UiCulture.Text("CryptoSourceInvalid"));
        return await Task.Run(() => coordinator.ReadCryptoTrend(series));
    }
}
