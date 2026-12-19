using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RuneshapePriceChecker.App;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.Pricing;
using Xunit;

namespace RuneshapePriceChecker.Tests.Pricing;

public class Trade2FallbackClientTests
{
    private static readonly string[] SampleListingIds = ["id1", "id2", "id3", "id4"];

    [Theory]
    [InlineData("Skill Level 20: Conductive Runes", true, "Conductive Runes", 20)]
    [InlineData("Skill Level 20 Conductive Runes", true, "Conductive Runes", 20)]
    [InlineData("Skill Level 20: Fragments Of The Past", true, "Fragments Of The Past", 20)]
    [InlineData("Support: Concussive Runes", true, "Concussive Runes", null)]
    [InlineData("Support Concussive Runes", true, "Concussive Runes", null)]
    [InlineData("Skill: Repulsion", true, "Repulsion", null)]
    [InlineData("Skill Conductive Runes", true, "Conductive Runes", null)]
    [InlineData("Conductive Runes (Level 19)", true, "Conductive Runes", 19)]
    [InlineData("Unique Ring", false, "", null)]
    [InlineData("Random Currency", false, "", null)]
    [InlineData("Verisium Pile", false, "", null)]
    [InlineData("Rare Unique Item", false, "", null)]
    [InlineData("Uncut Skill Gem", false, "", null)]
    [InlineData("123", false, "", null)]
    public void TryParseTradeQuery_ParsesRuneshapeSkillAndSupportRows(
        string input, bool expectedOk, string expectedType, int? expectedLevel)
    {
        var ok = Trade2FallbackClient.TryParseTradeQuery(input, out var parsed);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedType, parsed.QueryType);
            Assert.Equal(expectedLevel, parsed.GemLevel);
        }
    }

    [Fact]
    public void ComputeRobustChaosPrice_DropsCheapestOutlierWhenAtLeastFourListings()
    {
        var result = Trade2FallbackClient.ComputeRobustChaosPrice([1m, 10m, 12m, 14m, 16m, 18m]);
        Assert.Equal(14m, result);
    }

    [Theory]
    [InlineData(5, 10, 2, 0, 0)]     // 5:10 window reserves 2 slots -> 2/5 allowed
    [InlineData(5, 10, 3, 0, 11)]    // 5:10 window pauses at 3/5 (leaves 2 slots for browser/EE2)
    [InlineData(15, 60, 8, 0, 0)]    // 15:60 window reserves 6 slots -> 8/15 allowed
    [InlineData(15, 60, 9, 0, 32)]   // 15:60 window pauses at 9/15 (leaves 6 slots for browser/EE2)
    [InlineData(30, 300, 18, 0, 0)]  // 30:300 window reserves 11 slots -> 18/30 allowed
    [InlineData(30, 300, 19, 0, 102)] // 30:300 window pauses at 19/30 (leaves 11 slots)
    [InlineData(15, 60, 15, 0, 61)]  // hard ceiling -> full window wait
    [InlineData(15, 60, 16, 120, 121)] // active penalty -> respect penalty + 1s
    public void ComputeCooldownSeconds_ReservesGenerousHeadroomForSharedIp(
        int maxHits, int windowSec, int curHits, int activePenalty, int expectedCooldown)
    {
        var actual = Trade2FallbackClient.ComputeCooldownSeconds(maxHits, windowSec, curHits, activePenalty);
        Assert.Equal(expectedCooldown, actual);
    }

    [Fact]
    public async Task QueryPriceAsync_WorksAnonymously_CanonicalizesCasing_AndConvertsChanceCurrency()
    {
        string? seenSearchBody = null;
        string? seenCookie = null;
        using var handler = new DelegateHttpHandler(req =>
        {
            if (req.Headers.TryGetValues("Cookie", out var cookies))
                seenCookie = cookies.FirstOrDefault();

            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/data/items", StringComparison.OrdinalIgnoreCase))
            {
                var body = JsonSerializer.Serialize(new
                {
                    result = new[]
                    {
                        new
                        {
                            id = "gem",
                            entries = new[]
                            {
                                new { type = "Fragments Of The Past" },
                                new { type = "Conductive Runes" }
                            }
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/search/poe2/", StringComparison.OrdinalIgnoreCase))
            {
                seenSearchBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var body = JsonSerializer.Serialize(new
                {
                    id = "search123",
                    total = 60,
                    result = SampleListingIds
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/fetch/", StringComparison.OrdinalIgnoreCase))
            {
                var body = JsonSerializer.Serialize(new
                {
                    result = new object[]
                    {
                        new { listing = new { price = new { amount = 1, currency = "chance" } } },
                        new { listing = new { price = new { amount = 1, currency = "chance" } } },
                        new { listing = new { price = new { amount = 2, currency = "chaos" } } },
                        new { listing = new { price = new { amount = 12, currency = "exalted" } } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var lf = new LoggerFactory();
        var options = new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions
        {
            League = "Conquerors of Wraeclast",
            EnableTrade2Fallback = true,
            PoeSessionId = null
        });

        static decimal CurrencyResolver(string name)
        {
            return name switch
            {
                "Orb of Chance" => 1.2m,
                "Exalted Orb" => 0.25m,
                "Divine Orb" => 20m,
                "Chaos Orb" => 1m,
                _ => 0m
            };
        }

        using var client = new Trade2FallbackClient(http, options, lf.CreateLogger<Trade2FallbackClient>(), TimeSpan.Zero);
        // Pass lowercase "of the" to verify canonical casing lookup from trade2/data/items
        var resolved = await client.QueryPriceAsync("Conquerors of Wraeclast", "Fragments of the Past", gemLevel: 20, CurrencyResolver, CancellationToken.None);

        Assert.Null(seenCookie);
        Assert.NotNull(seenSearchBody);
        Assert.Contains("\"Fragments Of The Past\"", seenSearchBody, StringComparison.Ordinal);
        Assert.Contains("\"gem_level\":{\"min\":20}", seenSearchBody, StringComparison.Ordinal);
        Assert.Contains("\"option\":\"exalted_divine\"", seenSearchBody, StringComparison.Ordinal);
        Assert.NotNull(resolved);
        // Prices in chaos: [1.2, 1.2, 2.0, 3.0] -> drop lowest (1.2) -> median of [1.2, 2.0, 3.0] = 2.0c
        Assert.Equal(2.0m, resolved!.Value.ChaosPrice);
        Assert.Equal(60, resolved.Value.TotalListings);
    }

    [Fact]
    public async Task QueryPriceAsync_FallsBackToAnyCurrency_WhenExaltedDivineHasNoListings()
    {
        List<string> searchBodies = [];
        using var handler = new DelegateHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/data/items", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"result":[{"id":"gem","entries":[{"type":"Concussive Runes"}]}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/search/poe2/", StringComparison.OrdinalIgnoreCase))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                searchBodies.Add(body);
                var hasExaltedDivine = body.Contains("exalted_divine", StringComparison.Ordinal);
                var respJson = hasExaltedDivine
                    ? """{"id":"empty1","total":0,"result":[]}"""
                    : """{"id":"fallback2","total":12,"result":["a1","a2"]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(respJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/fetch/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"result":[{"listing":{"price":{"amount":2,"currency":"chaos"}}},{"listing":{"price":{"amount":3,"currency":"chaos"}}}]}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var lf = new LoggerFactory();
        var options = new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions
        {
            League = "Conquerors of Wraeclast",
            EnableTrade2Fallback = true
        });

        using var client = new Trade2FallbackClient(http, options, lf.CreateLogger<Trade2FallbackClient>(), TimeSpan.Zero);
        var resolved = await client.QueryPriceAsync("Conquerors of Wraeclast", "Concussive Runes", null, static _ => 0m, CancellationToken.None);

        Assert.Equal(2, searchBodies.Count);
        Assert.Contains("exalted_divine", searchBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("exalted_divine", searchBodies[1], StringComparison.Ordinal);
        Assert.NotNull(resolved);
        Assert.Equal(2.5m, resolved!.Value.ChaosPrice);
        Assert.Equal(12, resolved.Value.TotalListings);
    }

    [Fact]
    public async Task InMemoryPricingCache_ResolvesSkillAndSupportPrefixedExactGems()
    {
        var snapshot = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["Divine Orb"] = 20m,
                ["Exalted Orb"] = 0.25m,
                ["Darktongue's Reproach"] = 140m
            },
            new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
            DivineOrbChaosValue: 20m,
            ExaltedOrbChaosValue: 0.25m);

        using var lf = new LoggerFactory();
        var options = new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions
        {
            League = "Conquerors of Wraeclast",
            DisplayCurrency = "chaos"
        });
        var cache = new InMemoryPricingCache(new FixedSnapshotSource(snapshot), options, lf.CreateLogger<InMemoryPricingCache>());
        await cache.RefreshAsync(CancellationToken.None);

        var quote = cache.TryGetPriceQuote("Support Level 20: Darktongue's Reproach", 1);
        Assert.NotNull(quote);
        Assert.Equal(140m, quote!.RepresentativeChaosValue);
    }

    [Fact]
    public void BugReportService_RedactsPoeSessionIdAndGithubToken()
    {
        var raw = """
        {
            "Pricing": {
                "League": "Conquerors of Wraeclast",
                "PoeSessionId": "super-secret-cookie"
            },
            "Update": {
                "GithubToken": "ghp_secret_token"
            }
        }
        """;

        var redacted = BugReportService.RedactSensitiveSettings(raw);

        Assert.DoesNotContain("super-secret-cookie", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_secret_token", redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }

    private sealed class FixedSnapshotSource(PricingSnapshot snapshot) : IPricingSource
    {
        public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["Conquerors of Wraeclast"]);

        public Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct) =>
            Task.FromResult(snapshot);
    }
}
