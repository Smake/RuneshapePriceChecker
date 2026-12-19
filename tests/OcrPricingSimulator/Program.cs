using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.Pricing;

var options = ParseArgs(args);
var inputItems = LoadInputItems(options.InputFile, options.Items);

if (inputItems.Count == 0)
{
    Console.Error.WriteLine("No items provided. Use --item and/or --input-file.");
    return 1;
}

var pricingSource = await CreatePricingSourceAsync(options);
using var trade2Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
using var trade2Client = options.EnableTrade2
    ? new Trade2FallbackClient(
        trade2Http,
        new StaticOptionsMonitor<PricingCacheOptions>(options.ToCacheOptions()),
        NullLogger<Trade2FallbackClient>.Instance)
    : null;

var cache = new InMemoryPricingCache(
    pricingSource,
    new StaticOptionsMonitor<PricingCacheOptions>(options.ToCacheOptions()),
    NullLogger<InMemoryPricingCache>.Instance,
    trade2Fallback: trade2Client);

await cache.RefreshAsync(CancellationToken.None);

Console.WriteLine($"Source: {options.Source} | League: {options.League} | Display: {options.DisplayCurrency}");
Console.WriteLine();

var passed = 0;
var failed = 0;

foreach (var rawItem in inputItems)
{
    var parsed = ItemNameParser.ParseDetectedItem(rawItem);
    var priceName = parsed.Level > 0 ? $"{parsed.Name} (Level {parsed.Level})" : parsed.Name;
    var quote = cache.TryGetPriceQuote(priceName, parsed.Quantity);

    if (quote is null && trade2Client is not null && cache.IsLookupPending(priceName))
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
        while (cache.IsLookupPending(priceName) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(200);
        quote = cache.TryGetPriceQuote(priceName, parsed.Quantity);
    }

    var label = quote?.Label ?? "N/A";
    var kind = quote is null ? "n/a" : quote.IsRange ? "range" : "exact";
    var match = quote?.MatchDetail ?? "";

    Console.Write($"{rawItem,-45} -> {label,-18} [{kind,-5}]");
    if (!string.IsNullOrEmpty(match)) Console.Write($" {match}");
    Console.WriteLine();

    if (label is "N/A" or "...") failed++; else passed++;
}

Console.WriteLine();
Console.WriteLine($"{passed} priced, {failed} N/A");
return failed > 0 ? 1 : 0;

static async Task<IPricingSource> CreatePricingSourceAsync(SimOptions options)
{
    if (!string.IsNullOrWhiteSpace(options.MockFile))
    {
        var snapshot = await LoadMockSnapshotAsync(options.MockFile);
        return new MockPricingSource(snapshot);
    }

    if (options.Source.Equals("ggg", StringComparison.OrdinalIgnoreCase) ||
        options.Source.Equals("currency-exchange", StringComparison.OrdinalIgnoreCase))
    {
#pragma warning disable CA2000 // Ownership transferred to the client class
        var cxHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        cxHttp.DefaultRequestHeaders.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");
        return new GggCurrencyExchangeClient(cxHttp, NullLogger<GggCurrencyExchangeClient>.Instance);
    }

    if (options.Source.Equals("poe2scout", StringComparison.OrdinalIgnoreCase))
    {
#pragma warning disable CA2000 // Ownership transferred to the client class
        var httpClient = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");
        var appOpts = new StaticOptionsMonitor<AppOptions>(new AppOptions());
        var scout = new Poe2ScoutClient(httpClient, appOpts, NullLogger<Poe2ScoutClient>.Instance);
        if (!options.EnableCxFallback)
            return scout;

        var cxHttp = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        cxHttp.DefaultRequestHeaders.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");
        var cx = new GggCurrencyExchangeClient(cxHttp, NullLogger<GggCurrencyExchangeClient>.Instance);
        return new MergedPricingSource(scout, cx);
    }

#pragma warning disable CA2000 // Ownership transferred to the client class
    var ninjaHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    var ninjaOptions = new StaticOptionsMonitor<PricingCacheOptions>(options.ToCacheOptions());
    return new PoeNinjaClient(ninjaHttpClient, ninjaOptions, NullLogger<PoeNinjaClient>.Instance);
}

