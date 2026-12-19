using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.Configuration;

namespace RuneshapePriceChecker.Pricing;

/// <summary>
/// Non-blocking fallback pricing client backed by the official PoE 2 Trade API
/// (<c>https://www.pathofexile.com/api/trade2</c>).
/// Works anonymously out of the box (and optionally attaches <see cref="PricingCacheOptions.PoeSessionId"/>
/// if provided for higher account quotas). Prices non-exchange items such as Runeforged Skill/Support Gems
/// (including level-specific <c>Skill Level 20: ...</c> rows) with disk caching and strict rate-limit compliance.
/// </summary>
public sealed class Trade2FallbackClient : IDisposable
{
    private const string TradeApiBase = "https://www.pathofexile.com/api/trade2";
    private const string TradeItemsUrl = "https://www.pathofexile.com/api/trade2/data/items";
    private const string AllowedCookieHost = "www.pathofexile.com";
    private const int MaxFetchIds = 10;

    private static readonly TimeSpan FoundTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan MissTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ItemsCatalogRefreshInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultMinRequestSpacing = TimeSpan.FromMilliseconds(1000);

    // Matches:
    //   "Skill Level 20: Conductive Runes" / "Skill Level 20 Conductive Runes"
    //   "Support Level 20: ..." / "Skill: Conductive Runes" / "Support: Concussive Runes"
    //   "Skill Conductive Runes" / "Support Concussive Runes"
    private static readonly Regex SkillOrSupportPrefixPattern = new(
        @"^(?:Skill|Support)\s*(?:(?:Level|Lv\.?)\s*(?<level>\d+))?\s*[:;\.]?\s+(?<name>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingLevelPattern = new(
        @"\s*\(?\s*(?:Level|Lv\.?)\s*(?<level>\d+)\s*\)?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ValidQueryCharsPattern = new(@"^[\p{L}\p{N}\s'\-,]+$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> TradeCurrencySlugToName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chaos"] = "Chaos Orb",
        ["exalted"] = "Exalted Orb",
        ["exalt"] = "Exalted Orb",
        ["divine"] = "Divine Orb",
        ["div"] = "Divine Orb",
        ["chance"] = "Orb of Chance",
        ["alch"] = "Orb of Alchemy",
        ["regal"] = "Regal Orb",
        ["vaal"] = "Vaal Orb",
        ["annul"] = "Orb of Annulment",
        ["aug"] = "Orb of Augmentation",
        ["transmute"] = "Orb of Transmutation",
        ["gcp"] = "Gemcutter's Prism",
        ["mirror"] = "Mirror of Kalandra",
        ["artificers"] = "Artificer's Orb",
        ["whetstone"] = "Blacksmith's Whetstone",
        ["scrap"] = "Armourer's Scrap",
        ["etcher"] = "Arcanist's Etcher",
        ["bauble"] = "Glassblower's Bauble",
        ["wisdom"] = "Scroll of Wisdom",
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<PricingCacheOptions> _pricingOptions;
    private readonly ILogger<Trade2FallbackClient> _logger;
    private readonly string? _cacheDir;
    private readonly TimeSpan _minRequestSpacing;
    private readonly Func<DateTimeOffset> _clock;

    private readonly ConcurrentDictionary<string, CachedQuote> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<LookupWorkItem> _queue;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;
    private readonly SemaphoreSlim _catalogLock = new(1, 1);

    private IReadOnlyDictionary<string, string>? _canonicalTypes;
    private DateTimeOffset _catalogLoadedAt = DateTimeOffset.MinValue;
    private string? _diskLoadedLeague;
    private long _nextAllowedRequestTicks;

    public event Action? PriceResolved;

    public bool IsEnabled => _pricingOptions.CurrentValue.EnableTrade2Fallback;

    public Trade2FallbackClient(
        HttpClient httpClient,
        IOptionsMonitor<PricingCacheOptions> pricingOptions,
        ILogger<Trade2FallbackClient> logger)
        : this(
            httpClient,
            pricingOptions,
            logger,
            Path.Combine(AppContext.BaseDirectory, "cache", "trade2"),
            DefaultMinRequestSpacing,
            static () => DateTimeOffset.UtcNow)
    {
    }

    internal Trade2FallbackClient(
        HttpClient httpClient,
        IOptionsMonitor<PricingCacheOptions> pricingOptions,
        ILogger<Trade2FallbackClient> logger,
        TimeSpan minRequestSpacing,
        Func<DateTimeOffset>? clock = null,
        string? cacheDir = null)
        : this(httpClient, pricingOptions, logger, cacheDir, minRequestSpacing, clock)
    {
    }

    private Trade2FallbackClient(
        HttpClient httpClient,
        IOptionsMonitor<PricingCacheOptions> pricingOptions,
        ILogger<Trade2FallbackClient> logger,
        string? cacheDir,
        TimeSpan minRequestSpacing,
        Func<DateTimeOffset>? clock)
    {
        _httpClient = httpClient;
        _pricingOptions = pricingOptions;
        _logger = logger;
        _cacheDir = cacheDir;
        _minRequestSpacing = minRequestSpacing;
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);

        _queue = Channel.CreateBounded<LookupWorkItem>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _workerTask = Task.Run(ProcessQueueAsync);
    }

    public bool TryGetCachedPrice(string itemName, out decimal chaosPrice, out int listingCount)
    {
        chaosPrice = 0m;
        listingCount = 0;

        if (!TryParseTradeQuery(itemName, out var query))
            return false;

        var league = _pricingOptions.CurrentValue.League;
        if (string.IsNullOrWhiteSpace(league))
            return false;

        EnsureDiskCacheLoaded(league);

        var key = BuildCacheKey(league, query.QueryType, query.GemLevel);
        if (_cache.TryGetValue(key, out var entry) && entry.ExpiresAt > _clock() && entry.ChaosPrice > 0m)
        {
            chaosPrice = entry.ChaosPrice;
            listingCount = entry.ListingCount;
            return true;
        }

        return false;
    }

    public bool IsLookupPending(string itemName)
    {
        if (!IsEnabled || !TryParseTradeQuery(itemName, out var query))
            return false;

        var league = _pricingOptions.CurrentValue.League;
        if (string.IsNullOrWhiteSpace(league))
            return false;

        var key = BuildCacheKey(league, query.QueryType, query.GemLevel);
        return _inFlight.ContainsKey(key);
    }

    public bool QueueLookupIfEligible(
        string itemName,
        Func<string, decimal> resolveCurrencyChaosValue)
    {
        if (!IsEnabled)
            return false;

        if (!TryParseTradeQuery(itemName, out var query))
            return false;

        var league = _pricingOptions.CurrentValue.League;
        if (string.IsNullOrWhiteSpace(league))
            return false;

        EnsureDiskCacheLoaded(league);

        var key = BuildCacheKey(league, query.QueryType, query.GemLevel);
        if (_cache.TryGetValue(key, out var existing) && existing.ExpiresAt > _clock())
            return false;

        if (!_inFlight.TryAdd(key, 0))
            return true;

        var work = new LookupWorkItem(key, league, query.QueryType, query.GemLevel, resolveCurrencyChaosValue);
        if (!_queue.Writer.TryWrite(work))
        {
            _ = _inFlight.TryRemove(key, out _);
            return false;
        }

        return true;
    }

    internal static bool TryParseTradeQuery(string? rawName, out ParsedTradeQuery parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var working = rawName.Trim();
        int? gemLevel = null;

        // First strip trailing "(Level 20)" / "Level 20" if present
        var trailingMatch = TrailingLevelPattern.Match(working);
        if (trailingMatch.Success)
        {
            if (int.TryParse(trailingMatch.Groups["level"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv) && lv is > 0 and <= 40)
                gemLevel = lv;
            working = TrailingLevelPattern.Replace(working, string.Empty).Trim();
        }

        // Next handle Runeshape prefixes:
        // "Skill Level 20: Conductive Runes", "Skill Level 20 Conductive Runes",
        // "Support: Concussive Runes", "Skill: Repulsion", "Support Concussive Runes"
        var prefixMatch = SkillOrSupportPrefixPattern.Match(working);
        if (prefixMatch.Success)
        {
            var levelGroup = prefixMatch.Groups["level"];
            if (levelGroup.Success &&
                int.TryParse(levelGroup.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv) &&
                lv is > 0 and <= 40)
            {
                gemLevel = lv;
            }

            working = prefixMatch.Groups["name"].Value.Trim();
        }

        // Clean stray leading punctuation/colons from OCR
        working = working.Trim(' ', ':', ';', '.', '-', '|');

        if (working.Length is < 4 or > 80)
            return false;

        if (working.StartsWith("Unique ", StringComparison.OrdinalIgnoreCase) ||
            working.Equals("Unique", StringComparison.OrdinalIgnoreCase) ||
            working.Equals("Random Currency", StringComparison.OrdinalIgnoreCase) ||
            working.Equals("Verisium Pile", StringComparison.OrdinalIgnoreCase) ||
            working.Equals("Rare Unique Item", StringComparison.OrdinalIgnoreCase) ||
            working.Equals("Very Rare Unique Item", StringComparison.OrdinalIgnoreCase) ||
            working.StartsWith("Uncut ", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!ValidQueryCharsPattern.IsMatch(working))
            return false;

        var hasLetter = false;
        foreach (var c in working)
        {
            if (char.IsLetter(c))
            {
                hasLetter = true;
                break;
            }
        }

        if (!hasLetter)
            return false;

        parsed = new ParsedTradeQuery(working, gemLevel);
        return true;
    }

    internal static bool TryNormalizeEligibleQueryType(string? rawName, out string queryType)
    {
        if (TryParseTradeQuery(rawName, out var parsed))
        {
            queryType = parsed.QueryType;
            return true;
        }

        queryType = string.Empty;
        return false;
    }

    internal async Task<(decimal ChaosPrice, int TotalListings)?> QueryPriceAsync(
        string league,
        string queryType,
        int? gemLevel,
        Func<string, decimal> resolveCurrencyChaosValue,
        CancellationToken ct)
    {
        var outcome = await QueryPriceOutcomeAsync(league, queryType, gemLevel, resolveCurrencyChaosValue, ct).ConfigureAwait(false);
        return outcome.ChaosPrice > 0m ? (outcome.ChaosPrice, outcome.TotalListings) : null;
    }

    private async Task<QueryOutcome> QueryPriceOutcomeAsync(
        string league,
        string queryType,
        int? gemLevel,
        Func<string, decimal> resolveCurrencyChaosValue,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(league) || string.IsNullOrWhiteSpace(queryType))
            return QueryOutcome.Miss;

        var canonicalType = await ResolveCanonicalTypeAsync(queryType, ct).ConfigureAwait(false);
        if (canonicalType is null)
        {
            _logger.LogDebug("Trade2 fallback: skipping unknown item type '{Item}' (not in trade2/data/items).", queryType);
            return QueryOutcome.Miss;
        }

        var sessionId = _pricingOptions.CurrentValue.PoeSessionId?.Trim();

        // 1. Instant Buyout ("securable") priced in Exalted or Divine Orbs.
        // GGG's default "Exalted Orb Equivalent" (price.option = null) currently mis-sorts
        // Chance/Chaos listings ahead of cheaper Exalted listings (e.g. 1 chance ~= 4.8ex before 1ex).
        var search = await SearchAsync(league, canonicalType, gemLevel, "securable", "exalted_divine", sessionId, ct).ConfigureAwait(false);
        if (search.RateLimited)
            return QueryOutcome.RateLimitedResult;
        if (search.Failed)
            return QueryOutcome.Miss;

        // 2. Fallback: Instant Buyout in any currency (for items listed only in Chaos/Vaal/Mirror/etc.)
        if (search.Ids.Count == 0)
        {
            search = await SearchAsync(league, canonicalType, gemLevel, "securable", priceOption: null, sessionId, ct).ConfigureAwait(false);
            if (search.RateLimited)
                return QueryOutcome.RateLimitedResult;
            if (search.Failed)
                return QueryOutcome.Miss;
        }

        // 3. Fallback: Any available/online listing (in-person trade)
        if (search.Ids.Count == 0)
        {
            search = await SearchAsync(league, canonicalType, gemLevel, "available", priceOption: null, sessionId, ct).ConfigureAwait(false);
            if (search.RateLimited)
                return QueryOutcome.RateLimitedResult;
            if (search.Failed || search.Ids.Count == 0)
                return QueryOutcome.Miss;
        }

        var idsToFetch = search.Ids.Take(MaxFetchIds).ToArray();
        var fetched = await FetchPricesAsync(search.SearchId!, idsToFetch, sessionId, resolveCurrencyChaosValue, ct).ConfigureAwait(false);
        if (fetched.RateLimited)
            return QueryOutcome.RateLimitedResult;
        if (fetched.ChaosPrices.Count == 0)
            return QueryOutcome.Miss;

        var robustChaos = ComputeRobustChaosPrice(fetched.ChaosPrices);
        if (robustChaos <= 0m)
            return QueryOutcome.Miss;

        return new QueryOutcome(robustChaos, search.Total, RateLimited: false);
    }

    internal static decimal ComputeRobustChaosPrice(IReadOnlyList<decimal> chaosPrices)
    {
        if (chaosPrices.Count == 0)
            return 0m;

        var sorted = chaosPrices.Where(static p => p > 0m).OrderBy(static p => p).ToArray();
        if (sorted.Length == 0)
            return 0m;

        // Drop the single lowest listing when >= 4 listings exist to reduce price-fixing bias
        var slice = sorted.Length >= 4
            ? sorted.Skip(1).Take(6).ToArray()
            : sorted;

        var mid = slice.Length / 2;
        return slice.Length % 2 == 1
            ? slice[mid]
            : (slice[mid - 1] + slice[mid]) / 2m;
    }

    internal static decimal ConvertListingPriceToChaos(
        decimal amount,
        string? currencySlug,
        Func<string, decimal> resolveCurrencyChaosValue)
    {
        if (amount <= 0m || string.IsNullOrWhiteSpace(currencySlug))
            return 0m;

        var slug = currencySlug.Trim();
        if (string.Equals(slug, "chaos", StringComparison.OrdinalIgnoreCase))
            return amount;

        var unitChaos = 0m;
        if (TradeCurrencySlugToName.TryGetValue(slug, out var fullCurrencyName))
            unitChaos = resolveCurrencyChaosValue(fullCurrencyName);

        if (unitChaos <= 0m)
            unitChaos = resolveCurrencyChaosValue(slug);

        return unitChaos > 0m ? amount * unitChaos : 0m;
    }

    private async Task<string?> ResolveCanonicalTypeAsync(string queryType, CancellationToken ct)
    {
        var catalog = await LoadCanonicalTypesAsync(ct).ConfigureAwait(false);
        if (catalog.Count == 0)
        {
            // Catalog unavailable (offline or mocked test): allow raw queryType through
            return queryType;
        }

        if (catalog.TryGetValue(queryType, out var exact))
            return exact;

        var normalized = InMemoryPricingCache.Normalize(queryType);
        if (!string.IsNullOrWhiteSpace(normalized) && catalog.TryGetValue(normalized, out var normExact))
            return normExact;

        // Allow 1-character OCR typo correction against known Trade2 item types
        if (normalized.Length >= 7)
        {
            string? best = null;
            var matches = 0;
            foreach (var (key, canonical) in catalog)
            {
                if (key.Length < 7 || Math.Abs(key.Length - normalized.Length) > 1)
                    continue;
                if (StrComp.GetEditDistance(normalized, key, 1) == 1)
                {
                    if (best is not null && !string.Equals(best, canonical, StringComparison.Ordinal))
                        return null; // ambiguous
                    best = canonical;
                    matches++;
                    if (matches > 2)
                        break;
                }
            }

            if (best is not null)
                return best;
        }

        return null;
    }

    private async Task<IReadOnlyDictionary<string, string>> LoadCanonicalTypesAsync(CancellationToken ct)
    {
        var now = _clock();
        if (_canonicalTypes is not null && (now - _catalogLoadedAt) < ItemsCatalogRefreshInterval)
            return _canonicalTypes;

        await _catalogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_canonicalTypes is not null && (_clock() - _catalogLoadedAt) < ItemsCatalogRefreshInterval)
                return _canonicalTypes;

            var cachePath = _cacheDir is not null ? Path.Combine(_cacheDir, "items.json.gz") : null;
            var shouldDownload = cachePath is null || !File.Exists(cachePath) ||
                                 (_clock().UtcDateTime - File.GetLastWriteTimeUtc(cachePath)) > ItemsCatalogRefreshInterval;

            if (shouldDownload)
            {
                try
                {
                    using var req = CreateRequest(HttpMethod.Get, TradeItemsUrl, sessionId: null);
                    using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        var raw = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                        var parsed = ParseCanonicalTypes(raw);
                        if (parsed.Count > 0)
                        {
                            if (cachePath is not null)
                                await TryWriteGzipFileAsync(cachePath, raw, ct).ConfigureAwait(false);
                            _canonicalTypes = parsed;
                            _catalogLoadedAt = _clock();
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
                    _logger.LogDebug(ex, "Trade2 fallback: failed downloading trade2/data/items.");
                }
            }

            if (cachePath is not null && File.Exists(cachePath))
            {
                try
                {
                    var cached = await ReadGzipFileAsync(cachePath, ct).ConfigureAwait(false);
                    var parsed = ParseCanonicalTypes(cached);
                    if (parsed.Count > 0)
                    {
                        _canonicalTypes = parsed;
                        _catalogLoadedAt = _clock();
                        return parsed;
                    }
                }
                catch { }
            }

            _canonicalTypes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _catalogLoadedAt = _clock();
            return _canonicalTypes;
        }
        finally
        {
            _ = _catalogLock.Release();
        }
    }

    internal static Dictionary<string, string> ParseCanonicalTypes(byte[] rawJson)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("result", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return map;

        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    continue;
                var type = typeEl.GetString();
                if (string.IsNullOrWhiteSpace(type))
                    continue;

                // Keep exact casing from GGG
                _ = map.TryAdd(type, type);
                var norm = InMemoryPricingCache.Normalize(type);
                if (!string.IsNullOrWhiteSpace(norm))
                    _ = map.TryAdd(norm, type);
            }
        }

