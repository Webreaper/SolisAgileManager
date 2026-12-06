
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using Flurl.Http;
using Microsoft.Extensions.Caching.Memory;
using SolisManager.Shared;
using SolisManager.Shared.Interfaces;
using SolisManager.Shared.Models;
using static SolisManager.Extensions.GeneralExtensions;

namespace SolisManager.APIWrappers;

public class OctopusAPI(IMemoryCache memoryCache, ILogger<OctopusAPI> logger, IUserAgentProvider userAgentProvider)
{
    private readonly MemoryCacheEntryOptions _productCacheOptions =
        new MemoryCacheEntryOptions()
                    .SetSize(1)
                    .SetAbsoluteExpiration(TimeSpan.FromDays(7));
    
    private readonly MemoryCacheEntryOptions _accountCacheOptions =
        new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromDays(1));

    private readonly MemoryCacheEntryOptions _authTokenCacheOptions =
        new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromMinutes(45));

    private readonly MemoryCacheEntryOptions _historicRatesCacheOptions =
        new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromDays(30));

    private readonly MemoryCacheEntryOptions _latestRatesCacheOptions =
        new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromMinutes(15));

    private readonly MemoryCacheEntryOptions _deviceCacheOptions =
        new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromHours(12));

    private const string OctopusApiHostLegacy = "api.octopus.energy";
    private const string OctopusApiHost = "api.oegb-kraken.energy";
    private const string OctopusBaseUrl = $"https://{OctopusApiHost}";
    
     /// <summary>
    /// Validates an absolute Octopus API URL before it is used with credentials attached, and
    /// rewrites the legacy host to the current one.
    /// </summary>
    /// <remarks>
    /// Pagination `next` links and product `links[].href` values arrive from the API as full
    /// URLs and were previously followed verbatim. That means whatever host those fields name
    /// receives the request, and for consumption calls also the Kraken bearer token. This
    /// method is the single choke point: HTTPS only, one of the two known hosts after the
    /// legacy rewrite, no userinfo, no non-default port, and the path and query preserved
    /// exactly. Anything else returns null so the caller stops rather than sending a token
    /// somewhere unexpected.
    /// </remarks>
    private static string? NormaliseOctopusUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;

        // HTTPS only. A downgrade to http would expose the bearer token in transit, and there
        // is no legitimate plaintext Octopus endpoint.
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        // No credentials in the URL: we authenticate with a header, and userinfo in a link is
        // either a mistake or an attempt to smuggle something.
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return null;

        // A non-default port is not something the Octopus API uses, and it is a cheap way to
        // make a hostile link look like the real host at a glance.
        if (!uri.IsDefaultPort)
            return null;

        var host = uri.Host;
        if (!string.Equals(host, OctopusApiHost, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(host, OctopusApiHostLegacy, StringComparison.OrdinalIgnoreCase))
                return null;

            // Legacy host: rebuild on the current host, keeping the rest of the request intact.
            var builder = new UriBuilder(uri)
            {
                Host = OctopusApiHost,
                Port = -1,
                Scheme = Uri.UriSchemeHttps
            };
            return builder.Uri.AbsoluteUri;
        }

        return uri.AbsoluteUri;
    }
     
    private IEnumerable<DateTime> GetIndividualMonths(DateTime startDate, DateTime endDate)
    {
        var result = new List<DateTime>();
        var date = new DateTime(startDate.Year, startDate.Month, 1);

        while (date <= endDate)
        {
            result.Add(date);
            date = date.AddMonths(1);
        }

        return result;
    }

    /// <summary>
    /// Load the prices in month chunks. When we get called for wider ranges,
    /// load more months. This'll make the caching much more effective.
    /// </summary>
    /// <param name="tariffCode"></param>
    /// <param name="from"></param>
    /// <param name="to"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    private async Task<IEnumerable<OctopusRate>?> GetOctopusTariffPrices(string tariffCode, DateTime from, DateTime to,
        CancellationToken token)
    {
        var months = GetIndividualMonths(from, to);
        var allPrices = new List<OctopusRate>();

        foreach (var month in months)
        {
            var monthRates = await GetOctopusTariffPricesForMonth(tariffCode, month, token);

            if (monthRates != null)
                allPrices.AddRange(monthRates);
        }

        // Let's track down this bug.
        var dupeSlots = allPrices.GroupBy(x => x.valid_from)
            .Where(x => x.Count() > 1)
            .ToList();
            
        if (dupeSlots.Any())
        {
            var slots = string.Join(", ", dupeSlots.Select(x => x.Key.TimeOfDay));
            logger.LogWarning("Duplicate Slots detected for {T}!! ({List})", tariffCode, slots);

            allPrices = allPrices.DistinctBy(x => x.valid_from).ToList();
        }

        return allPrices.OrderBy(x => x.valid_from).ToList();
    }

    private enum RateType
    {
        SingleRegister,
        DualRegister,
        FourRateEV
    }

    private record TariffDetails(RateType rateType, OctopusTariff tariff, List<OctopusProductLink> links);

    private TariffDetails? GetLinks(Dictionary<string, OctopusTariffRegion> tariffRegion, string tariffCode,
        RateType rateType)
    {
        Func<OctopusTariffRegion, OctopusTariff?> tariffSelector = rateType switch
        {
            RateType.DualRegister => x => x.varying,
            _ => x => x.direct_debit_monthly
        };

        var regionCode = "_" + tariffCode[^1..];

        var octopusTariff = tariffRegion
            .Where(x => x.Key == regionCode &&
                        tariffSelector(x.Value)?.code != null &&
                        tariffSelector(x.Value)!.code == tariffCode)
            .Select(x => tariffSelector(x.Value))
            .FirstOrDefault();
        
        if (octopusTariff != null)
        {
            var rateLinks =
                octopusTariff.links
                    .Where(x => !x.href.EndsWith("standing-charges/"))
                    .ToList();

            return new TariffDetails(rateType, octopusTariff, rateLinks);
        }

        return null;
    }


    private async Task<TariffDetails?> GetTariffRateLinks(string tariffCode)
    {
        var productStr = tariffCode.GetProductFromTariffCode();
        var regionCode = "_" + tariffCode[^1..];

        var product = await GetOctopusTariffs(productStr);

        if (product == null)
            return null;

        var links = GetLinks(product.single_register_electricity_tariffs, tariffCode, RateType.SingleRegister);
        
        if (links == null)
            links = GetLinks(product.four_rate_ev_electricity_tariffs, tariffCode, RateType.FourRateEV);

        if (links == null)
            links = GetLinks(product.dual_register_electricity_tariffs, tariffCode, RateType.DualRegister);
 
        return links;
    }

    private List<OctopusRate> ExtrudeDayAndNightRates(OctopusTariff tariff, DateTime start, DateTime end, TimeOnly dayRateStart, TimeOnly dayRateEnd)
    {
        var slotStart = start;

        if (dayRateEnd == new TimeOnly(00, 00, 00))
            dayRateEnd = new TimeOnly(23, 59, 59);

        if (tariff.day_unit_rate_inc_vat == null || tariff.night_unit_rate_inc_vat == null)
            return [];

        List<OctopusRate> rates = new();
        
        while (slotStart <= end)
        {
            var slotEnd = slotStart.AddMinutes(30);
            decimal? rate;
            var slotStartTime = TimeOnly.FromDateTime(slotStart);
            var slotEndTime = TimeOnly.FromDateTime(slotEnd).AddMinutes(-1);
            
            if (slotStartTime >= dayRateStart && slotEndTime <= dayRateEnd)
            {
                rate = tariff.day_unit_rate_inc_vat;
            }
            else
            {
                rate = tariff.night_unit_rate_inc_vat;
            }

            if (rate != null)
            {
                rates.Add(new()
                {
                    valid_from = slotStart,
                    valid_to = slotEnd,
                    value_inc_vat = rate.Value
                });
            }
            
            slotStart = slotStart.AddMinutes(30);
        }
        
        return rates.OrderBy(x => x.valid_from).ToList();
    }
    
    private async Task<IEnumerable<OctopusRate>?> GetOctopusTariffPricesForMonth(string tariffCode, DateTime monthStart, CancellationToken token)
    {
        // To test: E-1R-IOG-SMB-VAR-24-10-29-H and E-2R-VAR-22-11-01-B
        //if( Debugger.IsAttached)
        //    tariffCode = "E-1R-IOG-SMB-VAR-24-10-29-H";
        
        var cacheKey = $"prices-{tariffCode.ToLower()}-{monthStart:yyyyMM}";
        
        if (memoryCache.TryGetValue(cacheKey, out List<OctopusRate>? rates))
            return rates;

        var start = new DateTime(monthStart.Year, monthStart.Month, monthStart.Day, 0, 0, 0, DateTimeKind.Local);
        var end = start.AddMonths(1).AddSeconds(-1);

        rates = new();
        
        try
        {
            var tariffDetails = await GetTariffRateLinks(tariffCode);

            if (tariffDetails == null)
            {
                logger.LogInformation("Unable to retrieve tariff links for tariff {Code}", tariffCode);
                return [];
            }
            
            foreach (var link in tariffDetails.links)
            {
                var linkRates = await GetPagedTariffPrices(link.href, start, end, token);

                if (linkRates.Any())
                {
                    var first = linkRates.OrderBy(x => x.valid_from).FirstOrDefault()?.valid_from;
                    var last = linkRates.OrderBy(x => x.valid_to).LastOrDefault()?.valid_to;

                    logger.LogInformation(
                        "Retrieved {C} rates from Octopus ({S:dd-MMM-yyyy HH:mm} - {End}) for product {Code}",
                        linkRates.Count, first, last == null ? "today" : $"{last:dd-MMM-yyyy HH:mm}",
                        tariffCode);

                    rates.AddRange(linkRates);
                }
            }

            if(tariffDetails.rateType != RateType.SingleRegister )
            {
                // In this case, we'll have received tariff rates which are:
                //   - the tariff start date
                //   - the tariff period rate
                // We use these to calculate/extrude a real set of rates for those periods, but appled 
                // to the next 48 hours. However, the 4 rates we get are from the past, and aren't really
                // relevant any more - and may contain duplicates. So clear them out
                rates = rates.Where(x => x.valid_from > DateTime.Now.AddMinutes(-30)).ToList();
                
                (TimeOnly start, TimeOnly end) dayRatePeriod = tariffDetails.rateType switch
                {
                    RateType.DualRegister => (new TimeOnly(07, 00), new TimeOnly(00, 00)),
                    RateType.FourRateEV => (new TimeOnly(05, 30), new TimeOnly(23, 30)),
                    _ => throw new ArgumentException("Unexpected Rate Type")
                };

                var iogRates = ExtrudeDayAndNightRates(tariffDetails.tariff, start, end, dayRatePeriod.start, dayRatePeriod.end);
                rates.AddRange(iogRates);
            }

            // For rates older than 40 days, we cache for a long time. For rates within the last
            // 40 days, always pull fresh - otherwise our half-hourly recalculation won't update
            // as time passes!
            var cacheOptions = _historicRatesCacheOptions;
            if ((DateTime.UtcNow - start).TotalDays < 40)
                cacheOptions = _latestRatesCacheOptions;
            
            memoryCache.Set(cacheKey, rates, cacheOptions);

            // Return a copy - so that any manipulation of the collection won't subvert the cache
            return rates.Select(x => new OctopusRate
            {
                valid_from = x.valid_from,
                valid_to = x.valid_to,
                value_inc_vat = x.value_inc_vat
            }).ToList();
        }

        catch (FlurlHttpException ex)
        {
            if (ex.StatusCode == (int)HttpStatusCode.TooManyRequests)
            {
                logger.LogWarning("Octpus API failed - too many requests. Waiting 3 seconds before next call...");
                await Task.Delay(3000);
            }
            else
                logger.LogError("HTTP Exception getting octopus tariff rates: {E})", ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error retrieving rates from Octopus");
        }

        return [];
    }
    
    private async Task<List<OctopusRate>> GetPagedTariffPrices(string tariffLink, DateTime start, DateTime end, CancellationToken token)
    {
        var pageSize = 200;

        var safeLink = NormaliseOctopusUrl(tariffLink);
        
        if (safeLink == null)
        {
            logger.LogWarning("Ignoring tariff link with an unexpected host, scheme or port");
            return [];
        }
        
        var rates = new List<OctopusRate>();

        var url = safeLink
            .WithHeader("User-Agent", userAgentProvider.UserAgent)
            .SetQueryParams(new
            {
                period_from = start,
                period_to = end,
                page_size = pageSize
            });

        var prices = await url.GetJsonAsync<OctopusPrices?>(cancellationToken:token);

        if (prices != null && prices.count != 0)
        {
            rates = new List<OctopusRate>(prices.results);

            // Paginate
            while (!string.IsNullOrEmpty(prices?.next))
            {
                var nextUrl =  NormaliseOctopusUrl(prices.next);
                
                if (nextUrl == null)
                {
                    logger.LogWarning("Stopping tariff pagination: next link has an unexpected host, scheme or port");
                    break;
                }
                
                prices = await nextUrl
                    .WithHeader("User-Agent", userAgentProvider.UserAgent)
                    .GetJsonAsync<OctopusPrices?>(cancellationToken: token);

                if (prices != null)
                    rates.AddRange(prices.results);
            }
        }

        return rates;
    }

/*    if tariff_parts.rate == "1R" and "SMB" in tariff_parts.product_code:
# this can and should be modified later when the TOU endpoint is available
# this represents (in it's current state) the new sub meter billed IOG tariff case
    return {"start": "23:30:00", "end": "05:30:00"}
    elif tariff_parts.rate == "2R":
# this is the "standard" eco7 case - this _may_ also end up available on the TOU endpoint
    return {"start": "00:30:00", "end": "07:30:00"}
    else:
*/


    public async Task<IEnumerable<OctopusRate>> GetOctopusRates(string tariffCode, DateTime from, DateTime to, CancellationToken token)
    {
        var rates = await GetOctopusTariffPrices(tariffCode, from, to, token);
        
        if (rates != null && rates.Any())
        {
            // Some tariffs don't have an end date. So go through and fill in the end date with 
            // an hour into the future, so we can split to 30 minute slots properly.
            foreach (var rate in rates)
                if (rate.valid_to == null)
                    rate.valid_to = DateTime.UtcNow.AddHours(1);

            // Ensure they're in date order. Sometimes they come back in random order!!!
            var orderedSlots = rates.OrderBy(x => x.valid_from).ToList();

            var thirtyMinSlots = SplitToHalfHourSlots(orderedSlots);

            // Now, ensure we're in the right TZ
            foreach (var thirtyMinSlot in thirtyMinSlots)
            {
                thirtyMinSlot.valid_from = thirtyMinSlot.valid_from.ToLocalTime();
                thirtyMinSlot.valid_to = thirtyMinSlot.valid_to!.Value.ToLocalTime();
            }

            // Filter out any outside the requested range (since GetOctopusTariffPrices returns
            // everything for each month spanned.
            return thirtyMinSlots?.Where(x => x.valid_from >= from && x.valid_to <= to).ToList() ?? [];
        }
        else
        {
            logger.LogWarning("Octopus API returned no rates/slots: Tariff={Tariff}, Date={F} => {T}", tariffCode, from, to);
        }

        return [];
    }

    /// <summary>
    /// Keep the granularity for easy manual overrides
    /// </summary>
    /// <param name="slots"></param>
    /// <returns></returns>
    private IEnumerable<OctopusRate> SplitToHalfHourSlots(IEnumerable<OctopusRate> slots)
    {
        List<OctopusRate> result = new();

        foreach (var slot in slots.OrderBy(x => x.valid_from))
        {
            if (slot.valid_to == null)
                slot.valid_to = slot.valid_from.AddMinutes(30);
            
            var slotLength = slot.valid_to.Value - slot.valid_from;

            if ((int)slotLength.TotalMinutes == 30)
            {
                result.Add(slot);
                continue;
            }

            var start = slot.valid_from;
            while (start < slot.valid_to)
            {
                var smallSlot = new OctopusRate
                {
                    valid_from = start,
                    valid_to = start.AddMinutes(30),
                    value_inc_vat = slot.value_inc_vat,
                };
                
                result.Add(smallSlot);
                start = start.AddMinutes(30);
            }
        }

        return result.ToList();
    }

    private async Task<string?> GetAuthToken(string apiKey)
    {
        string cacheKey = $"octAuthToken-{apiKey.ToLower()}";
        
        if (memoryCache.TryGetValue<string?>(cacheKey, out var token))
            return token;

        try
        {
            var krakenQuery = """
                              mutation krakenTokenAuthentication($api: String!) {
                              obtainKrakenToken(input: {APIKey: $api}) {
                                  token
                              }
                              }
                              """;
            var variables = new { api = apiKey };
            var payload = new { query = krakenQuery, variables = variables };

            var response = await OctopusBaseUrl
                .WithHeader("User-Agent", userAgentProvider.UserAgent)
                .AppendPathSegment("/v1/graphql/")
                .PostJsonAsync(payload)
                .ReceiveJson<KrakenTokenResponse>();

            token = response?.data?.obtainKrakenToken?.token;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ObtainKrakenToken failed - unable to get auth token from Octopus");
            throw;
        }

        if (string.IsNullOrEmpty(token))
        {
            logger.LogError("ObtainKrakenToken failed - no valid token was returned");
            throw new AuthenticationException("ObtainKrakenToken failed - no valid token was returned");
        }
        
        memoryCache.Set(cacheKey, token, _authTokenCacheOptions);
        return token;
    }

    private async Task<TOutput?> CallGraphQL<TOutput>(string apiKey, string krakenQuery, object variables, bool logResponse = false)
    {
        int[] backoffRetryDelays = [50, 200, 500, 1000, 5000];
        var token = await GetAuthToken(apiKey);
        var payload = new { query = krakenQuery, variables = variables };

        for (int attempt = 0; attempt < backoffRetryDelays.Length; attempt++)
        {
            try
            {
                if( attempt > 0 )
                    logger.LogWarning("GraphQL call retrying - attempt {N}, {Q}", attempt, krakenQuery);

                var responseStr = await OctopusBaseUrl
                    .WithHeader("User-Agent", userAgentProvider.UserAgent)
                    .WithOctopusAuth(token)
                    .AppendPathSegment("/v1/graphql/")
                    .PostJsonAsync(payload)
                    .ReceiveString();

                if (!string.IsNullOrEmpty(responseStr))
                {
                    if (logResponse)
                        logger.LogInformation("GraphQL Response: {Response}", responseStr);

                    var response = JsonSerializer.Deserialize<TOutput>(responseStr);

                    if (response != null)
                        return response;

                    LogGraphQLError(responseStr);
                }

                // Delay before the next call
                await Task.Delay(backoffRetryDelays[attempt]);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Exception calling GraphQL for {Query}", krakenQuery);
            }
        }

        return default;
    }

    private void LogGraphQLError(string responseStr)
    {
        var error = JsonSerializer.Deserialize<GraphQLRecord>(responseStr);

        var firstError = error?.errors.FirstOrDefault();
        if( firstError != null)
            logger.LogWarning("GraphQL Error: {Msg} [{Code}]",firstError.message, firstError.extensions.errorCode);
        else
            logger.LogWarning("GraphQL Error: Unable to deserialize error payload");
    }


    public async Task<KrakenPlannedDispatch[]?> GetIOGSmartChargeTimesDeprecated(string apiKey, string accountNumber)
    {
        var krakenQuery = """
                          query getData($input: String!) {
                              plannedDispatches(accountNumber: $input) {
                                  start 
                                  end
                                  delta
                                  meta {
                                      location
                                      source
                                  }
                              }
                              completedDispatches(accountNumber: $input) {
                                  start 
                                  end
                                  delta
                                  meta {
                                      location
                                      source
                                  }
                              }
                          }
                          """;

        var response = await CallGraphQL<KrakenDispatchResponse>(apiKey, krakenQuery, new { accountNumber = accountNumber});

        if (response?.data?.plannedDispatches != null && response.data.plannedDispatches.Length != 0)
        {
            // Pick out the ones with smart-charge, they're the ones we care about
            var smartChargeDispatches = response.data.plannedDispatches
                .Where(x => !string.IsNullOrEmpty(x.meta?.source ) && 
                            x.meta.source.Equals("smart-charge", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            logger.LogInformation("Found {S} IOG Smart-Charge slots (out of a total of {N} planned and {C} completed dispatches)", 
                smartChargeDispatches.Length, response.data.plannedDispatches.Length, response.data.completedDispatches.Length);

            if (smartChargeDispatches.Any())
            {
                var logLines = smartChargeDispatches
                    .Select( x => $"  Time: {x.start:HH:mm} - {x.end:HH:mm}, Type: {x.meta?.source}, Delta: {x.delta}")
                    .ToArray();
                logger.LogInformation("SmartCharge Dispatches:\n{L}", string.Join("\n", logLines) );
            }
                
            return smartChargeDispatches;
        }

        return [];
    }

    private async Task<KrakenDevice?> GetAccountDeviceDetails(string apiKey, string accountNumber)
    { 
        string cacheKey = $"accdevices-{accountNumber}";
        
        if (memoryCache.TryGetValue<KrakenDevice?>(cacheKey, out var device))
            return device;

        var krakenQuery = """
                          query ComprehensiveDataQuery($accountNumber: String!) {
                            devices(accountNumber: $accountNumber) {
                              name
                              integrationDeviceId
                              id
                              deviceType
                              alerts {
                                message
                                publishedAt
                              }
                              ... on SmartFlexVehicle {
                                id
                                name
                                status {
                                  current
                                  currentState
                                  isSuspended
                                }
                                vehicleVariant {
                                  model
                                  batterySize
                                }
                              }
                            }
                          }
                          """;

        var deviceData = await CallGraphQL<KrakenAccountDeviceResponse>(apiKey, krakenQuery, new { accountNumber = accountNumber });

        if (deviceData?.data?.devices != null)
        {
            var evDevice = deviceData.data.devices.FirstOrDefault(x => x.deviceType == "ELECTRIC_VEHICLES");

            if (evDevice != null)
            {
                logger.LogInformation("Found EV device ({Name}, Id: {Id})", evDevice.name, evDevice.id);
                memoryCache.Set(cacheKey, evDevice, _deviceCacheOptions);
            }

        }

        return null;
    }

    public async Task<KrakenFlexDispatch[]?> GetIOGSmartChargeTimes(string apiKey, string accountNumber)
    {
        var device = await GetAccountDeviceDetails(apiKey, accountNumber);

        if (device == null)
            return null;
        
        var krakenQuery = """
                          query FlexPlannedDispatches($deviceId: String!) {
                            flexPlannedDispatches(deviceId: $deviceId) {
                              end
                              energyAddedKwh
                              start
                              type
                            }
                          }
                          """;
        var response = await CallGraphQL<KrakenFlexDispatchResponse>(apiKey, krakenQuery, new { deviceId = device.id }, true);

        // If we get an error return null, rather than an empty collection
        if (response == null)
            return null;
        
        if (response?.data?.flexPlannedDispatches != null && response.data.flexPlannedDispatches.Length != 0)
        {
            // Pick out the ones with smart-charge, they're the ones we care about
            var smartChargeDispatches = response.data.flexPlannedDispatches
                .Where(x => !string.IsNullOrEmpty(x.type ) && 
                            x.type.Equals("SMART", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            logger.LogInformation("Found {S} IOG Smart-Charge slots (out of a total of {N} planned dispatches)", 
                smartChargeDispatches.Length, response.data.flexPlannedDispatches.Length);

            if (smartChargeDispatches.Any())
            {
                var logLines = smartChargeDispatches
                    .Select( x => $"  Time: {x.start:HH:mm} - {x.end:HH:mm}, Type: {x.type}, Energy Added: {x.energyAddedKwh}")
                    .ToArray();
                logger.LogInformation("SmartCharge Dispatches:\n{L}", string.Join("\n", logLines) );
            }
                
            return smartChargeDispatches;
        }

        return [];
    }
    
    public record KrakenDispatchMeta(string? location, string? source);
    public record KrakenPlannedDispatch(DateTime? start, DateTime? end, string delta, KrakenDispatchMeta? meta);
    public record KrakenDispatchData(KrakenPlannedDispatch[] plannedDispatches, KrakenPlannedDispatch[] completedDispatches);
    public record KrakenDispatchResponse(KrakenDispatchData data);

    public record KrakenDevice(string id, string name, string deviceType);
    public record KrakenDeviceData(KrakenDevice[] devices);
    public record KrakenAccountDeviceResponse (KrakenDeviceData data);
    
    
    private record KrakenToken(string token);
    private record KrakenResponse(KrakenToken obtainKrakenToken);

    private record KrakenTokenResponse(KrakenResponse data);

    public record KrakenFlexDispatch(DateTime start, DateTime end, string type, string energyAddedKwh);
    public record KrakenFlexDispatchData(KrakenFlexDispatch[] flexPlannedDispatches);
    public record KrakenFlexDispatchResponse(KrakenFlexDispatchData data);
    
    private async Task<OctopusAccountDetails?> GetOctopusAccount(string apiKey, string accountNumber)
    {
        var cacheKey = $"account-{accountNumber.ToLower()}";
        var token = await GetAuthToken(apiKey);

        if( memoryCache.TryGetValue<OctopusAccountDetails>(cacheKey, out var accountDetails ) )
            return accountDetails;
        
        // baseUrl/v1/accounts/{number}

        try
        {
            var response = await OctopusBaseUrl
                .WithHeader("User-Agent", userAgentProvider.UserAgent)
                .WithOctopusAuth(token)
                .AppendPathSegment($"/v1/accounts/{accountNumber}/")
                .GetStringAsync();
            
            accountDetails = JsonSerializer.Deserialize<OctopusAccountDetails>(response);
            
            if( accountDetails != null )
                memoryCache.Set(cacheKey, accountDetails, _authTokenCacheOptions);
            
            return accountDetails;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to get Octopus account details");
        }

        return null;
    }
    
private enum MeterType
    {
        Import,
        Export
    };

    private async Task<IEnumerable<OctopusMeterPoints>> GetMeters(string apiKey, string accountNumber)
    {
        string cacheKey = "octopus-meter-" + accountNumber.Replace(",", "-").ToLower();
        
        if (memoryCache.TryGetValue<List<OctopusMeterPoints>>(cacheKey, out var allMeters) && allMeters != null)
            return allMeters;

        allMeters = new();
        
        var accountNumbers = accountNumber.Split(',', StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);

        foreach (var account in accountNumbers)
        {
            var accountDetails = await GetOctopusAccount(apiKey, account);

            if (accountDetails != null)
            {
                var now = DateTime.UtcNow;
                var currentProperty = accountDetails.properties.FirstOrDefault(x => x.moved_in_at < now &&
                    (x.moved_out_at == null || x.moved_out_at >= now));

                if (currentProperty != null)
                {
                    allMeters.AddRange(currentProperty.electricity_meter_points);
                    continue;
                }

                logger.LogWarning("No current property found for meter in account {Acc}!", account);
            }
            else
                logger.LogWarning("Account details not found for {Acc} while querying for meters!", account);
        }

        if (allMeters.Any())
        {
            memoryCache.Set(cacheKey, allMeters, _accountCacheOptions);
            return allMeters;
        }

        return [];
    }

    private async Task<OctopusMeterPoints?> GetMeter(string apiKey, string accountNumber, MeterType type)
    {
        var meters = await GetMeters(apiKey, accountNumber);
        
        if (meters.Any())
        {
            bool export = type == MeterType.Export;
            return meters.FirstOrDefault(x => x.is_export == export);
        }
        
        return null;
    }

    
    public async Task<string?> GetCurrentOctopusTariffCode(string apiKey, string accountNumber)
    {
        var importMeter = await GetMeter(apiKey, accountNumber, MeterType.Import);
        var now = DateTime.UtcNow;

        if (importMeter != null)
        {
            // Look for a contract with no end date.
            var contract = importMeter.agreements.FirstOrDefault(x => x.valid_from < now && x.valid_to == null);

            // It's possible it has an end-date set, that's later than today. 
            if (contract == null)
                contract = importMeter.agreements.FirstOrDefault(x =>
                    x.valid_from < now && x.valid_to != null && x.valid_to > now);

            if (contract != null)
            {
                logger.LogInformation("Found Octopus Product/Contract: {P}, Starts {S:dd-MMM-yyyy}",
                    contract.tariff_code, contract.valid_from);
                return contract.tariff_code;
            }
        }
        
        return null;
    }

    public async Task<OctopusTariffResponse?> GetOctopusTariffs(string code)
    {
        string cacheKey = "octopus-tariff-" + code.ToLower();
     
        if (memoryCache.TryGetValue<OctopusTariffResponse>(cacheKey, out var tariff))
            return tariff;
        
        try
        {
            var response = await OctopusBaseUrl
                .WithHeader("User-Agent", userAgentProvider.UserAgent)
                .AppendPathSegment($"/v1/products/{code}")
                .GetStringAsync();

            tariff = JsonSerializer.Deserialize<OctopusTariffResponse>(response);
            if (tariff != null)
            {
                memoryCache.Set(cacheKey, tariff, _productCacheOptions);
                return tariff;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to get Octopus tariff details");
        }

        return null;
    }

    private async Task<decimal?> GetStandingChargeFromTariff(string tariffCode)
    {
        var cacheKey = "standing-charge-" + tariffCode.ToLower();
        
        if (memoryCache.TryGetValue<decimal?>(cacheKey, out var tariffStandingCharge))
            return tariffStandingCharge;

        var productCode = tariffCode.GetProductFromTariffCode();
        var product = await GetOctopusTariffs(productCode);

        if (product != null)
        {
            var tariff = product.single_register_electricity_tariffs;
            if (tariff != null)
            {
                var region = tariff.FirstOrDefault(x => 
                    x.Value?.direct_debit_monthly?.code != null &&
                    x.Value.direct_debit_monthly.code == tariffCode);

                if (region.Value != null)
                {
                    tariffStandingCharge = region.Value.direct_debit_monthly.standing_charge_inc_vat;
                    memoryCache.Set(cacheKey, tariffStandingCharge, _productCacheOptions);
                    return tariffStandingCharge;
                }

                logger.LogWarning("No standing charge data found in tariffs");
            }
        }

        return null;
    }
    
    public async Task<OctopusProductResponse?> GetOctopusProducts()
    {
        const string cacheKey = "octopus-products";
     
        if (memoryCache.TryGetValue<OctopusProductResponse>(cacheKey, out var products))
            return products;
        
        try
        {
            var response = await OctopusBaseUrl
                .WithHeader("User-Agent", userAgentProvider.UserAgent)
                .AppendPathSegment($"/v1/products/")
                .GetStringAsync();

            products = JsonSerializer.Deserialize<OctopusProductResponse>(response);

            if (products != null)
            {
                memoryCache.Set(cacheKey, products, _productCacheOptions);
                return products;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to get Octopus product details");
        }

        return null;
    }

    /// <summary>
    /// Calculate the consumption and net costs. Note that we don't do any caching here, as
    /// the slow bit is getting the consumption and tariff data, and those getters have their
    /// own smart caching.
    /// </summary>
    /// <returns></returns>
    public async Task<RawConsumptionResponse?> GetConsumption(string apiKey, string accountNumber,
                                        ConsumptionRequest req, CancellationToken token = default)
    {
        // Do this first and cache it for the following requests
        var authToken = await GetAuthToken(apiKey);
        if (string.IsNullOrEmpty(authToken))
        {
            logger.LogWarning("No auth token created");
            return null;
        }

        logger.LogInformation("Querying consumption data from {S} to {E}", req.Start, req.End);

        // https://api.octopus.energy/v1/electricity-meter-points/< MPAN >/meters/< meter serial number >/consumption/?
        //                  page_size=100&period_from=2023-03-29T00:00Z&period_to=2023-03-29T01:29Z&order_by=period
        var meters = await GetMeters(apiKey, accountNumber);

        if (meters == null || !meters.Any())
        {
            logger.LogWarning("No active meters found for account");
            return null;
        }

        var importMeterpoints = meters.Where(x => !x.is_export).FirstOrDefault();

        if (importMeterpoints == null)
        {
            logger.LogWarning("No import meterpoints found in account");
            return null;
        }
        
        var response = new RawConsumptionResponse();
        
        IEnumerable<ConsumptionRecord> exportConsumption = [];
        var importConsumption = await GetConsumptionForMeters(apiKey, importMeterpoints, req.Start, req.End, false, token);
        Task<IEnumerable<ConsumptionRecord>?> exportMeterTask = Task.FromResult<IEnumerable<ConsumptionRecord>?>(null);
        
        var exportMeter = meters.FirstOrDefault(x => x.is_export);

        if (exportMeter != null)
            exportConsumption = await GetConsumptionForMeters(apiKey, exportMeter, req.Start, req.End, true, token);
        else
            logger.LogWarning("No export meter found in account");
        
        if (importConsumption != null && importConsumption.Any())
        {
            var data = await GetEnrichedConsumptionData(importConsumption, exportConsumption, importMeterpoints, exportMeter, null, null, token);
            
            response.RawConsumptionData = data
                                    .Where(x => x.PeriodStart >= req.Start)
                                    .OrderBy(x => x.PeriodStart).ToList();

            if (!string.IsNullOrEmpty(req.OverrideImportTariffCode) ||
                !string.IsNullOrEmpty(req.OverrideExportTariffCode))
            {
                var comparisonData = await GetEnrichedConsumptionData(importConsumption,
                    exportConsumption, importMeterpoints, exportMeter,
                    req.OverrideImportTariffCode, req.OverrideExportTariffCode, token);

                response.RawComparisonConsumptionData = comparisonData
                    .Where(x => x.PeriodStart > req.Start)
                    .OrderBy(x => x.PeriodStart).ToList();
            }

            return response;
        }

        logger.LogWarning("No consumption data found from import meter (MPAN: {Mpan}, {S} => {E})", importMeterpoints.mpan, req.Start, req.End);
        return null;
    }

    private async Task<IEnumerable<OctopusConsumption>> GetEnrichedConsumptionData(IEnumerable<ConsumptionRecord>? importConsumption,
        IEnumerable<ConsumptionRecord>? exportConsumption, OctopusMeterPoints importMeter, OctopusMeterPoints? exportMeter, 
        string? importTariffOverride, string? exportTariffOverride, CancellationToken token)
    {
        if (importConsumption != null && importConsumption.Any())
        {
            await EnrichConsumptionWithTariffPrices(importConsumption, importMeter, true,
                importTariffOverride, token);

            var lookup = importConsumption
                .DistinctBy(x => x.interval_start)
                .ToDictionary(
                    x => x.interval_start,
                    x => new OctopusConsumption
                    {
                        PeriodStart = x.interval_start,
                        ImportConsumption = x.consumption,
                        ImportTariff = x.tariff ?? "Unknown",
                        DailyStandingCharge = x.dailyStandingCharge,
                        ImportPrice = x.price ?? 0,
                    });

            // It's possible that somebody might have an import meter but no export meter
            // So only enrich if we got consumption data from an export meter.
            if (exportConsumption != null && exportConsumption.Any())
            {
                await EnrichConsumptionWithTariffPrices(exportConsumption, exportMeter, false,
                    exportTariffOverride, token);

                foreach (var export in exportConsumption)
                {
                    if (lookup.TryGetValue(export.interval_start, out var consumptionValue))
                    {
                        consumptionValue.ExportConsumption = export.consumption;
                        consumptionValue.ExportPrice = export.price ?? 0;
                        consumptionValue.ExportTariff = export.tariff ?? "Unknown";
                    }
                }
            }
            else
                logger.LogWarning("No consumption data found from export meter");

            return lookup.Values;
        }

        return [];
    }

    private async Task EnrichConsumptionWithTariffPrices(IEnumerable<ConsumptionRecord> consumptions, OctopusMeterPoints? meter, 
                        bool getStandingCharge, string? tarriffOverride, CancellationToken token)
    {
        if (meter == null)
            return;
        
        var minDate = consumptions.Min(x => x.interval_start);
        var maxDate = consumptions.Max(x => x.interval_end);

        var tariffs = new List<(DateTime? valid_from, String tariff_code)>();
        
        // For some reason it's possible to have a tariff agreement with the same
        // start and end date. So filter them out!
        var validAggreements = meter.agreements
            .Where(x => (x.valid_to == null || (x.valid_to - x.valid_from)?.TotalDays > 0))
            .OrderBy(x => x.valid_from)
            .ToList();
        
        foreach (var agreement in validAggreements) 
        {
            if (agreement.valid_to < minDate)
                continue;
            if (agreement.valid_from > maxDate)
                break;
            tariffs.Add( (agreement.valid_from, agreement.tariff_code) );
        }
        
        if (tariffs.Any())
        {
            logger.LogInformation("  Found {N} tariffs for meter. Querying rates (Tariffs: {T}", tariffs.Count, string.Join(", ", tariffs.Select(x => x.tariff_code)));

            // If we have overrides, replace the consumption tuples with the overriden tariff code
            if (!string.IsNullOrEmpty(tarriffOverride))
                tariffs = tariffs.Select(x => (x.valid_from, tarriffOverride)).ToList();

            // Create a set of tasks for each tariff that applied during the period
            var tasks = tariffs.Select(x => GetOctopusTariffRates(x.tariff_code, minDate, maxDate, token)).ToList();
            
            // Get the rates
            var results = await Task.WhenAll(tasks);
            
            // Create a multi-level lookup that will go from tariff code => date => price
            // The DistinctBy here is needed because the time-difference when we cross the 
            // DST boundary can result in two tariff entries for the same time - which causes
            // the dictionary to blow up. So discard one, arbitrarily.
            var prices = results
                                    .DistinctBy(x => x.tariff)
                                    .ToDictionary(x => x.tariff, 
                                            x => x.rates.DistinctBy(x => x.valid_from)
                                                           .ToDictionary(x => x.valid_from));

            // Now, loop through the consumption objects and resolve their rates
            foreach (var consumption in consumptions)
            {
                if (token.IsCancellationRequested)
                    break;
                
                // First, find the tariff that applied at the point of consumption
                var tariff = tariffs.OrderByDescending(x => x.valid_from)
                    .FirstOrDefault(x => x.valid_from < consumption.interval_start)
                    .tariff_code;

                if (!string.IsNullOrEmpty(tariff))
                {
                    // Store the tariff
                    consumption.tariff = tariff;

                    // Now find the rate for the tariff at that time
                    if (prices.TryGetValue(tariff, out var rates))
                    {
                        if (rates.TryGetValue(consumption.interval_start, out var rate))
                        {
                            // We got a price - save it. 
                            consumption.price = rate.value_inc_vat;
                        }
                    }

                    if (getStandingCharge)
                        consumption.dailyStandingCharge = await GetStandingChargeFromTariff(tariff);
                }
                else
                    logger.LogWarning("No tariff found for consumption on {D}", consumption.interval_start);
            }
        }
    }

    private async Task<(string tariff, IEnumerable<OctopusRate> rates)> GetOctopusTariffRates(string tariffCode, DateTime startDate, 
                    DateTime endDate, CancellationToken token)
    {
        var rates = await GetOctopusRates(tariffCode, startDate, endDate, token);
        if( !rates.Any())
            logger.LogWarning("No rates returned for {T} between {S} and {E}", tariffCode, startDate, endDate);
        
        return (tariffCode, rates);
    }

    public async Task<IEnumerable<ConsumptionRecord>?> GetConsumptionForMeters(string apiKey,
               OctopusMeterPoints meterPoint, DateTime startDate, DateTime endDate, bool isExport, CancellationToken token)
    {
        var months = GetIndividualMonths(startDate, endDate);

//        months = [new DateTime(2024, 05, 01, 00, 00, 01)];

        List<Task<IEnumerable<ConsumptionRecord>>> tasks = new();
        
        var task = months.Select(month =>
            GetConsumptionForMeterForMonth(apiKey, meterPoint, month, isExport, token));

        tasks.AddRange(task);

        ConcurrentBag<IEnumerable<ConsumptionRecord>> results = new();
        await Parallel.ForEachAsync(tasks, new ParallelOptions { MaxDegreeOfParallelism = 2 }, 
                async (t, _) =>
                {
                    var records = await t;
                    results.Add(records);
                });

        var allConsumption = results.SelectMany(x => x).ToList();

        // Return a cloned copy, so we don't subvert the cached data
        return allConsumption.Clone();
    }

    public async Task<IEnumerable<ConsumptionRecord>> GetConsumptionForMeterForMonth(string apiKey,
        OctopusMeterPoints meterPoints,
        DateTime monthStart, bool isExport, CancellationToken token)
    {
        List<ConsumptionRecord> results = new();
        
        foreach (var meter in meterPoints.meters)
        {
            results.AddRange(await GetConsumptionForMeterForMonth(apiKey, meterPoints.mpan, meter, monthStart, isExport, token));
        }

        return results;
    }

    public async Task<IEnumerable<ConsumptionRecord>> GetConsumptionForMeterForMonth(string apiKey, string mpan, OctopusMeter meter, 
                            DateTime monthStart, bool isExport, CancellationToken token)
    {
        // Which meter to use? Use the last one.
        var serial = meter.serial_number;

        var cacheKey = $"consumption-{mpan}-{serial}-{monthStart:yyyyMM}";

        if (memoryCache.TryGetValue(cacheKey, out List<ConsumptionRecord>? results))
            return results ?? [];
        
        var authToken = await GetAuthToken(apiKey);
        
        // https://api.octopus.energy/v1/electricity-meter-points/< MPAN >/meters/< meter serial number >/consumption/?
        //                  page_size=100&period_from=2023-03-29T00:00Z&period_to=2023-03-29T01:29Z&order_by=period

        ArgumentNullException.ThrowIfNull(meter);
        var start = new DateTime(monthStart.Year, monthStart.Month, monthStart.Day, 0, 0, 0, DateTimeKind.Local);
        var end = start.AddMonths(1).AddSeconds(-1);
        var pageSize = 200;
        
        if (!string.IsNullOrEmpty(serial))
        {
            logger.LogInformation("  Requesting consumption data for {T} meter S/N {M}", isExport ? "export" : "import", serial);
            try
            {
                var url = OctopusBaseUrl
                    .WithOctopusAuth(authToken)
                    .WithHeader("User-Agent", userAgentProvider.UserAgent)
                    .AppendPathSegment("/v1/electricity-meter-points")
                    .AppendPathSegment(mpan)
                    .AppendPathSegment("meters")
                    .AppendPathSegment(serial)
                    .AppendPathSegment("consumption/")
                    .SetQueryParams(new
                    {
                        period_from = start,
                        period_to = end,
                        page_size = pageSize,
                        order_by = "period"
                    });

                var result = await url.GetJsonAsync<Consumption>(cancellationToken: token);

                if (result != null)
                {
                    results = new List<ConsumptionRecord>(result.results.OrderBy(x => x.interval_start));

                    // Paginate
                    while (!string.IsNullOrEmpty(result?.next))
                    {
                        var nextUrl = NormaliseOctopusUrl(result?.next);
                        
                        if (nextUrl == null)
                        {
                            logger.LogWarning("Stopping consumption pagination: next link has an unexpected host, scheme or port");
                            break;
                        }
                        
                        result = await nextUrl
                            .WithOctopusAuth(authToken)
                            .WithHeader("User-Agent", userAgentProvider.UserAgent)
                            .GetJsonAsync<Consumption?>(cancellationToken: token);

                        if (result != null)
                        {
                            results.AddRange(result.results.OrderBy(x => x.interval_start));
                        }
                    }

                    results = ValidatedConsumptionData(results);

                    var cacheOptions = _historicRatesCacheOptions;
                    if ((DateTime.UtcNow - start).TotalDays < 40)
                        cacheOptions = _latestRatesCacheOptions;

                    memoryCache.Set(cacheKey, results, cacheOptions);

                    return results;
                }
            }
            catch (TaskCanceledException)
            {
                logger.LogTrace("Consumption query cancelled");
            }
            catch (FlurlHttpException ex)
            {
                if (ex.StatusCode == (int)HttpStatusCode.TooManyRequests)
                {
                    logger.LogWarning("Octpus API failed - too many requests. Waiting 3 seconds before next call...");
                    await Task.Delay(3000, token);
                }
                else
                    logger.LogError("HTTP Exception getting octopus consumption data rates: {E}", ex);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error retrieving consumption data from Octopus");
            }
        }

        return [];
    }

    /// <summary>
    /// For some reason, the Octopus APIs return consumption data in 30-minute slots...
    /// ...but not all of them. So it's possible to get 30-min slots for
    ///   07:30
    ///   08:00
    ///   08:30
    ///   10:00
    ///   10:30
    /// I'm sure there must be some sensible reason for this, but I have no idea.
    /// So we validate and 'fill in the blanks' to ensure that every 30-min slot
    /// has a consumption data object.
    /// We also get some duplicates too - so we might receive two entries for
    /// 09:00-09:30. Again. No idea why, so filter them out with a distinct.
    /// </summary>
    /// <param name="records"></param>
    /// <returns></returns>
    private List<ConsumptionRecord> ValidatedConsumptionData(List<ConsumptionRecord> records)
    {
        var sorted = records
                                            .DistinctBy(x => x.interval_start)
                                            .OrderBy(x => x.interval_start)
                                            .ToList();

        var prev = records.MinBy(x => x.interval_start);
        var missing = new List<ConsumptionRecord>();
        foreach (var record in sorted.Skip(1).ToList())
        {
            while(prev != null && prev.interval_end != record.interval_start)
            {
                var toAdd = new ConsumptionRecord
                { 
                    interval_start = prev.interval_end,
                    interval_end = prev.interval_end.AddMinutes(30), 
                    consumption = 0, // Assume missing consumption is no consumption
                    tariff = prev.tariff
                };
                sorted.Add(toAdd);
                missing.Add(toAdd);
                prev = toAdd;
            }

            prev = record;
        }

        logger.LogTrace("Added up {N} items of missing consumption data!", missing.Count);
        
        return sorted.OrderBy(x=>x.interval_start).ToList();
    }
    
    public record OctopusAgreement(string tariff_code, DateTime? valid_from, DateTime? valid_to);
    public record OctopusMeter(string serial_number);
    public record OctopusMeterPoints(string mpan, OctopusMeter[] meters, OctopusAgreement[] agreements, bool is_export);
    public record OctopusProperty(int id, OctopusMeterPoints[] electricity_meter_points, DateTime? moved_in_at, DateTime? moved_out_at);
    public record OctopusAccountDetails(string number, OctopusProperty[] properties);
    
    private record OctopusPrices(int count, OctopusRate[] results, string? next);

    public record Consumption(int count, IEnumerable<ConsumptionRecord> results, string? next);

    public record GraphQLErrorExt(string errorType, string errorCode, string errorDescription);

    public record GraphQLError(string message, string path, GraphQLErrorExt extensions);

    public record GraphQLRecord(IEnumerable<GraphQLError> errors);

    public record ConsumptionRecord
    {
        public decimal consumption { get; set; }
        public DateTime interval_start { get; set; }
        public DateTime interval_end { get; set; }
        public string? tariff { get; set; }
        public decimal? dailyStandingCharge { get; set; }
        public decimal? price { get; set; }
    }

    }
