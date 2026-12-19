using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;

namespace RuneshapePriceChecker.Pricing;

public sealed class Poe2ScoutClient(HttpClient httpClient, IOptionsMonitor<AppOptions> appOptions, ILogger<Poe2ScoutClient> logger) : IPricingSource
{
    private const string BaseUrl = "https://api.poe2scout.com/poe2";
    private const int MaxConcurrency = 4;
    private const int CircuitBreakerThreshold = 4;

    private string? _leagueShortName;
    private string? _lastLeague;

    public async Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{BaseUrl}/Leagues";
            var items = await FetchJsonArrayAsync(url, cancellationToken).ConfigureAwait(false);
            List<string> currentLeagues = [];
            List<string> otherLeagues = [];
            foreach (var item in items)
            {
                var fullName = GetString(item, "Value");
                if (string.IsNullOrWhiteSpace(fullName))
                    continue;

                if (item.TryGetProperty("IsCurrent", out var isCurrent) && isCurrent.ValueKind == JsonValueKind.True)
                    currentLeagues.Add(fullName);
                else
                    otherLeagues.Add(fullName);
            }
            currentLeagues.AddRange(otherLeagues);
            return currentLeagues;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch POE2Scout leagues.");
            return [];
        }
    }

    private async Task<string> ResolveShortLeagueAsync(string fullName, CancellationToken ct)
    {
        if (string.Equals(_lastLeague, fullName, StringComparison.OrdinalIgnoreCase) && _leagueShortName is not null)
            return _leagueShortName;

        try
        {
            using var leagueCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            leagueCts.CancelAfter(TimeSpan.FromSeconds(5));
            var items = await FetchJsonArrayAsync($"{BaseUrl}/Leagues", leagueCts.Token).ConfigureAwait(false);
            foreach (var item in items)
            {
                var value = GetString(item, "Value");
                if (string.Equals(value, fullName, StringComparison.OrdinalIgnoreCase))
                {
                    _leagueShortName = GetString(item, "ShortName") ?? NormalizeLeagueName(fullName);
                    _lastLeague = fullName;
                    return _leagueShortName;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        _leagueShortName = NormalizeLeagueName(fullName);
        _lastLeague = fullName;
        return _leagueShortName;
    }

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken cancellationToken)
    {
        var exactPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var uniqueCategoryRanges = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
        var itemQuantities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uniqueItemBaseTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        decimal divineValue = 0m, exaltValue = 0m;
        decimal currencyMinChaos = 0m, currencyMaxChaos = 0m;
        var mergeLock = new object();

        var shortLeague = await ResolveShortLeagueAsync(league, cancellationToken).ConfigureAwait(false);

        // Fetch "currency" first with retries so we fail fast to the alternate source when poe2scout is down.
        var currencySucceeded = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);

            try
            {
                var url = $"{BaseUrl}/Leagues/{shortLeague}/Currencies/ByCategory?Category=currency&ReferenceCurrency=chaos&SmoothingDays={1}";
                var items = await FetchAllPagesAsync(url, cancellationToken).ConfigureAwait(false);

                foreach (var item in items)
                {
                    var name = GetString(item, "Text");
                    var chaos = GetDecimal(item, "CurrentPrice");
                    if (string.IsNullOrWhiteSpace(name) || chaos <= 0) continue;

                    exactPrices[name] = chaos;
                    if (item.TryGetProperty("CurrentQuantity", out var qtyProp) && qtyProp.ValueKind == JsonValueKind.Number && qtyProp.TryGetInt32(out var qty) && qty >= 0)
                        itemQuantities[name] = qty;

                    if (currencyMinChaos == 0m || chaos < currencyMinChaos) currencyMinChaos = chaos;
                    if (chaos > currencyMaxChaos) currencyMaxChaos = chaos;

                    if (string.Equals(name, "Divine Orb", StringComparison.OrdinalIgnoreCase) && divineValue == 0)
                        divineValue = chaos;
                    if (string.Equals(name, "Exalted Orb", StringComparison.OrdinalIgnoreCase) && exaltValue == 0)
                        exaltValue = chaos;
                }

                LogCurrencyCategory("currency", items);
                currencySucceeded = true;
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("POE2Scout: timed out fetching currency (league={League}), attempt {Attempt}/3", shortLeague, attempt + 1);
                if (attempt == 2) return FailedSnapshot();
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning("POE2Scout: HTTP {Status} fetching currency (league={League}), attempt {Attempt}/3", (int?)ex.StatusCode, shortLeague, attempt + 1);
                if (attempt == 2) return FailedSnapshot();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "POE2Scout: failed to fetch or parse currency, attempt {Attempt}/3", attempt + 1);
                if (attempt == 2) return FailedSnapshot();
            }
        }

        if (!currencySucceeded)
            return FailedSnapshot();

        using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var consecutiveTransportErrors = 0;
        var circuitTripped = 0;

        void RecordSuccess(int itemCount)
        {
            if (itemCount > 0)
                _ = Interlocked.Exchange(ref consecutiveTransportErrors, 0);
        }

        void RecordTransportFailure()
        {
            var count = Interlocked.Increment(ref consecutiveTransportErrors);
            if (count >= CircuitBreakerThreshold && Interlocked.CompareExchange(ref circuitTripped, 1, 0) == 0)
            {
                logger.LogWarning(
                    "POE2Scout: unreachable or timing out ({Count} consecutive timeouts/network errors) — skipping remaining categories and using fallback pricing.",
                    count);
                try { fetchCts.Cancel(); } catch { }
            }
        }

        void LogCurrencyCategory(string cat, List<JsonElement> items)
        {
            if (appOptions.CurrentValue.LogLevel <= LogLevel.Debug)
            {
                var sampleNames = items.Take(5).Select(i => GetString(i, "Text") ?? "?").ToList();
                var sampleValues = items.Take(5).Select(i => GetDecimal(i, "CurrentPrice")).ToList();
                var firstKeys = items.Count > 0
                    ? string.Join(", ", items[0].EnumerateObject().Select(p => p.Name))
                    : "-";
                logger.LogDebug("Fetched {Count} price rows from POE2Scout type {Category}. Sample: {Samples} Values: {Values} | Keys: {Keys}", items.Count, cat, string.Join(", ", sampleNames), string.Join(", ", sampleValues), firstKeys);
            }
            else
            {
                logger.LogInformation("Fetched {Count} price rows from POE2Scout type {Category}.", items.Count, cat);
            }
        }

        var remainingCategories = new[]
        {
            "expedition", "uncutgems", "runes", "verisium",
            "lineagesupportgems", "forgemarks", "vaal", "incursion", "talismans",
            "essences", "delirium", "ritual", "breach", "ultimatum", "abyss", "idol", "fragments"
        };

        var currencyTasks = remainingCategories.Select(async cat =>
        {
            if (fetchCts.IsCancellationRequested)
                return;

            try
            {
                await gate.WaitAsync(fetchCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (fetchCts.IsCancellationRequested)
                    return;

                var url = $"{BaseUrl}/Leagues/{shortLeague}/Currencies/ByCategory?Category={cat}&ReferenceCurrency=chaos&SmoothingDays={1}";
                var items = await FetchAllPagesAsync(url, fetchCts.Token).ConfigureAwait(false);
                RecordSuccess(items.Count);

                lock (mergeLock)
                {
                    foreach (var item in items)
                    {
                        var name = GetString(item, "Text");
                        var chaos = GetDecimal(item, "CurrentPrice");
                        if (string.IsNullOrWhiteSpace(name) || chaos <= 0) continue;

                        exactPrices[name] = chaos;
                        if (item.TryGetProperty("CurrentQuantity", out var qtyProp) && qtyProp.ValueKind == JsonValueKind.Number && qtyProp.TryGetInt32(out var qty) && qty >= 0)
                            itemQuantities[name] = qty;

                        if (string.Equals(name, "Divine Orb", StringComparison.OrdinalIgnoreCase) && divineValue == 0)
                            divineValue = chaos;
                        if (string.Equals(name, "Exalted Orb", StringComparison.OrdinalIgnoreCase) && exaltValue == 0)
                            exaltValue = chaos;
                    }
                }

                LogCurrencyCategory(cat, items);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref circuitTripped) != 0)
            {
                // Aborted because the circuit breaker already tripped.
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("POE2Scout: timed out fetching {Category} (league={League})", cat, shortLeague);
                RecordTransportFailure();
            }
            catch (HttpRequestException ex)
            {
                if (ex.StatusCode is null)
                {
                    logger.LogWarning("POE2Scout: network error fetching {Category} (league={League}): {Message}", cat, shortLeague, ex.Message);
                    RecordTransportFailure();
                }
                else
                {
                    logger.LogWarning("POE2Scout: HTTP {Status} fetching {Category} (league={League})", (int)ex.StatusCode, cat, shortLeague);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "POE2Scout: failed to parse {Category}", cat);
            }
            finally
            {
                _ = gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(currencyTasks).ConfigureAwait(false);

        if (!fetchCts.IsCancellationRequested)
        {
            var uniqueCategories = new[] { "weapon", "armour", "accessory", "flask", "jewel" };
            var uniqueTasks = uniqueCategories.Select(async cat =>
            {
                if (fetchCts.IsCancellationRequested)
                    return;

                try
                {
                    await gate.WaitAsync(fetchCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    for (var attempt = 0; attempt < 3; attempt++)
                    {
                        if (fetchCts.IsCancellationRequested)
                            return;
                        if (attempt > 0)
                            await Task.Delay(TimeSpan.FromSeconds(1), fetchCts.Token).ConfigureAwait(false);

                        try
                        {
                            var url = $"{BaseUrl}/Leagues/{shortLeague}/Uniques/ByCategory?Category={cat}&ReferenceCurrency=chaos&SmoothingDays={1}";
                            var items = await FetchAllPagesAsync(url, fetchCts.Token).ConfigureAwait(false);
                            RecordSuccess(items.Count);

                            lock (mergeLock)
                            {
                                foreach (var item in items)
                                {
                                    var name = GetString(item, "Text");
                                    var chaos = GetDecimal(item, "CurrentPrice");
                                    if (string.IsNullOrWhiteSpace(name) || chaos <= 0) continue;

                                    var normName = InMemoryPricingCache.Normalize(name);
                                    if (!string.IsNullOrWhiteSpace(normName))
                                    {
                                        uniqueCategoryRanges[normName] = (chaos, chaos);
                                        var baseType = GetString(item, "Type");
                                        if (!string.IsNullOrWhiteSpace(baseType))
                                            uniqueItemBaseTypes[normName] = baseType;
                                    }
                                }
                            }

                            if (appOptions.CurrentValue.LogLevel <= LogLevel.Debug)
                            {
                                var sampleNames = items.Take(5).Select(i => GetString(i, "Text") ?? "?").ToList();
                                var firstKeys = items.Count > 0
                                    ? string.Join(", ", items[0].EnumerateObject().Select(p => p.Name))
                                    : "-";
                                logger.LogDebug("Fetched {Count} price rows from POE2Scout type Unique/{Category}. Sample: {Samples} | Keys: {Keys}", items.Count, cat, string.Join(", ", sampleNames), firstKeys);
                            }
                            else
                            {
                                logger.LogInformation("Fetched {Count} price rows from POE2Scout type Unique/{Category}.", items.Count, cat);
                            }
                            break;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException) when (Volatile.Read(ref circuitTripped) != 0)
                        {
                            break;
                        }
                        catch (OperationCanceledException)
                        {
                            logger.LogWarning("POE2Scout: timed out fetching Unique/{Category} (league={League})", cat, shortLeague);
                            RecordTransportFailure();
                            break;
                        }
                        catch (HttpRequestException ex)
                        {
                            if (ex.StatusCode is null)
                            {
                                logger.LogWarning("POE2Scout: network error fetching Unique/{Category} (league={League}): {Message}", cat, shortLeague, ex.Message);
                                RecordTransportFailure();
                                break;
                            }
                            logger.LogWarning("POE2Scout: HTTP {Status} fetching Unique/{Category} (league={League}), attempt {Attempt}/3", (int)ex.StatusCode, cat, shortLeague, attempt + 1);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "POE2Scout: failed to parse Unique/{Category}, attempt {Attempt}/3", cat, attempt + 1);
                            break;
                        }
                    }
                }
                finally
                {
                    _ = gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(uniqueTasks).ConfigureAwait(false);
        }

        return new PricingSnapshot(exactPrices, uniqueCategoryRanges, divineValue, exaltValue, currencyMinChaos, currencyMaxChaos, uniqueItemBaseTypes, itemQuantities);

        PricingSnapshot FailedSnapshot()
        {
            return new(exactPrices, uniqueCategoryRanges, divineValue, exaltValue, currencyMinChaos, currencyMaxChaos, HasFetchFailures: true);
        }
    }

    private static string NormalizeLeagueName(string fullName)
    {
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && string.Equals(parts[0], "HC", StringComparison.OrdinalIgnoreCase))
            return $"{parts[1].ToLowerInvariant()}hc";
        return parts.Length > 0 ? parts[0].ToLowerInvariant() : fullName.ToLowerInvariant();
    }

    private async Task<List<JsonElement>> FetchJsonArrayAsync(string url, CancellationToken ct)
    {
        using var response = await httpClient.GetAsync(url, ct).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);

        var root = doc.RootElement;
        var itemsProp = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items
            : root;

        List<JsonElement> list = [];
        foreach (var item in itemsProp.EnumerateArray())
            list.Add(item.Clone());
        return list;
    }

    private async Task<List<JsonElement>> FetchAllPagesAsync(string baseUrl, CancellationToken ct)
    {
        const int perPage = 200;
        List<JsonElement> allItems = [];
        var page = 1;

        while (true)
        {
            var separator = baseUrl.Contains('?') ? "&" : "?";
            var url = $"{baseUrl}{separator}Page={page}&PerPage={perPage}";
            var pageItems = await FetchJsonArrayAsync(url, ct).ConfigureAwait(false);

            allItems.AddRange(pageItems);

            if (pageItems.Count < perPage)
                break;

            page++;
        }

        return allItems;
    }

    private static string? GetString(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static decimal GetDecimal(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
    }
}
