using System;
using System.Linq;
using System.Text.Json;
using ArchiSteamFarm.Steam.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ArchiSteamFarm.CustomPlugins.MarketSeller.Tests;

#pragma warning disable CA1812 // False positive, the class is used during MSTest
[TestClass]
internal sealed class SteamMarketTests {
	[TestMethod]
	public void HistoryDateIsParsedAsUtc() {
		Assert.IsTrue(SteamMarket.TryParseHistoryDate("Oct 04 2026 01: +0", out DateTime date));
		Assert.AreEqual(new DateTime(2026, 10, 4, 1, 0, 0, DateTimeKind.Utc), date);
		Assert.AreEqual(DateTimeKind.Utc, date.Kind);
		Assert.IsFalse(SteamMarket.TryParseHistoryDate("not a date", out _));
	}

	[TestMethod]
	public void ListingsAreParsed() {
		const string json = """
			{
				"eResult": 1,
				"cTotal": 9,
				"rgItems": [
					{
						"listing": { "listingid": "123", "price": "64", "fee": "9", "currencyid": "2003", "time_can_reprice": 1796245044, "asset": { "appid": 753, "contextid": "6", "id": "456", "amount": "1" } },
						"description": { "appid": 753, "market_hash_name": "1581770-The Circle (Foil)", "name": "The Circle (Foil)", "type": "SpellForce: Conquest of Eo Foil Trading Card", "icon_url": "abc", "market_fee_app": 1581770 },
						"market_low": 72
					}
				]
			}
			""";

		using JsonDocument document = JsonDocument.Parse(json);

		ListingsPage? page = SteamMarket.ParseListings(document.RootElement);

		Assert.IsNotNull(page);
		Assert.AreEqual(9U, page.TotalCount);
		Assert.HasCount(1, page.Listings);
		Assert.AreEqual(new OwnListing(123, 753, 6, 456, "1581770-The Circle (Foil)", 73, 64) { CanRepriceAt = DateTime.UnixEpoch.AddSeconds(1796245044), CurrencyID = 2003, IconHash = "abc", Name = "The Circle (Foil)", Rarity = EAssetRarity.Common, RealAppID = 1581770, Type = EAssetType.FoilTradingCard }, page.Listings[0]);
	}

	[TestMethod]
	public void ListingsWithoutDescriptionKeepTheirIDs() {
		const string json = """{ "eResult": 1, "rgItems": [ { "listing": { "listingid": 123, "price": 8, "fee": 2, "asset": { "appid": "753", "contextid": "6", "id": "456" } } } ] }""";

		using JsonDocument document = JsonDocument.Parse(json);

		ListingsPage? page = SteamMarket.ParseListings(document.RootElement);

		Assert.IsNotNull(page);
		Assert.AreEqual(1U, page.TotalCount);
		Assert.AreEqual(new OwnListing(123, 753, 6, 456, null, 10, 8), page.Listings[0]);
	}

	[TestMethod]
	public void UnknownListingsFormatIsRejected() {
		using JsonDocument document = JsonDocument.Parse("""{"eResult": 1}""");

		Assert.IsNull(SteamMarket.ParseListings(document.RootElement));
	}

	[TestMethod]
	public void OrderBookIsParsedWithCumulativeQuantities() {
		const string json = """{ "success": true, "data": { "amtMaxBuyOrder": 40, "amtMinSellOrder": 72, "eCurrency": 3, "rgCompactBuyOrders": [40, 1, 37, 1], "rgCompactSellOrders": [72, 1, 73, 2, 74, 5] } }""";

		using JsonDocument document = JsonDocument.Parse(json);

		OrderHistogram? book = SteamMarket.ParseOrderBook(document.RootElement, out uint? currency);

		Assert.IsNotNull(book);
		Assert.AreEqual(3U, currency);
		Assert.AreEqual(40U, book.HighestBuyOrder);
		Assert.AreEqual(72U, book.LowestSellOrder);
		CollectionAssert.AreEqual(new[] { new SellOrderLevel(72, 1), new SellOrderLevel(73, 3), new SellOrderLevel(74, 8) }, book.SellOrderGraph.ToArray());
	}

	[TestMethod]
	public void EmptyOrderBookHasNoPrices() {
		using JsonDocument document = JsonDocument.Parse("""{ "success": true, "data": { "eCurrency": 3, "cBuyOrders": 0, "cSellOrders": 0 } }""");

		OrderHistogram? book = SteamMarket.ParseOrderBook(document.RootElement, out _);

		Assert.IsNotNull(book);
		Assert.IsNull(book.HighestBuyOrder);
		Assert.IsNull(book.LowestSellOrder);
		Assert.IsEmpty(book.SellOrderGraph);
	}

	[TestMethod]
	public void FailedOrderBookIsRejected() {
		using JsonDocument document = JsonDocument.Parse("""{ "success": false }""");

		Assert.IsNull(SteamMarket.ParseOrderBook(document.RootElement, out _));
	}

	[TestMethod]
	public void PriceUpdateIsParsed() {
		using JsonDocument lowered = JsonDocument.Parse("""{ "eResult": 1, "eUpdateResult": 1, "bRequiresConfirmation": true, "eConfirmationMethod": 2, "nPrice": 63 }""");
		using JsonDocument raised = JsonDocument.Parse("""{ "eResult": 1, "eUpdateResult": 1, "bRequiresConfirmation": false, "nPrice": 70 }""");
		using JsonDocument cooldown = JsonDocument.Parse("""{ "eResult": 1, "eUpdateResult": 84, "csecCooldown": 3600 }""");
		using JsonDocument refused = JsonDocument.Parse("""{ "eResult": 8 }""");

		Assert.AreEqual(new PriceUpdateResult(true, true, null, 1), SteamMarket.ParsePriceUpdate(lowered.RootElement));
		Assert.AreEqual(new PriceUpdateResult(true, false, null, 1), SteamMarket.ParsePriceUpdate(raised.RootElement));
		Assert.AreEqual(new PriceUpdateResult(false, false, 3600, 84), SteamMarket.ParsePriceUpdate(cooldown.RootElement));
		Assert.AreEqual(new PriceUpdateResult(false, false, null, 8), SteamMarket.ParsePriceUpdate(refused.RootElement));
	}

	[TestMethod]
	public void JsonStringsAreEscaped() {
		const string name = "753-\"Quoted\" \\ name\n";

		Assert.AreEqual("\"753-\\\"Quoted\\\" \\\\ name\\u000a\"", SteamMarket.EncodeJsonString(name));

		using JsonDocument document = JsonDocument.Parse(SteamMarket.EncodeJsonString(name));

		Assert.AreEqual(name, document.RootElement.GetString());
	}
}
#pragma warning restore CA1812 // False positive, the class is used during MSTest
