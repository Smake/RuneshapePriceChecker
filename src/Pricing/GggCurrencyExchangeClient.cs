using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RuneshapePriceChecker.Contracts;

namespace RuneshapePriceChecker.Pricing;

/// <summary>
/// Fetches real completed-trade prices from GGG's official Path of Exile 2
/// Currency Exchange hourly digests (<c>https://web.poecdn.com/api/currency-exchange/poe2/{hour}</c>)
/// mapped to item names via RePoE (<c>base_items.min.json</c>).
/// Covers newly released runes, Lineage Support Gems, Forgemarks, Soul Cores,
/// and other stackables immediately upon trading, before third-party indexers add them.
/// </summary>
public sealed class GggCurrencyExchangeClient : IPricingSource
{
    private const string ExchangeBaseUrl = "https://web.poecdn.com/api/currency-exchange/poe2";
    private const string BaseItemsUrl = "https://repoe-fork.github.io/poe2/base_items.min.json";

    internal const string ExaltedOrbId = "Metadata/Items/Currency/CurrencyAddModToRare";
    internal const string ChaosOrbId = "Metadata/Items/Currency/CurrencyRerollRare";
    internal const string DivineOrbId = "Metadata/Items/Currency/CurrencyModValues";

    private const int WindowHours = 6;
    private const int MaxLookbackHours = 8;
    private const int CacheRetentionHours = 30;
    private const decimal EnoughUnitsThreshold = 10m;
    private const decimal MinSignificantUnits = 5m;
    private const decimal MinSignificantShare = 0.20m;
    private const decimal MaxAgreementSpread = 3.0m;

    private static readonly TimeSpan BaseItemsRefreshInterval = TimeSpan.FromHours(24);

    private readonly HttpClient _httpClient;
    private readonly ILogger<GggCurrencyExchangeClient> _logger;
    private readonly string? _cacheDir;
    private readonly Func<DateTimeOffset> _clock;

    private IReadOnlyDictionary<string, BaseItemInfo>? _baseItemsMemoryCache;
    private DateTimeOffset _baseItemsLoadedAt = DateTimeOffset.MinValue;

    public GggCurrencyExchangeClient(HttpClient httpClient, ILogger<GggCurrencyExchangeClient> logger)
        : this(httpClient, logger, Path.Combine(AppContext.BaseDirectory, "cache", "cx"), static () => DateTimeOffset.UtcNow)
    {
    }

