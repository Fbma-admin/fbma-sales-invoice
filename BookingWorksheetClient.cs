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
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v2/bookings/live-worksheet");
        request.Headers.Add("X-API-Key", _security.ApiKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LiveBookingResponse>(cancellationToken)
            ?? throw new InvalidOperationException("The booking worksheet response was incomplete.");
    }
}
