using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.Pricing;
using Xunit;

namespace RuneshapePriceChecker.Tests.Pricing;

public class GggCurrencyExchangeClientTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 13, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public void BuildSnapshotFromHours_ComputesRatesAndNew10ItemPricesInChaos()
    {
        var baseItems = new Dictionary<string, GggCurrencyExchangeClient.BaseItemInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [GggCurrencyExchangeClient.ChaosOrbId] = new("Chaos Orb", "StackableCurrency"),
            [GggCurrencyExchangeClient.ExaltedOrbId] = new("Exalted Orb", "StackableCurrency"),
            [GggCurrencyExchangeClient.DivineOrbId] = new("Divine Orb", "StackableCurrency"),
            ["Metadata/Items/SoulCores/RuneBlade"] = new("Ancient Rune of Blades", "SoulCore"),
            ["Metadata/Items/Gems/Darktongue"] = new("Darktongue's Reproach", "Support Skill Gem"),
            ["Metadata/Items/Currency/CrimsonIron"] = new("Crimson Iron", "StackableCurrency"),
        };

        var hour1 = new List<GggCurrencyExchangeClient.CxTrade>
        {
            // 1 Divine = 20 Chaos, 1 Exalt = 0.25 Chaos
            new(GggCurrencyExchangeClient.DivineOrbId, GggCurrencyExchangeClient.ChaosOrbId, 100m, 2000m),
            new(GggCurrencyExchangeClient.ExaltedOrbId, GggCurrencyExchangeClient.ChaosOrbId, 400m, 100m),
            // 10 Ancient Rune of Blades for 20 Exalted = 2 ex = 0.5c each
            new("Metadata/Items/SoulCores/RuneBlade", GggCurrencyExchangeClient.ExaltedOrbId, 10m, 20m),
            // 6 Darktongue's Reproach for 42 Divines = 7 div = 140c each
            new("Metadata/Items/Gems/Darktongue", GggCurrencyExchangeClient.DivineOrbId, 6m, 42m),
            // 100 Crimson Iron for 100 Exalted = 1 ex = 0.25c each
            new("Metadata/Items/Currency/CrimsonIron", GggCurrencyExchangeClient.ExaltedOrbId, 100m, 100m),
        };

        var snapshot = GggCurrencyExchangeClient.BuildSnapshotFromHours([hour1], baseItems);

        Assert.Equal(20m, snapshot.DivineOrbChaosValue);
        Assert.Equal(0.25m, snapshot.ExaltedOrbChaosValue);
        Assert.Equal(0.5m, snapshot.ExactPrices["Ancient Rune of Blades"]);
        Assert.Equal(140m, snapshot.ExactPrices["Darktongue's Reproach"]);
        Assert.Equal(0.25m, snapshot.ExactPrices["Crimson Iron"]);
        Assert.Equal(10, snapshot.ItemQuantities!["Ancient Rune of Blades"]);
        Assert.Equal(6, snapshot.ItemQuantities!["Darktongue's Reproach"]);
    }

    [Fact]
    public async Task FetchPricesAsync_FetchesFromHttpAndCachesHoursOnDisk()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"rstest-cx-{Guid.NewGuid():N}");
        try
        {
            var prevHour = new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var baseItemsJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [GggCurrencyExchangeClient.ChaosOrbId] = new { name = "Chaos Orb", item_class = "StackableCurrency" },
                [GggCurrencyExchangeClient.ExaltedOrbId] = new { name = "Exalted Orb", item_class = "StackableCurrency" },
                [GggCurrencyExchangeClient.DivineOrbId] = new { name = "Divine Orb", item_class = "StackableCurrency" },
                ["Metadata/Items/SoulCores/RuneLib"] = new { name = "Rune of Liberation", item_class = "SoulCore" }
            });

            var digestJson = JsonSerializer.Serialize(new
            {
                next_change_id = prevHour + 3600,
                markets = new object[]
                {
                    new
                    {
                        league = "Conquerors of Wraeclast",
                        market_pair = new[] { GggCurrencyExchangeClient.DivineOrbId, GggCurrencyExchangeClient.ChaosOrbId },
                        volume_traded = new Dictionary<string, decimal>
                        {
                            [GggCurrencyExchangeClient.DivineOrbId] = 10m,
                            [GggCurrencyExchangeClient.ChaosOrbId] = 220m
                        }
                    },
                    new
                    {
                        league = "Conquerors of Wraeclast",
                        market_pair = new[] { GggCurrencyExchangeClient.ExaltedOrbId, GggCurrencyExchangeClient.ChaosOrbId },
                        volume_traded = new Dictionary<string, decimal>
                        {
                            [GggCurrencyExchangeClient.ExaltedOrbId] = 500m,
                            [GggCurrencyExchangeClient.ChaosOrbId] = 100m
                        }
                    },
                    new
                    {
                        league = "Conquerors of Wraeclast",
                        market_pair = new[] { "Metadata/Items/SoulCores/RuneLib", GggCurrencyExchangeClient.ChaosOrbId },
                        volume_traded = new Dictionary<string, decimal>
                        {
                            ["Metadata/Items/SoulCores/RuneLib"] = 10m,
                            [GggCurrencyExchangeClient.ChaosOrbId] = 30m
                        }
                    },
                    new
                    {
                        league = "Standard",
                        market_pair = new[] { "Metadata/Items/SoulCores/RuneLib", GggCurrencyExchangeClient.ChaosOrbId },
                        volume_traded = new Dictionary<string, decimal>
                        {
                            ["Metadata/Items/SoulCores/RuneLib"] = 10m,
                            [GggCurrencyExchangeClient.ChaosOrbId] = 9999m
                        }
                    }
                }
            });

            using var handler = new RouteHttpHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["https://repoe-fork.github.io/poe2/base_items.min.json"] = baseItemsJson,
                [$"https://web.poecdn.com/api/currency-exchange/poe2/{prevHour}"] = digestJson
            });
            using var http = new HttpClient(handler);
            using var lf = new LoggerFactory();
            var client = new GggCurrencyExchangeClient(http, lf.CreateLogger<GggCurrencyExchangeClient>(), tempCache, () => FixedUtcNow);

            var snapshot = await client.FetchPricesAsync("Conquerors of Wraeclast", CancellationToken.None);

            Assert.Equal(22m, snapshot.DivineOrbChaosValue);
            Assert.Equal(0.2m, snapshot.ExaltedOrbChaosValue);
            Assert.Equal(3m, snapshot.ExactPrices["Rune of Liberation"]);
            Assert.True(File.Exists(Path.Combine(tempCache, "base_items.json.gz")));
            Assert.True(File.Exists(Path.Combine(tempCache, "hours", $"{prevHour}.json.gz")));
        }
        finally
        {
            try { Directory.Delete(tempCache, true); } catch { }
        }
    }

    [Fact]
    public void MergeWithFallback_PreservesPrimaryAndAddsMissingFallbackItems()
    {
        var primary = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["Divine Orb"] = 21.5m,
                ["Aldur's Legacy"] = 300m
            },
            new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
            DivineOrbChaosValue: 21.5m,
            ExaltedOrbChaosValue: 0.22m,
            ItemQuantities: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Divine Orb"] = 40000
            });

        var fallback = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["Divine Orb"] = 22.0m,
                ["Aldur's Legacy"] = 999m,
                ["Darktongue's Reproach"] = 150m,
                ["Rune of Liberation"] = 3.0m
            },
            new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase),
            DivineOrbChaosValue: 22.0m,
            ExaltedOrbChaosValue: 0.21m,
            ItemQuantities: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Darktongue's Reproach"] = 6,
                ["Rune of Liberation"] = 99
            });

        var merged = PricingSourceRouter.MergeWithFallback(primary, fallback, out var added);

        Assert.Equal(2, added);
        Assert.Equal(21.5m, merged.ExactPrices["Divine Orb"]);
        Assert.Equal(300m, merged.ExactPrices["Aldur's Legacy"]);
        Assert.Equal(150m, merged.ExactPrices["Darktongue's Reproach"]);
        Assert.Equal(3.0m, merged.ExactPrices["Rune of Liberation"]);
        Assert.Equal(99, merged.ItemQuantities!["Rune of Liberation"]);
    }

    private sealed class RouteHttpHandler(Dictionary<string, string> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (routes.TryGetValue(url, out var body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