    internal GggCurrencyExchangeClient(
        HttpClient httpClient,
        ILogger<GggCurrencyExchangeClient> logger,
        string? cacheDir,
        Func<DateTimeOffset>? clock = null)
    {
        _httpClient = httpClient;
        _logger = logger;
        _cacheDir = cacheDir;
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var now = TruncateToHour(_clock().ToUniversalTime());
            for (var back = 1; back <= 3; back++)
            {
                var hourUnix = now.AddHours(-back).ToUnixTimeSeconds();
                var markets = await FetchHourMarketsAsync(hourUnix, cancellationToken).ConfigureAwait(false);
                if (markets is null || markets.Count == 0)
                    continue;

                var leagues = markets
                    .Select(static m => m.League)
                    .Where(static l => !string.IsNullOrWhiteSpace(l))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (leagues.Count > 0)
                    return leagues;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GGG CX: failed to fetch active leagues.");
        }

        return [];
    }

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken cancellationToken)
    {
        var empty = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
            0m, 0m);

        if (string.IsNullOrWhiteSpace(league))
            return empty;

        var baseItems = await LoadBaseItemsAsync(cancellationToken).ConfigureAwait(false);
        if (baseItems.Count == 0)
        {
            _logger.LogWarning("GGG CX: base_items dictionary is empty — skipping Currency Exchange pricing.");
            return empty;
        }

        var now = TruncateToHour(_clock().ToUniversalTime());
        List<List<CxTrade>> hours = [];

        for (var back = 1; back <= MaxLookbackHours && hours.Count < WindowHours; back++)
        {
            var hourUnix = now.AddHours(-back).ToUnixTimeSeconds();
            var markets = await FetchHourMarketsAsync(hourUnix, cancellationToken).ConfigureAwait(false);
            if (markets is null || markets.Count == 0)
                continue;

            List<CxTrade> leagueTrades = [];
            foreach (var market in markets)
            {
                if (!string.Equals(market.League, league, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (market.QtyA <= 0m || market.QtyB <= 0m)
                    continue;

                leagueTrades.Add(new CxTrade(market.ItemA, market.ItemB, market.QtyA, market.QtyB));
            }

            if (leagueTrades.Count > 0)
                hours.Add(leagueTrades);
        }

        PruneOldHourCacheFiles(now);

        if (hours.Count == 0)
        {
            _logger.LogWarning("GGG CX: no published Currency Exchange trades found for league '{League}'.", league);
            return empty;
        }

        var snapshot = BuildSnapshotFromHours(hours, baseItems);
        _logger.LogInformation(
            "GGG CX: priced {Count} items from {Hours} hourly digest(s) for '{League}' (div={Div:F1}c, ex={Ex:F3}c).",
            snapshot.ExactPrices.Count, hours.Count, league, snapshot.DivineOrbChaosValue, snapshot.ExaltedOrbChaosValue);
        return snapshot;
    }

    internal static PricingSnapshot BuildSnapshotFromHours(
        IReadOnlyList<IReadOnlyList<CxTrade>> hoursNewestFirst,
        IReadOnlyDictionary<string, BaseItemInfo> baseItems)
    {
        var pairVolumes = new Dictionary<(string Item, string Base), (decimal ItemUnits, decimal BaseUnits)>();
        var pairDone = new HashSet<(string Item, string Base)>();

        foreach (var hour in hoursNewestFirst)
        {
            var touchedThisHour = new HashSet<(string Item, string Base)>();
            foreach (var trade in hour)
            {
                AccumulateSide(trade.A, trade.B, trade.QtyA, trade.QtyB, pairVolumes, pairDone, touchedThisHour);
                AccumulateSide(trade.B, trade.A, trade.QtyB, trade.QtyA, pairVolumes, pairDone, touchedThisHour);
            }

            foreach (var pair in touchedThisHour)
            {
                if (pairVolumes[pair].ItemUnits >= EnoughUnitsThreshold)
                    _ = pairDone.Add(pair);
            }
        }

        var (divineInChaos, exaltInChaos) = ComputeBaseRatesInChaos(pairVolumes);
        if (divineInChaos <= 0m && exaltInChaos <= 0m)
        {
            return new PricingSnapshot(
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
                0m, 0m);
        }

        var byItem = new Dictionary<string, List<(string BaseId, decimal ItemUnits, decimal ChaosUnitPrice)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var ((itemId, baseId), (itemUnits, baseUnits)) in pairVolumes)
        {
            if (itemUnits <= 0m || baseUnits <= 0m)
                continue;

            var baseToChaos = baseId switch
            {
                ChaosOrbId => 1m,
                ExaltedOrbId => exaltInChaos,
                DivineOrbId => divineInChaos,
                _ => 0m
            };

            if (baseToChaos <= 0m)
                continue;

            var chaosUnitPrice = baseUnits / itemUnits * baseToChaos;
            if (chaosUnitPrice <= 0m)
                continue;

            if (!byItem.TryGetValue(itemId, out var markets))
            {
                markets = [];
                byItem[itemId] = markets;
            }
            markets.Add((baseId, itemUnits, chaosUnitPrice));
        }

        var exactPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var itemQuantities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        decimal currencyMinChaos = 0m;
        decimal currencyMaxChaos = 0m;

        foreach (var (itemId, markets) in byItem)
        {
            if (!baseItems.TryGetValue(itemId, out var info) || string.IsNullOrWhiteSpace(info.Name))
                continue;

            var chaosPrice = SelectItemChaosPrice(markets);
            if (chaosPrice <= 0m)
                continue;

            exactPrices[info.Name] = chaosPrice;

            var totalUnits = markets.Sum(static m => m.ItemUnits);
            var clampedQty = (int)Math.Min(int.MaxValue, Math.Max(0m, Math.Round(totalUnits)));
            itemQuantities[info.Name] = clampedQty;

            if (string.Equals(info.ItemClass, "StackableCurrency", StringComparison.OrdinalIgnoreCase))
            {
                if (currencyMinChaos == 0m || chaosPrice < currencyMinChaos) currencyMinChaos = chaosPrice;
                if (chaosPrice > currencyMaxChaos) currencyMaxChaos = chaosPrice;
            }
        }

        exactPrices["Chaos Orb"] = 1m;
        if (divineInChaos > 0m) exactPrices["Divine Orb"] = divineInChaos;
        if (exaltInChaos > 0m) exactPrices["Exalted Orb"] = exaltInChaos;

        return new PricingSnapshot(
            exactPrices,
            new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
            divineInChaos,
            exaltInChaos,
            currencyMinChaos,
            currencyMaxChaos,
            UniqueItemBaseTypes: null,
            ItemQuantities: itemQuantities);
    }

    private static void AccumulateSide(
        string itemId,
        string baseId,
        decimal itemQty,
        decimal baseQty,
        Dictionary<(string Item, string Base), (decimal ItemUnits, decimal BaseUnits)> pairVolumes,
        HashSet<(string Item, string Base)> pairDone,
        HashSet<(string Item, string Base)> touchedThisHour)
    {
        if (!IsBaseCurrency(baseId) || string.Equals(itemId, baseId, StringComparison.OrdinalIgnoreCase))
            return;
        if (itemQty <= 0m || baseQty <= 0m)
            return;

        var key = (itemId, baseId);
        if (pairDone.Contains(key))
            return;

        if (pairVolumes.TryGetValue(key, out var existing))
            pairVolumes[key] = (existing.ItemUnits + itemQty, existing.BaseUnits + baseQty);
        else
            pairVolumes[key] = (itemQty, baseQty);

        _ = touchedThisHour.Add(key);
    }

    private static bool IsBaseCurrency(string id) =>
        id is ExaltedOrbId or ChaosOrbId or DivineOrbId;

    private static (decimal DivineInChaos, decimal ExaltInChaos) ComputeBaseRatesInChaos(
        Dictionary<(string Item, string Base), (decimal ItemUnits, decimal BaseUnits)> pairVolumes)
    {
        decimal divineInChaos = 0m;
        decimal exaltInChaos = 0m;
        decimal divineInExalt = 0m;

        if (pairVolumes.TryGetValue((DivineOrbId, ChaosOrbId), out var dc) && dc.ItemUnits > 0m)
            divineInChaos = dc.BaseUnits / dc.ItemUnits;

        if (pairVolumes.TryGetValue((ExaltedOrbId, ChaosOrbId), out var ec) && ec.ItemUnits > 0m)
            exaltInChaos = ec.BaseUnits / ec.ItemUnits;

        if (pairVolumes.TryGetValue((DivineOrbId, ExaltedOrbId), out var de) && de.ItemUnits > 0m)
            divineInExalt = de.BaseUnits / de.ItemUnits;

        if (divineInChaos <= 0m && exaltInChaos > 0m && divineInExalt > 0m)
            divineInChaos = divineInExalt * exaltInChaos;

        if (exaltInChaos <= 0m && divineInChaos > 0m && divineInExalt > 0m)
            exaltInChaos = divineInChaos / divineInExalt;

        return (divineInChaos, exaltInChaos);
    }

    private static decimal SelectItemChaosPrice(List<(string BaseId, decimal ItemUnits, decimal ChaosUnitPrice)> markets)
    {
        if (markets.Count == 0)
            return 0m;
        if (markets.Count == 1)
            return markets[0].ChaosUnitPrice;

        var totalUnits = markets.Sum(static m => m.ItemUnits);
        var significant = markets
            .Where(m => m.ItemUnits >= MinSignificantUnits && (totalUnits <= 0m || (m.ItemUnits / totalUnits) >= MinSignificantShare))
            .ToList();

        if (significant.Count == 0)
        {
            return markets.OrderByDescending(static m => m.ItemUnits).First().ChaosUnitPrice;
        }

        if (significant.Count == 1)
            return significant[0].ChaosUnitPrice;

        var minPrice = significant.Min(static m => m.ChaosUnitPrice);
        var maxPrice = significant.Max(static m => m.ChaosUnitPrice);

        if (minPrice > 0m && (maxPrice / minPrice) <= MaxAgreementSpread)
        {
            var weightedSum = significant.Sum(static m => m.ChaosUnitPrice * m.ItemUnits);
            var weightTotal = significant.Sum(static m => m.ItemUnits);
            return weightTotal > 0m ? weightedSum / weightTotal : significant[0].ChaosUnitPrice;
        }

        // Markets disagree sharply (e.g. small Divine bundle vs liquid Exalted/Chaos market):
        // prefer the most liquid Exalted or Chaos market with significant volume.
        var (_, everydayUnits, everydayPrice) = significant
            .Where(static m => m.BaseId is ExaltedOrbId or ChaosOrbId)
            .OrderByDescending(static m => m.ItemUnits)
            .FirstOrDefault();

        if (everydayUnits > 0m)
            return everydayPrice;

        return significant.OrderByDescending(static m => m.ItemUnits).First().ChaosUnitPrice;
    }

    private async Task<List<CxMarketRow>?> FetchHourMarketsAsync(long hourUnix, CancellationToken ct)
    {
        var cachePath = _cacheDir is not null
            ? Path.Combine(_cacheDir, "hours", $"{hourUnix.ToString(CultureInfo.InvariantCulture)}.json.gz")
            : null;

        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                var cachedBytes = await ReadGzipFileAsync(cachePath, ct).ConfigureAwait(false);
                var cachedMarkets = ParseHourDigest(cachedBytes);
                if (cachedMarkets is not null && cachedMarkets.Count > 0)
                    return cachedMarkets;
            }
            catch
            {
                // Re-fetch on corrupted cache entry
            }
        }

        try
        {
            var url = $"{ExchangeBaseUrl}/{hourUnix.ToString(CultureInfo.InvariantCulture)}";
            using var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("GGG CX: HTTP {Status} for hour {Hour}.", (int)response.StatusCode, hourUnix);
                return null;
            }

            var rawBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var markets = ParseHourDigest(rawBytes);
            if (markets is null || markets.Count == 0)
                return null;

            if (cachePath is not null)
                await TryWriteGzipFileAsync(cachePath, rawBytes, ct).ConfigureAwait(false);

            return markets;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GGG CX: failed fetching hour {Hour}.", hourUnix);
            return null;
        }
    }

    private static List<CxMarketRow>? ParseHourDigest(byte[] rawJsonBytes)
    {
        using var doc = JsonDocument.Parse(rawJsonBytes);
        if (!doc.RootElement.TryGetProperty("markets", out var marketsEl) || marketsEl.ValueKind != JsonValueKind.Array)
            return null;

        List<CxMarketRow> rows = [];
        foreach (var m in marketsEl.EnumerateArray())
        {
            if (!m.TryGetProperty("league", out var leagueEl) || leagueEl.ValueKind != JsonValueKind.String)
                continue;
            var league = leagueEl.GetString();
            if (string.IsNullOrWhiteSpace(league))
                continue;

            if (!m.TryGetProperty("market_pair", out var pairEl) || pairEl.ValueKind != JsonValueKind.Array)
                continue;
            if (pairEl.GetArrayLength() != 2)
                continue;

            var itemA = pairEl[0].GetString();
            var itemB = pairEl[1].GetString();
            if (string.IsNullOrWhiteSpace(itemA) || string.IsNullOrWhiteSpace(itemB))
                continue;

            if (!m.TryGetProperty("volume_traded", out var volEl) || volEl.ValueKind != JsonValueKind.Object)
                continue;

            var qtyA = ReadDecimalProperty(volEl, itemA);
            var qtyB = ReadDecimalProperty(volEl, itemB);
            if (qtyA <= 0m || qtyB <= 0m)
                continue;

            rows.Add(new CxMarketRow(league, itemA, itemB, qtyA, qtyB));
        }

        return rows;
    }

    private async Task<IReadOnlyDictionary<string, BaseItemInfo>> LoadBaseItemsAsync(CancellationToken ct)
    {
        var now = _clock();
        if (_baseItemsMemoryCache is not null && (now - _baseItemsLoadedAt) < BaseItemsRefreshInterval)
            return _baseItemsMemoryCache;

        var cachePath = _cacheDir is not null ? Path.Combine(_cacheDir, "base_items.json.gz") : null;
        var shouldDownload = cachePath is null || !File.Exists(cachePath) ||
                             (now.UtcDateTime - File.GetLastWriteTimeUtc(cachePath)) > BaseItemsRefreshInterval;

        if (shouldDownload)
        {
            try
            {
                using var response = await _httpClient.GetAsync(BaseItemsUrl, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var rawBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                    var parsed = ParseBaseItems(rawBytes);
                    if (parsed.Count > 0)
                    {
                        if (cachePath is not null)
                            await TryWriteGzipFileAsync(cachePath, rawBytes, ct).ConfigureAwait(false);
                        _baseItemsMemoryCache = parsed;
                        _baseItemsLoadedAt = now;
                        return parsed;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GGG CX: failed downloading RePoE base_items.min.json — trying local cache.");
            }
        }

        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                var cachedBytes = await ReadGzipFileAsync(cachePath, ct).ConfigureAwait(false);
                var parsed = ParseBaseItems(cachedBytes);
                if (parsed.Count > 0)
                {
                    _baseItemsMemoryCache = parsed;
                    _baseItemsLoadedAt = now;
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GGG CX: failed reading cached base_items.json.gz.");
            }
        }

        return _baseItemsMemoryCache ?? new Dictionary<string, BaseItemInfo>(StringComparer.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, BaseItemInfo> ParseBaseItems(byte[] rawJsonBytes)
    {
        var map = new Dictionary<string, BaseItemInfo>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(rawJsonBytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (!prop.Value.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                continue;
            var name = nameEl.GetString();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var itemClass = prop.Value.TryGetProperty("item_class", out var clsEl) && clsEl.ValueKind == JsonValueKind.String
                ? clsEl.GetString() ?? string.Empty
                : string.Empty;

            map[prop.Name] = new BaseItemInfo(name, itemClass);
        }

        return map;
    }

    private void PruneOldHourCacheFiles(DateTimeOffset nowUtcHour)
    {
        if (_cacheDir is null)
            return;

        try
        {
            var hoursDir = Path.Combine(_cacheDir, "hours");
            if (!Directory.Exists(hoursDir))
                return;

            var cutoff = nowUtcHour.AddHours(-CacheRetentionHours).ToUnixTimeSeconds();
            foreach (var file in Directory.GetFiles(hoursDir, "*.json.gz"))
            {
                var stem = Path.GetFileName(file);
                if (!stem.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
                    continue;
                var tsPart = stem[..^".json.gz".Length];
                if (long.TryParse(tsPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts) && ts < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private static DateTimeOffset TruncateToHour(DateTimeOffset utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);

    private static decimal ReadDecimalProperty(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
            return 0m;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var dec))
            return dec;
        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dec))
            return dec;
        return 0m;
    }

    private static async Task<byte[]> ReadGzipFileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        await gz.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task TryWriteGzipFileAsync(string path, byte[] rawBytes, CancellationToken ct)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                _ = Directory.CreateDirectory(dir);

            var tmp = path + ".tmp";
            await using (var fs = File.Create(tmp))
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                await gz.WriteAsync(rawBytes, ct).ConfigureAwait(false);
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-critical cache write failure
        }
    }

    internal readonly record struct BaseItemInfo(string Name, string ItemClass);
    internal readonly record struct CxTrade(string A, string B, decimal QtyA, decimal QtyB);
    private readonly record struct CxMarketRow(string League, string ItemA, string ItemB, decimal QtyA, decimal QtyB);
}