static async Task<PricingSnapshot> LoadMockSnapshotAsync(string mockFile)
{
    if (!File.Exists(mockFile))
        throw new FileNotFoundException($"Mock file not found: {mockFile}");

    await using var stream = File.OpenRead(mockFile);
    using var document = await JsonDocument.ParseAsync(stream);
    var root = document.RootElement;

    var exactPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    var uniqueCategoryRanges = new Dictionary<string, (decimal MinChaos, decimal MaxChaos)>(StringComparer.OrdinalIgnoreCase);
    decimal currencyMinChaos = 0m, currencyMaxChaos = 0m;
    decimal divineValue = 0m, exaltValue = 0m;

    foreach (var row in root.EnumerateArray())
    {
        if (!row.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) continue;
        if (!row.TryGetProperty("price", out var priceProp) || !TryReadDecimal(priceProp, out var price) || price <= 0) continue;

        var name = nameProp.GetString();
        if (string.IsNullOrWhiteSpace(name)) continue;

        if (string.Equals(name, "Divine Orb", StringComparison.OrdinalIgnoreCase)) divineValue = price;
        if (string.Equals(name, "Exalted Orb", StringComparison.OrdinalIgnoreCase)) exaltValue = price;

        var isUnique = row.TryGetProperty("category", out _);
        if (isUnique)
        {
            var normName = InMemoryPricingCache.Normalize(name);
            if (!string.IsNullOrWhiteSpace(normName))
                AddOrUpdateRange(uniqueCategoryRanges, normName, price);
        }
        else
        {
            exactPrices[name] = price;
            if (currencyMinChaos == 0m || price < currencyMinChaos) currencyMinChaos = price;
            if (price > currencyMaxChaos) currencyMaxChaos = price;
        }
    }

    return new PricingSnapshot(exactPrices, uniqueCategoryRanges, divineValue, exaltValue, currencyMinChaos, currencyMaxChaos);
}

static bool TryReadDecimal(JsonElement element, out decimal value)
{
    if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value)) return true;
    if (element.ValueKind == JsonValueKind.String)
    {
        var text = element.GetString();
        if (!string.IsNullOrWhiteSpace(text) && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
    }
    value = 0m;
    return false;
}

static void AddOrUpdateRange(Dictionary<string, (decimal MinChaos, decimal MaxChaos)> table, string key, decimal value)
{
    if (string.IsNullOrWhiteSpace(key)) return;
    if (table.TryGetValue(key, out var existing))
        table[key] = (Math.Min(existing.MinChaos, value), Math.Max(existing.MaxChaos, value));
    else
        table[key] = (value, value);
}

static SimOptions ParseArgs(string[] args)
{
    var options = new SimOptions();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--league": options.League = ReadValue(args, ref i); break;
            case "--source": options.Source = ReadValue(args, ref i); break;
            case "--input-file": options.InputFile = ReadValue(args, ref i); break;
            case "--item": options.Items.Add(ReadValue(args, ref i)); break;
            case "--mock-file": options.MockFile = ReadValue(args, ref i); break;
            case "--display-currency": options.DisplayCurrency = ReadValue(args, ref i); break;
            case "--no-cx-fallback": options.EnableCxFallback = false; break;
            case "--trade2": options.EnableTrade2 = true; break;
            default: throw new InvalidOperationException($"Unknown argument: {args[i]}");
        }
    }
    return options;
}

static string ReadValue(string[] args, ref int index)
{
    if (index + 1 >= args.Length) throw new InvalidOperationException("Missing value.");
    return args[++index];
}

static List<string> LoadInputItems(string? inputFile, List<string> inlineItems)
{
    var items = new List<string>();
    foreach (var item in inlineItems)
        if (!string.IsNullOrWhiteSpace(item)) items.Add(item.Trim());
    if (!string.IsNullOrWhiteSpace(inputFile))
    {
        foreach (var line in File.ReadLines(inputFile))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0 && !trimmed.StartsWith('#')) items.Add(trimmed);
        }
    }
    return items;
}

internal sealed class SimOptions
{
    public string League { get; set; } = "Conquerors of Wraeclast";
    public string Source { get; set; } = "poe2scout";
    public string? InputFile { get; set; }
    public List<string> Items { get; } = [];
    public string? MockFile { get; set; }
    public string DisplayCurrency { get; set; } = "exalt";
    public bool EnableCxFallback { get; set; } = true;
    public bool EnableTrade2 { get; set; }

    public PricingCacheOptions ToCacheOptions()
    {
        return new()
        {
            League = League,
            DisplayCurrency = DisplayCurrency,
            PricingSource = Source,
            EnableTrade2Fallback = EnableTrade2
        };
    }
}

internal sealed class MergedPricingSource(IPricingSource primary, GggCurrencyExchangeClient fallback) : IPricingSource
{
    public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct) =>
        primary.FetchLeaguesAsync(ct);

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct)
    {
        var primaryTask = primary.FetchPricesAsync(league, ct);
        var cxTask = fallback.FetchPricesAsync(league, ct);
        await Task.WhenAll(primaryTask, cxTask);
        return PricingSourceRouter.MergeWithFallback(await primaryTask, await cxTask, out _);
    }
}

internal sealed class MockPricingSource(PricingSnapshot snapshot) : IPricingSource
{
    public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    public Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct)
    {
        return Task.FromResult(snapshot);
    }
}

internal sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T> where T : class
{
    public T CurrentValue => currentValue;
    public T Get(string? name)
    {
        return currentValue;
    }

    public IDisposable? OnChange(Action<T, string?> listener)
    {
        return null;
    }
}
