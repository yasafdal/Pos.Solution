using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using POS.Shared.Interfaces;
using POS.Shared.Models;

namespace POS.Shared.Services;

public class BusinessDayApiService(HttpClient http) : IBusinessDayService
{
    public async Task<List<BusinessDayDto>> GetBusinessDaysAsync(int? outletId = null, string? status = null, int recentDays = 14)
    {
        var url = $"api/business-days?recentDays={recentDays}";
        if (outletId.HasValue) url += $"&outletId={outletId.Value}";
        if (!string.IsNullOrWhiteSpace(status)) url += $"&status={Uri.EscapeDataString(status)}";
        using var response = await http.GetAsync(url);
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<List<BusinessDayDto>>() ?? new();
    }

    public async Task<BusinessDayDashboardDto> GetDashboardAsync(long businessDayId)
    {
        using var response = await http.GetAsync($"api/business-days/{businessDayId}/dashboard");
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<BusinessDayDashboardDto>() ?? throw new InvalidOperationException("Empty dashboard response.");
    }

    public async Task<CloseBusinessDayResultDto> CloseAsync(long businessDayId, string? exceptionReason)
    {
        using var response = await http.PostAsJsonAsync($"api/business-days/{businessDayId}/close", new CloseBusinessDayRequest { ExceptionReason = exceptionReason });
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<CloseBusinessDayResultDto>() ?? throw new InvalidOperationException("Empty close response.");
    }

    // The API returns the reason (blockers, missing exception reason, access) as plain text; show it as-is.
    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var body = (await response.Content.ReadAsStringAsync()).Trim().Trim('"');
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(body)
            ? $"Request failed ({(int)response.StatusCode} {response.ReasonPhrase})."
            : body);
    }
}
