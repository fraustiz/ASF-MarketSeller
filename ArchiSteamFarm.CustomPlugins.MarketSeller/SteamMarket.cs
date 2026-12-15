using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Data;
using ArchiSteamFarm.Steam.Integration;
using ArchiSteamFarm.Web;
using ArchiSteamFarm.Web.Responses;
using SteamKit2;

namespace ArchiSteamFarm.CustomPlugins.MarketSeller;

internal sealed record OrderHistogram(uint? HighestBuyOrder, uint? LowestSellOrder, ImmutableArray<SellOrderLevel> SellOrderGraph);

internal sealed record OwnListing(ulong ListingID, uint AppID, ulong ContextID, ulong AssetID, string? MarketHashName, uint BuyerPrice, uint SellerPrice) {
	// Read from the item description attached to the listing, see ItemClassifier
	internal string? IconHash { get; init; }
	internal string? Name { get; init; }

	// From the listing itself: the price can only be changed again once its cooldown is over
	internal DateTime? CanRepriceAt { get; init; }
	internal uint CurrencyID { get; init; }

	internal EAssetRarity Rarity { get; init; }
	internal uint RealAppID { get; init; }
	internal EAssetType Type { get; init; }
}

internal sealed record ListingsPage(List<OwnListing> Listings, uint TotalCount);

internal readonly record struct SellResult(bool Success, bool NeedsConfirmation, string? Message);

// Answer to UpdateSellListingPrice, CooldownSeconds is set when Steam refuses because the price was changed recently (EResult 84)
internal readonly record struct PriceUpdateResult(bool Success, bool NeedsConfirmation, uint? CooldownSeconds, uint? EResult);

public sealed class MarketRateLimitedException : Exception {
	public MarketRateLimitedException() { }
	public MarketRateLimitedException(string message) : base(message) { }
	public MarketRateLimitedException(string message, Exception innerException) : base(message, innerException) { }
}

// Every call goes through a single process-wide throttle, since Steam rate-limits the market per IP, not per account
internal static class SteamMarket {
	internal static readonly TimeSpan RateLimitCooldown = TimeSpan.FromMinutes(15);

	private const byte ListingsPageSize = 100;

	// Steam answers market errors (e.g. sellitem failures) with 4xx/5xx codes and a JSON body we want to read, and a single try is enough
	private const EWebRequestOptions ErrorTolerantOptions = EWebRequestOptions.ReturnClientErrors | EWebRequestOptions.ReturnServerErrors | EWebRequestOptions.AllowInvalidBodyOnErrors;

	private static readonly Uri CommunityURL = ArchiWebHandler.SteamCommunityURL;

	// Steam rebuilt its market in December 2026: /market/mylistings, /market/itemordershistogram and /market/removelisting are gone.
	// The new site reads with queries (GET <route>?q=<action>&qp=<JSON array of arguments>) and writes with mutations
	// (POST <route> with {"m":<action>,"mp":[arguments]}), the kind of request goes in the x-valve-request-type header.
	// Both answer {"data":<result>}. /market/sellitem/ and /market/pricehistory/ still work as before.
	private static readonly Uri ActionsURL = new(CommunityURL, "/market/actions");
	private static readonly Uri OrderBookURL = new(CommunityURL, "/market/orderbook");
	private static readonly KeyValuePair<string, string>[] QueryHeaders = [new("x-valve-request-type", "queryAction")];
	private static readonly KeyValuePair<string, string>[] MutationHeaders = [new("x-valve-request-type", "mutationAction")];

	// Market writes go through Steam's web application firewall, which wants browser-like headers, and are never retried to avoid duplicates
	private const EWebRequestOptions MarketWriteOptions = ErrorTolerantOptions | EWebRequestOptions.SteamWafWorkarounds;
	private static readonly SemaphoreSlim RequestsSemaphore = new(1, 1);

	internal static DateTime RateLimitedUntil { get; private set; } = DateTime.MinValue;

	private static DateTime LastRequest = DateTime.MinValue;

	internal static async Task<List<OwnListing>?> GetMyListingsAsync(Bot bot, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);

		List<OwnListing> result = [];

