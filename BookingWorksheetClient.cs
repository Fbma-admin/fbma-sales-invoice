using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace FBMA.SalesManagement;

public sealed class BookingWorksheetClient(
    HttpClient httpClient,
    IOptions<BookingApiOptions> options,
    IOptions<SecurityOptions> security)
{
    private readonly BookingApiOptions _options = options.Value;
    private readonly SecurityOptions _security = security.Value;

    public async Task<LiveBookingResponse> GetAsync(CancellationToken cancellationToken)
    {
        var cms = ReadWorksheetAsync(new Uri("api/v2/bookings/live-worksheet", UriKind.Relative), cancellationToken);
        if (string.IsNullOrWhiteSpace(_options.BowlingBaseUrl))
            return await cms;

        var bowling = ReadWorksheetAsync(new Uri(new Uri(_options.BowlingBaseUrl.TrimEnd('/') + "/"),
            "api/v1/bowling/live-worksheet"), cancellationToken);
        await Task.WhenAll(cms, bowling);
        var cmsData = await cms;
        var bowlingData = await bowling;
        return new LiveBookingResponse(cmsData.Data.Concat(bowlingData.Data).ToArray(),
            cmsData.GeneratedAt < bowlingData.GeneratedAt ? cmsData.GeneratedAt : bowlingData.GeneratedAt);
    }

    private async Task<LiveBookingResponse> ReadWorksheetAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("X-API-Key", _security.ApiKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LiveBookingResponse>(cancellationToken)
            ?? throw new InvalidOperationException("The booking worksheet response was incomplete.");
    }
}
