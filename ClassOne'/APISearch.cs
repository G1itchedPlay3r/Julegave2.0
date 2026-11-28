using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClassOne_;

public sealed record ProductPageOffer(
    string Name,
    string Seller,
    string Price,
    string Url);

public sealed record MonitoredProduct(
    int Id,
    string Name,
    float Price,
    string PageUrl);

public sealed class APISearch : BackgroundService
{
    public const string HttpUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);
    private static readonly Regex OfferGroupRegex = new(
        """<div\b(?=[^>]*\bdata-testid\s*=\s*["']offer-group["'])[^>]*>(?<content>[\s\S]*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnchorRegex = new(
        @"<a\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AttributeRegex = new(
        """(?<name>[^\s=/>]+)\s*=\s*(?:"(?<double>[^"]*)"|'(?<single>[^']*)'|(?<unquoted>[^\s>]+))""",
        RegexOptions.Compiled);
    private static readonly Regex PriceRegex = new(
        @"(?:Pris:\s*)?(?<amount>[\d.,\s\u00a0]+?)\s*(?<currency>kr\.?|DKK|EUR|USD|€|\$|£)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SellerRegex = new(
        @"Åbn tilbud fra\s+(?<seller>.*?)\.\s*Pris:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JsonLdScriptRegex = new(
        """<script\b(?=[^>]*\btype\s*=\s*["']application/ld\+json(?:\s*;[^"']*)?["'])[^>]*>(?<json>[\s\S]*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<APISearch> _logger;
    private readonly SqliteStore _store;

    public APISearch(
        IHttpClientFactory httpClientFactory,
        ILogger<APISearch> logger,
        SqliteStore store)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _store = store;
    }

    public static Uri ValidateUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Enter a valid website URL beginning with http:// or https://.");
        }

        return uri;
    }

    public static async Task<ProductPageOffer?> FindBestOfferAsync(
        string pageUrl,
        CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent);
        return await FindBestOfferAsync(client, ValidateUrl(pageUrl), cancellationToken);
    }

    public static bool TryParsePrice(string priceText, out float price)
    {
        var priceMatch = PriceRegex.Match(priceText);
        if (priceMatch.Success &&
            decimal.TryParse(
                priceMatch.Groups["amount"].Value.Trim(),
                NumberStyles.Number,
                CultureInfo.GetCultureInfo("da-DK"),
                out var amount) &&
            amount >= 0)
        {
            price = (float)amount;
            return float.IsFinite(price);
        }

        price = 0;
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                await CheckSavedProductsAsync(stoppingToken);
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckSavedProductsAsync(CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(nameof(APISearch));
        foreach (var group in _store.GetMonitoredProducts()
                     .GroupBy(gift => gift.PageUrl, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var gifts = group.ToArray();
            try
            {
                var offer = await FindBestOfferAsync(
                    client,
                    ValidateUrl(group.Key),
                    cancellationToken);
                if (offer is null || !TryParsePrice(offer.Price, out var newPrice))
                {
                    _logger.LogWarning(
                        "Could not find a priced offer at {PageUrl}.",
                        group.Key);
                    continue;
                }

                foreach (var gift in gifts)
                {
                    _store.UpdateMonitoredProduct(gift.Id, newPrice, offer.Url);
                    if (gift.Price != newPrice)
                    {
                        _logger.LogInformation(
                            "Price changed for {GiftName}: {OldPrice} -> {NewPrice}.",
                            gift.Name,
                            gift.Price,
                            newPrice);
                    }
                }
            }
            catch (HttpRequestException exception)
            {
                _logger.LogError(
                    exception,
                    "Could not retrieve product page {PageUrl}.",
                    group.Key);
            }
            catch (JsonException exception)
            {
                _logger.LogError(
                    exception,
                    "Could not parse structured product data at {PageUrl}.",
                    group.Key);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(
                    "The request to {PageUrl} timed out.",
                    group.Key);
            }
        }
    }

    private static async Task<ProductPageOffer?> FindBestOfferAsync(
        HttpClient client,
        Uri pageUri,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(pageUri, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            throw new HttpRequestException(
                "The server returned HTTP 202 Accepted without the product page.",
                null,
                response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(cancellationToken);

        var offers = ParseOffers(html, pageUri).ToList();
        offers.AddRange(ParseJsonLdOffers(html, pageUri, out var hasMalformedJsonLd));
        if (offers.Count == 0 && hasMalformedJsonLd)
        {
            throw new JsonException("The product page contained malformed Schema.org JSON-LD.");
        }

        ProductPageOffer? bestOffer = null;
        var bestPrice = float.MaxValue;
        foreach (var offer in offers)
        {
            if (TryParsePrice(offer.Price, out var price) && price < bestPrice)
            {
                bestOffer = offer;
                bestPrice = price;
            }
        }

        return bestOffer;
    }

    private static IReadOnlyList<ProductPageOffer> ParseOffers(string html, Uri pageUri)
    {
        var offers = new List<ProductPageOffer>();
        foreach (Match groupMatch in OfferGroupRegex.Matches(html))
        {
            foreach (Match anchorMatch in AnchorRegex.Matches(groupMatch.Groups["content"].Value))
            {
                var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match attributeMatch in AttributeRegex.Matches(anchorMatch.Value))
                {
                    var attributeName = attributeMatch.Groups["name"].Value;
                    var value = attributeMatch.Groups["double"].Success
                        ? attributeMatch.Groups["double"].Value
                        : attributeMatch.Groups["single"].Success
                            ? attributeMatch.Groups["single"].Value
                            : attributeMatch.Groups["unquoted"].Value;
                    attributes[attributeName] = WebUtility.HtmlDecode(value);
                }

                if (!attributes.TryGetValue("href", out var href) ||
                    !attributes.TryGetValue("title", out var name) ||
                    !attributes.TryGetValue("aria-label", out var ariaLabel) ||
                    string.IsNullOrWhiteSpace(name) ||
                    !Uri.TryCreate(pageUri, href, out var offerUri) ||
                    (offerUri.Scheme != Uri.UriSchemeHttp && offerUri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                var priceMatch = PriceRegex.Match(ariaLabel);
                if (!priceMatch.Success)
                {
                    continue;
                }

                var amount = Regex.Replace(priceMatch.Groups["amount"].Value, @"\s+", " ").Trim();
                var currency = priceMatch.Groups["currency"].Value.Trim();
                var sellerMatch = SellerRegex.Match(ariaLabel);
                var seller = sellerMatch.Success
                    ? sellerMatch.Groups["seller"].Value.Trim()
                    : "Unknown seller";

                offers.Add(new ProductPageOffer(
                    name.Trim(),
                    seller,
                    $"{amount} {currency}",
                    offerUri.ToString()));
                break;
            }
        }

        return offers;
    }

    private static IReadOnlyList<ProductPageOffer> ParseJsonLdOffers(
        string html,
        Uri pageUri,
        out bool hasMalformedJsonLd)
    {
        var offers = new List<ProductPageOffer>();
        hasMalformedJsonLd = false;
        foreach (Match scriptMatch in JsonLdScriptRegex.Matches(html))
        {
            try
            {
                using var document = JsonDocument.Parse(scriptMatch.Groups["json"].Value);
                CollectProductOffers(document.RootElement, pageUri, offers);
            }
            catch (JsonException)
            {
                hasMalformedJsonLd = true;
            }
        }

        return offers;
    }

    private static void CollectProductOffers(
        JsonElement element,
        Uri pageUri,
        ICollection<ProductPageOffer> offers)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (IsProduct(element))
            {
                AddProductOffers(element, pageUri, offers);
            }

            foreach (var property in element.EnumerateObject())
            {
                CollectProductOffers(property.Value, pageUri, offers);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectProductOffers(item, pageUri, offers);
            }
        }
    }

    private static bool IsProduct(JsonElement element)
    {
        if (!element.TryGetProperty("@type", out var type))
        {
            return false;
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => IsProductType(type.GetString()),
            JsonValueKind.Array => type.EnumerateArray()
                .Any(item => item.ValueKind == JsonValueKind.String &&
                    IsProductType(item.GetString())),
            _ => false
        };
    }

    private static bool IsProductType(string? type)
    {
        return type is not null &&
            type.Split(['/', '#'], StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()
                ?.Equals("Product", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static void AddProductOffers(
        JsonElement product,
        Uri pageUri,
        ICollection<ProductPageOffer> offers)
    {
        if (!TryGetString(product, "name", out var name) ||
            !product.TryGetProperty("offers", out var schemaOffers))
        {
            return;
        }

        var productUrl = TryGetUri(product, "url", pageUri) ?? pageUri;
        var productCurrency = TryGetString(product, "priceCurrency", out var currency)
            ? currency
            : null;

        foreach (var schemaOffer in EnumerateObjects(schemaOffers))
        {
            var priceValue = TryGetString(schemaOffer, "price", out var price)
                ? price
                : TryGetString(schemaOffer, "lowPrice", out price)
                    ? price
                    : TryGetNestedString(schemaOffer, "priceSpecification", "price");
            var currencyValue = TryGetString(schemaOffer, "priceCurrency", out var offerCurrency)
                ? offerCurrency
                : TryGetNestedString(schemaOffer, "priceSpecification", "priceCurrency")
                    ?? productCurrency;
            if (priceValue is null ||
                !TryParseSchemaPrice(priceValue, out var amount) ||
                amount < 0 ||
                !string.Equals(currencyValue?.Trim(), "DKK", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var offerUrl = TryGetUri(schemaOffer, "url", pageUri) ?? productUrl;
            var seller = TryGetNestedString(schemaOffer, "seller", "name") ?? pageUri.Host;
            var formattedPrice = amount.ToString(CultureInfo.GetCultureInfo("da-DK"));
            offers.Add(new ProductPageOffer(
                WebUtility.HtmlDecode(name),
                seller,
                $"{formattedPrice} DKK",
                offerUrl.ToString()));
        }
    }

    private static bool TryParseSchemaPrice(string value, out decimal amount)
    {
        if (decimal.TryParse(
                value,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out amount) &&
            amount >= 0)
        {
            return true;
        }

        return decimal.TryParse(
                value,
                NumberStyles.Number,
                CultureInfo.GetCultureInfo("da-DK"),
                out amount) &&
            amount >= 0;
    }

    private static IEnumerable<JsonElement> EnumerateObjects(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            yield return element;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var nested in EnumerateObjects(item))
                {
                    yield return nested;
                }
            }
        }
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        if (property.ValueKind == JsonValueKind.Number)
        {
            value = property.GetRawText();
            return true;
        }

        return false;
    }

    private static string? TryGetNestedString(
        JsonElement element,
        string objectProperty,
        string valueProperty)
    {
        return element.TryGetProperty(objectProperty, out var nested) &&
            nested.ValueKind == JsonValueKind.Object &&
            TryGetString(nested, valueProperty, out var value)
                ? value
                : null;
    }

    private static Uri? TryGetUri(JsonElement element, string propertyName, Uri pageUri)
    {
        return TryGetString(element, propertyName, out var value) &&
            Uri.TryCreate(pageUri, value, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri
                : null;
    }
}
