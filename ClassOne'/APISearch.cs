using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace ClassOne_;

public sealed record PriceRunnerOffer(
    string Name,
    string Seller,
    string Price,
    string Url);

public sealed record MonitoredPriceRunnerGift(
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

    public static async Task<PriceRunnerOffer?> FindBestOfferAsync(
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

    private async Task CheckSavedProductsAsync(CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(nameof(APISearch));
        foreach (var group in _store.GetMonitoredPriceRunnerGifts()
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
                    _store.UpdateMonitoredPriceRunnerGift(gift.Id, newPrice, offer.Url);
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
                    "Could not retrieve PriceRunner page {PageUrl}.",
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

    private static async Task<PriceRunnerOffer?> FindBestOfferAsync(
        HttpClient client,
        Uri pageUri,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(pageUri, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            throw new HttpRequestException(
                "PriceRunner returned HTTP 202 Accepted without the product page.",
                null,
                response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(cancellationToken);

        PriceRunnerOffer? bestOffer = null;
        var bestPrice = float.MaxValue;
        foreach (var offer in ParseOffers(html, pageUri))
        {
            if (TryParsePrice(offer.Price, out var price) && price < bestPrice)
            {
                bestOffer = offer;
                bestPrice = price;
            }
        }

        return bestOffer;
    }

    private static IReadOnlyList<PriceRunnerOffer> ParseOffers(string html, Uri pageUri)
    {
        var offers = new List<PriceRunnerOffer>();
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

                offers.Add(new PriceRunnerOffer(
                    name.Trim(),
                    seller,
                    $"{amount} {currency}",
                    offerUri.ToString()));
                break;
            }
        }

        return offers;
    }
}
