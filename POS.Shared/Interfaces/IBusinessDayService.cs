using System.Collections.Generic;
using System.Threading.Tasks;
using POS.Shared.Models;

namespace POS.Shared.Interfaces;

public interface IBusinessDayService
{
    Task<List<BusinessDayDto>> GetBusinessDaysAsync(int? outletId = null, string? status = null, int recentDays = 14);
    Task<BusinessDayDashboardDto> GetDashboardAsync(long businessDayId);
    Task<CloseBusinessDayResultDto> CloseAsync(long businessDayId, string? exceptionReason);
}