        return map;
    }

    private async Task ProcessQueueAsync()
    {
        var ct = _disposeCts.Token;
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (_cache.TryGetValue(work.CacheKey, out var existing) && existing.ExpiresAt > _clock())
                        continue;

                    var outcome = await QueryPriceOutcomeAsync(
                        work.League,
                        work.QueryType,
                        work.GemLevel,
                        work.ResolveCurrencyChaosValue,
                        ct).ConfigureAwait(false);

                    var now = _clock();
                    if (outcome.ChaosPrice > 0m)
                    {
                        _cache[work.CacheKey] = new CachedQuote(outcome.ChaosPrice, outcome.TotalListings, now + FoundTtl);
                        PersistDiskCache(work.League);
                        _logger.LogInformation(
                            "Trade2: '{Item}'{Lv} -> {Chaos:F2}c ({Count} listings in {League}).",
                            work.QueryType,
                            work.GemLevel is int l ? $" Lv{l}" : string.Empty,
                            outcome.ChaosPrice,
                            outcome.TotalListings,
                            work.League);
                    }
                    else if (outcome.RateLimited)
                    {
                        // Do not poison the cache with a 10-minute miss when temporarily rate-limited;
                        // WaitForRateLimitAsync already enforces the Retry-After cooldown.
                        _logger.LogDebug("Trade2: rate-limited while looking up '{Item}'{Lv}; will retry after cooldown.",
                            work.QueryType,
                            work.GemLevel is int l ? $" Lv{l}" : string.Empty);
                    }
                    else
                    {
                        _cache[work.CacheKey] = new CachedQuote(0m, 0, now + MissTtl);
                        _logger.LogDebug("Trade2: no priced listings for '{Item}'{Lv} in '{League}'.",
                            work.QueryType,
                            work.GemLevel is int l ? $" Lv{l}" : string.Empty,
                            work.League);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _cache[work.CacheKey] = new CachedQuote(0m, 0, _clock() + MissTtl);
                    _logger.LogDebug(ex, "Trade2 lookup failed for '{Item}'.", work.QueryType);
                }
                finally
                {
                    _ = _inFlight.TryRemove(work.CacheKey, out _);
                    PriceResolved?.Invoke();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<SearchAttempt> SearchAsync(
        string league,
        string canonicalType,
        int? gemLevel,
        string statusOption,
        string? priceOption,
        string? sessionId,
        CancellationToken ct)
    {
        await WaitForRateLimitAsync(ct).ConfigureAwait(false);

        var url = $"{TradeApiBase}/search/poe2/{Uri.EscapeDataString(league)}";
        var queryObj = new Dictionary<string, object>
        {
            ["status"] = new { option = statusOption },
            ["type"] = canonicalType,
            ["stats"] = new[] { new { type = "and", filters = Array.Empty<object>() } }
        };

        var filters = new Dictionary<string, object>();
        if (gemLevel is int lv and > 0)
        {
            filters["misc_filters"] = new
            {
                filters = new
                {
                    gem_level = new { min = lv }
                }
            };
        }

        if (!string.IsNullOrWhiteSpace(priceOption))
        {
            filters["trade_filters"] = new
            {
                filters = new
                {
                    price = new { option = priceOption }
                }
            };
        }

        if (filters.Count > 0)
        {
            queryObj["filters"] = filters;
        }

        var payload = JsonSerializer.Serialize(new
        {
            query = queryObj,
            sort = new { price = "asc" }
        });

        using var req = CreateRequest(HttpMethod.Post, url, sessionId);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        ObserveRateLimits(resp);

        if ((int)resp.StatusCode == 429)
            return SearchAttempt.RateLimitedAttempt;

        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogDebug("Trade2 search HTTP {Status} for '{Item}' (lv={Lv}, status={StatusOpt}, price={PriceOpt}).",
                (int)resp.StatusCode, canonicalType, gemLevel, statusOption, priceOption ?? "any");
            return SearchAttempt.FailedAttempt;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            return SearchAttempt.FailedAttempt;
        var searchId = idEl.GetString();
        if (string.IsNullOrWhiteSpace(searchId))
            return SearchAttempt.FailedAttempt;

        var total = root.TryGetProperty("total", out var totalEl) && totalEl.TryGetInt32(out var t) ? t : 0;
        List<string> ids = [];
        if (root.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resEl.EnumerateArray())
            {
                var id = item.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                    ids.Add(id);
            }
        }

        return new SearchAttempt(searchId, ids, total, RateLimited: false, Failed: false);
    }

    private async Task<FetchAttempt> FetchPricesAsync(
        string searchId,
        IReadOnlyList<string> ids,
        string? sessionId,
        Func<string, decimal> resolveCurrencyChaosValue,
        CancellationToken ct)
    {
        List<decimal> chaosPrices = [];
        if (ids.Count == 0)
            return new FetchAttempt(chaosPrices, RateLimited: false);

        await WaitForRateLimitAsync(ct).ConfigureAwait(false);

        var url = $"{TradeApiBase}/fetch/{string.Join(",", ids)}?query={Uri.EscapeDataString(searchId)}&realm=poe2";
        using var req = CreateRequest(HttpMethod.Get, url, sessionId);

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        ObserveRateLimits(resp);

        if ((int)resp.StatusCode == 429)
            return new FetchAttempt(chaosPrices, RateLimited: true);

        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogDebug("Trade2 fetch HTTP {Status} for search {SearchId}.", (int)resp.StatusCode, searchId);
            return new FetchAttempt(chaosPrices, RateLimited: false);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
            return new FetchAttempt(chaosPrices, RateLimited: false);

        foreach (var entry in results.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if (!entry.TryGetProperty("listing", out var listing) || listing.ValueKind != JsonValueKind.Object)
                continue;
            if (!listing.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object)
                continue;
            if (!price.TryGetProperty("amount", out var amountEl) || !TryReadDecimal(amountEl, out var amount) || amount <= 0m)
                continue;
            if (!price.TryGetProperty("currency", out var currEl) || currEl.ValueKind != JsonValueKind.String)
                continue;

            var chaos = ConvertListingPriceToChaos(amount, currEl.GetString(), resolveCurrencyChaosValue);
            if (chaos > 0m)
                chaosPrices.Add(chaos);
        }

        return new FetchAttempt(chaosPrices, RateLimited: false);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? sessionId)
    {
        var uri = new Uri(url, UriKind.Absolute);
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");
        if (!string.IsNullOrWhiteSpace(sessionId) &&
            string.Equals(uri.Host, AllowedCookieHost, StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.Add("Cookie", $"POESESSID={sessionId}");
        }
        return req;
    }

    private async Task WaitForRateLimitAsync(CancellationToken ct)
    {
        var now = _clock();
        var nextAllowed = new DateTimeOffset(Interlocked.Read(ref _nextAllowedRequestTicks), TimeSpan.Zero);
        if (nextAllowed > now)
        {
            var delay = nextAllowed - now;
            if (delay > TimeSpan.FromSeconds(315))
                delay = TimeSpan.FromSeconds(315);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        var afterWait = _clock() + _minRequestSpacing;
        UpdateNextAllowed(afterWait);
    }

    private void ObserveRateLimits(HttpResponseMessage response)
    {
        var now = _clock();

        if ((int)response.StatusCode == 429)
        {
            var retrySeconds = 60;
            if (response.Headers.TryGetValues("Retry-After", out var retryVals))
            {
                var first = retryVals.FirstOrDefault();
                if (int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    retrySeconds = Math.Min(parsed + 1, 310);
            }
            UpdateNextAllowed(now.AddSeconds(retrySeconds));
            _logger.LogWarning("Trade2 API returned HTTP 429 — cooling down for {Seconds}s.", retrySeconds);
        }

        ApplyRuleHeader(response, "X-Rate-Limit-Ip", "X-Rate-Limit-Ip-State", now);
        ApplyRuleHeader(response, "X-Rate-Limit-Account", "X-Rate-Limit-Account-State", now);
    }

    private void ApplyRuleHeader(HttpResponseMessage response, string limitHeader, string stateHeader, DateTimeOffset now)
    {
        if (!response.Headers.TryGetValues(limitHeader, out var limitVals) ||
            !response.Headers.TryGetValues(stateHeader, out var stateVals))
            return;

        var limits = (limitVals.FirstOrDefault() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var states = (stateVals.FirstOrDefault() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var count = Math.Min(limits.Length, states.Length);

        for (var i = 0; i < count; i++)
        {
            var lParts = limits[i].Split(':');
            var sParts = states[i].Split(':');
            if (lParts.Length < 3 || sParts.Length < 3)
                continue;

            if (!int.TryParse(lParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHits) ||
                !int.TryParse(lParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var windowSec) ||
                !int.TryParse(sParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var curHits) ||
                !int.TryParse(sParts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var activePenalty))
                continue;

            var cooldownSec = ComputeCooldownSeconds(maxHits, windowSec, curHits, activePenalty);
            if (cooldownSec > 0)
            {
                UpdateNextAllowed(now.AddSeconds(cooldownSec));
            }
        }
    }

    internal static int ComputeReservedHeadroom(int maxHits)
    {
        if (maxHits <= 2)
            return 1;
        if (maxHits <= 6)
            return 2;
        return Math.Max(4, (int)Math.Ceiling(maxHits * 0.35));
    }

    internal static int ComputeCooldownSeconds(int maxHits, int windowSec, int curHits, int activePenalty)
    {
        if (activePenalty > 0)
            return Math.Min(activePenalty + 1, 310);

        if (maxHits <= 0)
            return 0;

        if (curHits >= maxHits)
            return Math.Max(2, Math.Min(windowSec + 1, 305));

        var reserved = ComputeReservedHeadroom(maxHits);
        var softLimit = Math.Max(1, maxHits - reserved);
        if (curHits < softLimit)
            return 0;

        // Leave generous headroom for the user's browser trade tab and external price-checkers sharing the same IP.
        if (windowSec <= 15)
            return Math.Max(2, windowSec + 1);
        if (windowSec <= 60)
            return Math.Max(15, (windowSec / 2) + 2);
        return Math.Max(30, Math.Min((windowSec / 3) + 2, 105));
    }

    private void UpdateNextAllowed(DateTimeOffset candidate)
    {
        var candidateTicks = candidate.UtcTicks;
        while (true)
        {
            var current = Interlocked.Read(ref _nextAllowedRequestTicks);
            if (candidateTicks <= current)
                return;
            if (Interlocked.CompareExchange(ref _nextAllowedRequestTicks, candidateTicks, current) == current)
                return;
        }
    }

    private void EnsureDiskCacheLoaded(string league)
    {
        if (_cacheDir is null || string.Equals(_diskLoadedLeague, league, StringComparison.OrdinalIgnoreCase))
            return;

        _diskLoadedLeague = league;
        try
        {
            var path = GetLeagueCachePath(league);
            if (path is null || !File.Exists(path))
                return;

            var json = File.ReadAllText(path, Encoding.UTF8);
            var entries = JsonSerializer.Deserialize<Dictionary<string, DiskCachedQuote>>(json);
            if (entries is null)
                return;

            var now = _clock();
            foreach (var (k, v) in entries)
            {
                if (v.ExpiresAt > now && v.ChaosPrice > 0m)
                    _ = _cache.TryAdd(k, new CachedQuote(v.ChaosPrice, v.ListingCount, v.ExpiresAt));
            }
        }
        catch { }
    }

    private void PersistDiskCache(string league)
    {
        if (_cacheDir is null)
            return;

        try
        {
            var path = GetLeagueCachePath(league);
            if (path is null)
                return;

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                _ = Directory.CreateDirectory(dir);

            var now = _clock();
            var prefix = $"{league}|";
            var toSave = new Dictionary<string, DiskCachedQuote>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in _cache)
            {
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && v.ChaosPrice > 0m && v.ExpiresAt > now)
                    toSave[k] = new DiskCachedQuote(v.ChaosPrice, v.ListingCount, v.ExpiresAt);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(toSave), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private string? GetLeagueCachePath(string league)
    {
        if (_cacheDir is null)
            return null;
        var safe = new StringBuilder(league.Length);
        foreach (var c in league)
            _ = safe.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        return Path.Combine(_cacheDir, $"prices_v2_{safe}.json");
    }

    private static string BuildCacheKey(string league, string queryType, int? gemLevel) =>
        gemLevel is int lv and > 0
            ? $"{league}|{queryType}|lv{lv.ToString(CultureInfo.InvariantCulture)}"
            : $"{league}|{queryType}";

    private static bool TryReadDecimal(JsonElement el, out decimal value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out value))
            return true;
        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return true;
        value = 0m;
        return false;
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
        catch { }
    }

    public void Dispose()
    {
        _ = _queue.Writer.TryComplete();
        _disposeCts.Cancel();
        try { _ = _workerTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _disposeCts.Dispose();
        _catalogLock.Dispose();
    }

    internal readonly record struct ParsedTradeQuery(string QueryType, int? GemLevel);
    private readonly record struct CachedQuote(decimal ChaosPrice, int ListingCount, DateTimeOffset ExpiresAt);
    private sealed record DiskCachedQuote(decimal ChaosPrice, int ListingCount, DateTimeOffset ExpiresAt);
    private readonly record struct QueryOutcome(decimal ChaosPrice, int TotalListings, bool RateLimited)
    {
        public static readonly QueryOutcome Miss = new(0m, 0, false);
        public static readonly QueryOutcome RateLimitedResult = new(0m, 0, true);
    }
    private readonly record struct SearchAttempt(string? SearchId, List<string> Ids, int Total, bool RateLimited, bool Failed)
    {
        public static readonly SearchAttempt RateLimitedAttempt = new(null, [], 0, true, true);
        public static readonly SearchAttempt FailedAttempt = new(null, [], 0, false, true);
    }
    private readonly record struct FetchAttempt(List<decimal> ChaosPrices, bool RateLimited);
    private readonly record struct LookupWorkItem(
        string CacheKey,
        string League,
        string QueryType,
        int? GemLevel,
        Func<string, decimal> ResolveCurrencyChaosValue);
}
