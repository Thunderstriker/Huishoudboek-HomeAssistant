using Huishoudboek.Core;
using Huishoudboek.Infrastructure;

namespace Huishoudboek.Service;

public sealed partial class AdministrationCoordinator
{
    private string _cryptoRevision = NewRevision();
    private string _cryptoSyncGeneration = NewRevision();

    internal bool CryptoEnabled()
    {
        lock (_gate) return _store.CryptoEnabled();
    }

    internal void SetCryptoEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_store.CryptoEnabled() == enabled) return;
            _store.SetCryptoEnabled(enabled);
            _cryptoRevision = NewRevision();
            _cryptoSyncGeneration = NewRevision();
        }
    }

    internal (string Revision, CryptoImportReview Review) ReviewCrypto(CryptoSeries series, CryptoCsvFile file)
    {
        lock (_gate) return (_cryptoRevision, _store.ReviewCrypto(series, file));
    }

    internal int ImportCrypto(string revision, CryptoSeries series, CryptoCsvFile file)
    {
        lock (_gate)
        {
            if (revision != _cryptoRevision) throw new AdministrationConflictException();
            var count = _store.ImportCrypto(series, file);
            if (count > 0) _cryptoRevision = NewRevision();
            return count;
        }
    }

    internal CryptoCatalog? ReadCryptoCatalog()
    {
        lock (_gate) return _store.CryptoEnabled() ? _store.ReadCryptoCatalog() : null;
    }

    internal CryptoRun RunCrypto(CryptoReplayRequest request, DateTimeOffset now)
    {
        lock (_gate) return _store.RunCrypto(request, now);
    }

    internal CryptoTrendSnapshot? ReadCryptoTrend(CryptoSeries series)
    {
        lock (_gate) return _store.ReadCryptoTrend(series);
    }

    internal CryptoRun ReadCryptoRun(Guid id)
    {
        lock (_gate) return _store.ReadCryptoRun(id);
    }

    internal CryptoSyncSettings ReadCryptoSyncSettings()
    {
        lock (_gate) return _store.ReadCryptoSyncSettings();
    }

    internal CryptoSyncSettings SetCryptoSyncEnabled(bool enabled)
    {
        lock (_gate)
        {
            var current = _store.ReadCryptoSyncSettings();
            if (current.AutomaticEnabled == enabled) return current;
            _store.SetCryptoSyncEnabled(enabled);
            _cryptoSyncGeneration = NewRevision();
            return _store.ReadCryptoSyncSettings();
        }
    }

    internal (string Generation, CryptoSyncPlan Plan)? PlanCryptoSync(CryptoSeries series, DateTimeOffset now, DateOnly lastClosed)
    {
        lock (_gate) return _store.PlanCryptoSync(series, now, lastClosed) is { } plan ? (_cryptoSyncGeneration, plan) : null;
    }

    internal bool CryptoSyncCurrent(string generation)
    {
        lock (_gate) return generation == _cryptoSyncGeneration;
    }

    internal void CompleteCryptoSync(string generation, CryptoSyncPlan plan, IReadOnlyList<CryptoCandle> bars, DateTimeOffset now,
        DateTimeOffset nextDaily, CryptoSyncStatus? failure, DateTimeOffset? retryAfter)
    {
        lock (_gate)
        {
            if (generation != _cryptoSyncGeneration) return; // A toggle or restore superseded this in-flight fetch.
            if (_store.CompleteCryptoSync(plan, bars, now, nextDaily, failure, retryAfter) > 0) _cryptoRevision = NewRevision();
        }
    }
}
