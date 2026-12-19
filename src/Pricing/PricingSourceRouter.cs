using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RuneshapePriceChecker.Pricing;

public sealed class PricingSourceRouter(
    IServiceProvider serviceProvider,
    IOptionsMonitor<PricingCacheOptions> options,
    ILogger<PricingSourceRouter>? logger = null) : IPricingSource
{
    private IPricingSource Current
    {
        get
        {
            var source = options.CurrentValue.PricingSource;
            if (IsGggCurrencyExchange(source))
            {
                var cx = serviceProvider.GetService<GggCurrencyExchangeClient>();
                if (cx is not null)
                {
                    logger?.LogDebug("Pricing source resolved: ggg");
                    return cx;
                }
            }

            var isPoe2Scout = string.Equals(source, "poe2scout", StringComparison.OrdinalIgnoreCase);
            logger?.LogDebug("Pricing source resolved: {Source}", isPoe2Scout ? "poe2scout" : "poe.ninja");
            return isPoe2Scout
                ? serviceProvider.GetRequiredService<Poe2ScoutClient>()
                : serviceProvider.GetRequiredService<PoeNinjaClient>();
        }
    }

    private static bool IsGggCurrencyExchange(string? source) =>
        string.Equals(source, "ggg", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "currency-exchange", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken cancellationToken)
    {
        logger?.LogTrace("FetchLeaguesAsync via {Source}", options.CurrentValue.PricingSource);
        return Current.FetchLeaguesAsync(cancellationToken);
    }

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken cancellationToken)
    {
        var source = options.CurrentValue.PricingSource;
        logger?.LogDebug("FetchPricesAsync: league={League}, source={Source}", league, source);

        if (IsGggCurrencyExchange(source))
        {
            var primary = Current;
            try
            {
                var singleResult = await primary.FetchPricesAsync(league, cancellationToken).ConfigureAwait(false);
                logger?.LogDebug("FetchPricesAsync completed for {Source} (league={League})", source, league);
                return singleResult with { Source = "ggg" };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger?.LogError(ex, "FetchPricesAsync failed for {Source} (league={League}): {Context}",
                    source, league, ErrorContext.FromException(ex));
                throw;
            }
        }

        var preferredIsScout = string.Equals(source, "poe2scout", StringComparison.OrdinalIgnoreCase);
        var preferredName = preferredIsScout ? "poe2scout" : "poe.ninja";
        var alternateName = preferredIsScout ? "poe.ninja" : "poe2scout";
        var preferred = preferredIsScout
            ? (IPricingSource)serviceProvider.GetRequiredService<Poe2ScoutClient>()
            : serviceProvider.GetRequiredService<PoeNinjaClient>();
        var alternate = preferredIsScout
            ? (IPricingSource)serviceProvider.GetRequiredService<PoeNinjaClient>()
            : serviceProvider.GetRequiredService<Poe2ScoutClient>();

        var cxFallback = options.CurrentValue.EnableCurrencyExchangeFallback
            ? serviceProvider.GetService<GggCurrencyExchangeClient>()
            : null;
        var cxTask = cxFallback is not null
            ? SafeFetchFallbackAsync(cxFallback, league, cancellationToken)
            : null;

        var activeSource = preferredName;
        var primarySnapshot = await TryFetchAsync(preferred, preferredName, league, cancellationToken).ConfigureAwait(false);
        if (primarySnapshot is null)
        {
            logger?.LogWarning("Pricing source {Source} failed; trying {Alternate} for league {League}.", preferredName, alternateName, league);
            activeSource = alternateName;
            primarySnapshot = await TryFetchAsync(alternate, alternateName, league, cancellationToken).ConfigureAwait(false);
        }

        if (primarySnapshot is null)
        {
            if (cxTask is not null)
            {
                try { _ = await cxTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            }
            throw new InvalidOperationException($"Both pricing sources failed for league '{league}'.");
        }

        primarySnapshot = primarySnapshot with { Source = activeSource };

        if (cxTask is null)
            return primarySnapshot;

        var cxSnapshot = await cxTask.ConfigureAwait(false);
        var merged = cxSnapshot is not null && cxSnapshot.ExactPrices.Count > 0
            ? MergeWithFallback(primarySnapshot, cxSnapshot, out var addedCount)
            : MergeNoOp(primarySnapshot, out addedCount);

        if (addedCount > 0)
        {
            logger?.LogInformation(
                "PricingSourceRouter: merged {Added} additional item prices from GGG Currency Exchange into {Source} snapshot.",
                addedCount, activeSource);
        }

        return merged;
    }

    private async Task<PricingSnapshot?> TryFetchAsync(IPricingSource source, string name, string league, CancellationToken cancellationToken)
    {
        try
        {
            var result = await source.FetchPricesAsync(league, cancellationToken).ConfigureAwait(false);
            if (result.HasFetchFailures || (result.ExactPrices.Count == 0 && result.UniqueCategoryRanges.Count == 0))
            {
                logger?.LogWarning("Pricing source {Source} returned incomplete or empty data for league {League}.", name, league);
                return null;
            }
            logger?.LogDebug("FetchPricesAsync completed for {Source} (league={League})", name, league);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger?.LogError(ex, "FetchPricesAsync failed for {Source} (league={League}): {Context}",
                name, league, ErrorContext.FromException(ex));
            return null;
        }
    }

    private async Task<PricingSnapshot?> SafeFetchFallbackAsync(
        GggCurrencyExchangeClient cxClient,
        string league,
        CancellationToken cancellationToken)
    {
        try
        {
            return await cxClient.FetchPricesAsync(league, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "GGG Currency Exchange fallback fetch failed — continuing with primary pricing source only.");
            return null;
        }
    }

    private static PricingSnapshot MergeNoOp(PricingSnapshot primary, out int addedCount)
    {
        addedCount = 0;
        return primary;
    }

    public static PricingSnapshot MergeWithFallback(
        PricingSnapshot primary,
        PricingSnapshot fallback,
        out int addedCount)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(fallback);
        addedCount = 0;

        var mergedPrices = new Dictionary<string, decimal>(primary.ExactPrices, StringComparer.OrdinalIgnoreCase);
        var normalizedExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in primary.ExactPrices.Keys)
        {
            var norm = InMemoryPricingCache.Normalize(key);
            if (!string.IsNullOrWhiteSpace(norm))
                _ = normalizedExisting.Add(norm);
        }

        var mergedQuantities = primary.ItemQuantities is not null
            ? new Dictionary<string, int>(primary.ItemQuantities, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, chaosPrice) in fallback.ExactPrices)
        {
            if (chaosPrice <= 0m)
                continue;

            var norm = InMemoryPricingCache.Normalize(name);
            if (string.IsNullOrWhiteSpace(norm) || normalizedExisting.Contains(norm) || mergedPrices.ContainsKey(name))
                continue;

            mergedPrices[name] = chaosPrice;
            _ = normalizedExisting.Add(norm);
            addedCount++;

            if (fallback.ItemQuantities is not null && fallback.ItemQuantities.TryGetValue(name, out var qty))
                mergedQuantities[name] = qty;
        }

        var divineChaos = primary.DivineOrbChaosValue > 0m ? primary.DivineOrbChaosValue : fallback.DivineOrbChaosValue;
        var exaltChaos = primary.ExaltedOrbChaosValue > 0m ? primary.ExaltedOrbChaosValue : fallback.ExaltedOrbChaosValue;
        var currencyMin = primary.CurrencyMinChaos > 0m ? primary.CurrencyMinChaos : fallback.CurrencyMinChaos;
        var currencyMax = primary.CurrencyMaxChaos > 0m ? primary.CurrencyMaxChaos : fallback.CurrencyMaxChaos;

        return new PricingSnapshot(
            mergedPrices,
            primary.UniqueCategoryRanges,
            divineChaos,
            exaltChaos,
            currencyMin,
            currencyMax,
            primary.UniqueItemBaseTypes,
            mergedQuantities,
            primary.HasFetchFailures,
            primary.Source);
    }
}