		for (uint start = 0; ; start += ListingsPageSize) {
			// English type lines, see ItemClassifier
			Uri request = BuildQueryURL(ActionsURL, "QueryMyListings", $"[{start},{ListingsPageSize},{{\"category\":\"active\",\"bGetAllData\":true}}]", "english");

			ObjectResponse<JsonElement>? response = await Throttled(delay, () => bot.ArchiWebHandler.UrlGetToJsonObjectWithSession<JsonElement>(request, QueryHeaders, requestOptions: ErrorTolerantOptions)).ConfigureAwait(false);

			if (!TryGetData(response, out JsonElement data)) {
				bot.ArchiLogger.LogGenericWarning($"Pas de réponse lisible de Steam pour la liste de tes annonces (HTTP {(response != null ? (int) response.StatusCode : 0)})");

				return null;
			}

			// EResult, 1 is OK, 21 (NotLoggedOn) when the session expired
			if (GetUInt(data, "eResult") is { } eResult and not 1) {
				bot.ArchiLogger.LogGenericWarning($"Steam a refusé la lecture de tes annonces (EResult {eResult})");

				return null;
			}

			ListingsPage? page = ParseListings(data);

			if (page == null) {
				bot.ArchiLogger.LogGenericWarning("Format de réponse inattendu pour la liste de tes annonces Steam");

				return null;
			}

			result.AddRange(page.Listings);

			if ((page.Listings.Count == 0) || (start + ListingsPageSize >= page.TotalCount)) {
				return result;
			}
		}
	}

	// The order book is in the currency of the session's wallet
	internal static async Task<OrderHistogram?> GetOrderBookAsync(Bot bot, string marketHashName, ECurrencyCode currency, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentException.ThrowIfNullOrEmpty(marketHashName);

		Uri request = BuildQueryURL(OrderBookURL, "Load", $"[{Asset.SteamAppID},{EncodeJsonString(marketHashName)}]");

		ObjectResponse<JsonElement>? response = await Throttled(delay, () => bot.ArchiWebHandler.WebBrowser.UrlGetToJsonObject<JsonElement>(request, QueryHeaders, requestOptions: ErrorTolerantOptions)).ConfigureAwait(false);

		if (!TryGetData(response, out JsonElement data)) {
			return null;
		}

		OrderHistogram? book = ParseOrderBook(data, out uint? bookCurrency);

		if ((book != null) && bookCurrency.HasValue && (bookCurrency.Value != (uint) currency)) {
			bot.ArchiLogger.LogGenericWarning($"Carnet d'ordres de {marketHashName} dans la devise {bookCurrency.Value} au lieu de {currency}, ignoré");

			return null;
		}

		return book;
	}

	internal static async Task<List<PriceHistoryEntry>?> GetPriceHistoryAsync(Bot bot, string marketHashName, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentException.ThrowIfNullOrEmpty(marketHashName);

		Uri request = new(CommunityURL, $"/market/pricehistory/?appid={Asset.SteamAppID}&market_hash_name={Uri.EscapeDataString(marketHashName)}");

		ObjectResponse<JsonElement>? response = await Throttled(delay, () => bot.ArchiWebHandler.UrlGetToJsonObjectWithSession<JsonElement>(request, requestOptions: ErrorTolerantOptions)).ConfigureAwait(false);

		if (response?.Content is not { ValueKind: JsonValueKind.Object } json || !GetBool(json, "success")) {
			return null;
		}

		List<PriceHistoryEntry> result = [];

		if (!TryGetMember(json, "prices", out JsonElement prices) || (prices.ValueKind != JsonValueKind.Array)) {
			return result;
		}

		foreach (JsonElement entry in prices.EnumerateArray()) {
			if ((entry.ValueKind != JsonValueKind.Array) || (entry.GetArrayLength() < 3) || (entry[0].ValueKind != JsonValueKind.String) || !TryGetDecimal(entry[1], out decimal price) || !TryGetDecimal(entry[2], out decimal volume)) {
				continue;
			}

			if (TryParseHistoryDate(entry[0].GetString(), out DateTime date)) {
				result.Add(new PriceHistoryEntry(date, price, (uint) Math.Clamp(volume, 0, uint.MaxValue)));
			}
		}

		return result;
	}

	internal static async Task<bool> RemoveListingAsync(Bot bot, ulong listingID, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentOutOfRangeException.ThrowIfZero(listingID);

		string body = $"{{\"m\":\"CancelSellListing\",\"mp\":[\"{listingID.ToString(CultureInfo.InvariantCulture)}\"]}}";
		Uri referer = new(CommunityURL, "/market/");

		ObjectResponse<JsonElement>? response = await Throttled(
			delay, async () => {
				using StringContent content = new(body, Encoding.UTF8, "application/json");

				return await bot.ArchiWebHandler.WebBrowser.UrlPostToJsonObject<JsonElement, StringContent>(ActionsURL, MutationHeaders, content, referer, ErrorTolerantOptions, 1).ConfigureAwait(false);
			}
		).ConfigureAwait(false);

		// EResult, 1 is OK
		return TryGetData(response, out JsonElement data) && (data.ValueKind == JsonValueKind.Number) && data.TryGetUInt64(out ulong eResult) && (eResult == 1);
	}

	// sellerPrice is what we receive per unit, like for sellitem. Lowering a price needs a mobile confirmation (EMobileConfirmationType.MarketListingPrice)
	internal static async Task<PriceUpdateResult?> UpdateListingPriceAsync(Bot bot, ulong listingID, uint sellerPrice, uint currencyID, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentOutOfRangeException.ThrowIfZero(listingID);
		ArgumentOutOfRangeException.ThrowIfZero(sellerPrice);
		ArgumentOutOfRangeException.ThrowIfZero(currencyID);

		string body = string.Create(CultureInfo.InvariantCulture, $"{{\"m\":\"UpdateSellListingPrice\",\"mp\":[\"{listingID}\",{sellerPrice},{currencyID}]}}");
		Uri referer = new(CommunityURL, "/market/");

		ObjectResponse<JsonElement>? response = await Throttled(
			delay, async () => {
				using StringContent content = new(body, Encoding.UTF8, "application/json");

				return await bot.ArchiWebHandler.WebBrowser.UrlPostToJsonObject<JsonElement, StringContent>(ActionsURL, MutationHeaders, content, referer, ErrorTolerantOptions, 1).ConfigureAwait(false);
			}
		).ConfigureAwait(false);

		return TryGetData(response, out JsonElement data) ? ParsePriceUpdate(data) : null;
	}

	// data of UpdateSellListingPrice: {"eResult":1,"eUpdateResult":1,"bRequiresConfirmation":true,"eConfirmationMethod":2,"nPrice":63,"csecCooldown":...}
	internal static PriceUpdateResult? ParsePriceUpdate(JsonElement data) {
		if (data.ValueKind != JsonValueKind.Object) {
			return null;
		}

		uint? eResult = GetUInt(data, "eResult");

		// The outcome of the update itself is in eUpdateResult when the call went through
		uint? outcome = eResult == 1 ? GetUInt(data, "eUpdateResult") : eResult;

		return outcome switch {
			1 => new PriceUpdateResult(true, GetBool(data, "bRequiresConfirmation"), null, 1),
			84 => new PriceUpdateResult(false, false, GetUInt(data, "csecCooldown") ?? 0, 84),
			_ => new PriceUpdateResult(false, false, null, outcome)
		};
	}

	internal static async Task<SellResult> SellItemAsync(Bot bot, ulong assetID, uint amount, uint sellerPrice, ushort delay) {
		ArgumentNullException.ThrowIfNull(bot);
		ArgumentOutOfRangeException.ThrowIfZero(assetID);
		ArgumentOutOfRangeException.ThrowIfZero(amount);
		ArgumentOutOfRangeException.ThrowIfZero(sellerPrice);

		Uri request = new(CommunityURL, "/market/sellitem/");
		Uri referer = new(CommunityURL, "/market/");

		// Extra entry for sessionID
		Dictionary<string, string> data = new(6, StringComparer.Ordinal) {
			{ "appid", Asset.SteamAppID.ToString(CultureInfo.InvariantCulture) },
			{ "contextid", Asset.SteamCommunityContextID.ToString(CultureInfo.InvariantCulture) },
			{ "assetid", assetID.ToString(CultureInfo.InvariantCulture) },
			{ "amount", amount.ToString(CultureInfo.InvariantCulture) },
			{ "price", sellerPrice.ToString(CultureInfo.InvariantCulture) }
		};

		ObjectResponse<JsonElement>? response = await Throttled(delay, () => bot.ArchiWebHandler.UrlPostToJsonObjectWithSession<JsonElement>(request, data: data, referer: referer, requestOptions: MarketWriteOptions, maxTries: 1)).ConfigureAwait(false);

		if (response == null) {
			return new SellResult(false, false, "pas de réponse de Steam");
		}

		if (response.Content.ValueKind != JsonValueKind.Object) {
			return new SellResult(false, false, $"réponse invalide de Steam (HTTP {(int) response.StatusCode})");
		}

		JsonElement json = response.Content;

		return new SellResult(GetBool(json, "success"), GetBool(json, "requires_confirmation") || GetBool(json, "needs_mobile_confirmation"), GetString(json, "message"));
	}

	// data of QueryMyListings: {"eResult":1,"rgItems":[{"listing":{...},"description":{...}}],"cTotal":9}
	internal static ListingsPage? ParseListings(JsonElement data) {
		if (!TryGetMember(data, "rgItems", out JsonElement items) || (items.ValueKind != JsonValueKind.Array)) {
			return null;
		}

		List<OwnListing> result = [];

		foreach (JsonElement item in items.EnumerateArray()) {
			if (!TryGetMember(item, "listing", out JsonElement listing) || (listing.ValueKind != JsonValueKind.Object) || !TryGetMember(listing, "asset", out JsonElement asset) || (asset.ValueKind != JsonValueKind.Object)) {
				continue;
			}

			ulong? listingID = GetULong(listing, "listingid");
			uint? appID = GetUInt(asset, "appid");
			ulong? contextID = GetULong(asset, "contextid");
			ulong? assetID = GetULong(asset, "id");

			// "price" is what we receive, "fee" is the sum of Steam and publisher fees
			uint? sellerPrice = GetUInt(listing, "price");
			uint? fee = GetUInt(listing, "fee");

			if (listingID is not > 0 || appID is not > 0 || contextID is not > 0 || assetID is not > 0 || sellerPrice is not > 0 || !fee.HasValue) {
				continue;
			}

			JsonElement? description = TryGetMember(item, "description", out JsonElement descriptionJson) && (descriptionJson.ValueKind == JsonValueKind.Object) ? descriptionJson : null;

			ulong? canRepriceAt = GetULong(listing, "time_can_reprice");

			result.Add(
				WithDescription(new OwnListing(listingID.Value, appID.Value, contextID.Value, assetID.Value, null, sellerPrice.Value + fee.Value, sellerPrice.Value), description) with {
					CanRepriceAt = canRepriceAt is > 0 and <= int.MaxValue ? DateTime.UnixEpoch.AddSeconds(canRepriceAt.Value) : null,
					CurrencyID = GetUInt(listing, "currencyid") ?? 0
				}
			);
		}

		return new ListingsPage(result, GetUInt(data, "cTotal") ?? (uint) result.Count);
	}

	// data of /market/orderbook Load: {"success":true,"data":{"amtMaxBuyOrder":59,"amtMinSellOrder":61,"eCurrency":3,"rgCompactSellOrders":[price,quantity,price,quantity,...],...}}
	// Prices are in cents (what the buyer pays), quantities are per price level and not cumulative
	internal static OrderHistogram? ParseOrderBook(JsonElement data, out uint? currency) {
		currency = null;

		if (!GetBool(data, "success") || !TryGetMember(data, "data", out JsonElement book) || (book.ValueKind != JsonValueKind.Object)) {
			return null;
		}

		currency = GetUInt(book, "eCurrency");

		ImmutableArray<SellOrderLevel>.Builder graph = ImmutableArray.CreateBuilder<SellOrderLevel>();

		if (TryGetMember(book, "rgCompactSellOrders", out JsonElement sellOrders) && (sellOrders.ValueKind == JsonValueKind.Array)) {
			uint cumulativeQuantity = 0;
			int length = sellOrders.GetArrayLength();

			for (int i = 0; i + 1 < length; i += 2) {
				if ((sellOrders[i].ValueKind != JsonValueKind.Number) || !sellOrders[i].TryGetUInt64(out ulong price) || (price is 0 or > uint.MaxValue) || (sellOrders[i + 1].ValueKind != JsonValueKind.Number) || !sellOrders[i + 1].TryGetUInt64(out ulong quantity)) {
					continue;
				}

				cumulativeQuantity = (uint) Math.Min(uint.MaxValue, cumulativeQuantity + quantity);
				graph.Add(new SellOrderLevel((uint) price, cumulativeQuantity));
			}
		}

		return new OrderHistogram(GetUInt(book, "amtMaxBuyOrder") is > 0 and var buy ? buy : null, GetUInt(book, "amtMinSellOrder") is > 0 and var sell ? sell : null, graph.ToImmutable());
	}

	internal static bool TryParseHistoryDate(string? text, out DateTime date) {
		date = default;

		if (string.IsNullOrEmpty(text)) {
			return false;
		}

		// "Oct 04 2026 01: +0"
		int separator = text.IndexOf(':', StringComparison.Ordinal);

		if (separator > 0) {
			text = text[..separator];
		}

		return DateTime.TryParseExact(text, "MMM dd yyyy HH", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date);
	}

	private static bool GetBool(JsonElement json, string propertyName) {
		if (!TryGetMember(json, propertyName, out JsonElement value)) {
			return false;
		}

		return value.ValueKind switch {
			JsonValueKind.True => true,
			JsonValueKind.Number => value.TryGetInt64(out long number) && (number != 0),
			JsonValueKind.String => value.GetString() is "1" or "true",
			_ => false
		};
	}

	private static string? GetString(JsonElement json, string propertyName) => TryGetMember(json, propertyName, out JsonElement value) && (value.ValueKind == JsonValueKind.String) ? value.GetString() : null;

	private static uint? GetUInt(JsonElement json, string propertyName) {
		ulong? value = GetULong(json, propertyName);

		return value <= uint.MaxValue ? (uint) value.Value : null;
	}

	private static ulong? GetULong(JsonElement json, string propertyName) {
		if (!TryGetMember(json, propertyName, out JsonElement value)) {
			return null;
		}

		return value.ValueKind switch {
			JsonValueKind.Number when value.TryGetUInt64(out ulong number) => number,
			JsonValueKind.String when ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong number) => number,
			_ => null
		};
	}

	private static OwnListing WithDescription(OwnListing listing, JsonElement? description) {
		string? marketHashName = listing.MarketHashName ?? (description.HasValue ? GetString(description.Value, "market_hash_name") : null);

		if (!description.HasValue) {
			return listing with { MarketHashName = marketHashName, RealAppID = ItemClassifier.GetRealAppID(null, marketHashName) };
		}

		JsonElement item = description.Value;
		(EAssetType type, EAssetRarity rarity) = ItemClassifier.Classify(GetString(item, "type"), marketHashName);

		return listing with {
			IconHash = GetString(item, "icon_url") is { Length: > 0 } iconHash ? iconHash : null,
			MarketHashName = marketHashName,
			Name = GetString(item, "name") is { Length: > 0 } name ? name : null,
			Rarity = rarity,
			RealAppID = ItemClassifier.GetRealAppID(GetUInt(item, "market_fee_app"), marketHashName),
			Type = type
		};
	}

	private static Uri BuildQueryURL(Uri route, string action, string parameters, string? language = null) {
		string languageParameter = language != null ? $"l={language}&" : "";

		return new Uri($"{route}?{languageParameter}q={action}&qp={Uri.EscapeDataString(parameters)}");
	}

	// Done by hand, JSON serialization of arbitrary objects isn't available in ASF's trimmed build
	internal static string EncodeJsonString(string text) {
		ArgumentNullException.ThrowIfNull(text);

		StringBuilder builder = new(text.Length + 2);
		builder.Append('"');

		foreach (char character in text) {
			switch (character) {
				case '"':
					builder.Append("\\\"");

					break;
				case '\\':
					builder.Append("\\\\");

					break;
				case < ' ':
					builder.Append(CultureInfo.InvariantCulture, $"\\u{(int) character:x4}");

					break;
				default:
					builder.Append(character);

					break;
			}
		}

		return builder.Append('"').ToString();
	}

	private static bool TryGetData(ObjectResponse<JsonElement>? response, out JsonElement data) {
		data = default;

		return response?.Content is { ValueKind: JsonValueKind.Object } json && TryGetMember(json, "data", out data);
	}

	private static async Task<T> Throttled<T>(ushort delay, Func<Task<T>> request) {
		await RequestsSemaphore.WaitAsync().ConfigureAwait(false);

		try {
			if (DateTime.UtcNow < RateLimitedUntil) {
				throw new MarketRateLimitedException();
			}

			TimeSpan wait = LastRequest.AddMilliseconds(delay) - DateTime.UtcNow;

			if (wait > TimeSpan.Zero) {
				await Task.Delay(wait).ConfigureAwait(false);
			}

			T result;

			try {
				result = await request().ConfigureAwait(false);
			} finally {
				LastRequest = DateTime.UtcNow;
			}

			if (result is BasicResponse { StatusCode: HttpStatusCode.TooManyRequests }) {
				RateLimitedUntil = DateTime.UtcNow + RateLimitCooldown;

				if (result is IAsyncDisposable disposable) {
					await disposable.DisposeAsync().ConfigureAwait(false);
				}

				throw new MarketRateLimitedException();
			}

			return result;
		} finally {
			RequestsSemaphore.Release();
		}
	}

	// JsonElement.TryGetProperty() is trimmed away from ASF's Docker image (trimmed build), so properties are looked up by hand
	private static bool TryGetMember(JsonElement json, string propertyName, out JsonElement value) {
		if (json.ValueKind == JsonValueKind.Object) {
			foreach (JsonProperty property in json.EnumerateObject()) {
				if (property.Name == propertyName) {
					value = property.Value;

					return true;
				}
			}
		}

		value = default;

		return false;
	}

	private static bool TryGetDecimal(JsonElement json, out decimal value) {
		value = 0;

		return json.ValueKind switch {
			JsonValueKind.Number => json.TryGetDecimal(out value),
			JsonValueKind.String => decimal.TryParse(json.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
			_ => false
		};
	}
}
