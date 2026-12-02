using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using POS.Api.Models;
using POS.Api.Services;
using POS.Shared.Constants;
using POS.Shared.Models;

namespace POS.Api.Controllers;

/// <summary>Centralized per-outlet Close Day for POS.Web. Client Admin/Manager of the caller's organization; a branch_id claim narrows a Manager to that branch.</summary>
[ApiController]
[Route("api/business-days")]
[Authorize(Roles = "Admin,Manager")]
public sealed class BusinessDaysController(PosDbContext db, IConfiguration configuration) : ControllerBase
{
    private BusinessDayService Service => new(db, configuration);

    // Same scoping as the other POS.Web controllers; checked here too, so cashier/terminal/platform tokens are refused even where the attribute is not evaluated.
    private bool TryGetScope(out int organizationId, out int? branchId)
    {
        organizationId = 0;
        branchId = !User.IsInRole("Admin") && int.TryParse(User.FindFirst("branch_id")?.Value, out var b) ? b : null;
        if (!PosPermissions.IsClientUserManager(User) || PosPermissions.GetOrganizationId(User) is not int orgId) return false;
        organizationId = orgId;
        return true;
    }

    private Task<bool> InScopeAsync(long businessDayId, int organizationId, int? branchId, CancellationToken ct) =>
        db.OutletBusinessDays.AsNoTracking().AnyAsync(d => d.BusinessDayId == businessDayId
            && db.Branches.Any(b => b.BranchId == d.BranchId && b.OrganizationId == organizationId)
            && (branchId == null || d.BranchId == branchId), ct);

    [HttpGet]
    public Task<IActionResult> List([FromQuery] int? outletId, [FromQuery] string? status, [FromQuery] int recentDays = 14, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            if (!TryGetScope(out var orgId, out var branchId)) return Forbid();
            return Ok(await Service.ListAsync(orgId, branchId, outletId, status, recentDays, ct));
        });

    [HttpGet("{id:long}/dashboard")]
    public Task<IActionResult> Dashboard(long id, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            if (!TryGetScope(out var orgId, out var branchId) || !await InScopeAsync(id, orgId, branchId, ct)) return Forbid();
            return Ok(await Service.DashboardAsync(id, ct));
        });

    [HttpPost("{id:long}/close")]
    public Task<IActionResult> Close(long id, [FromBody] CloseBusinessDayRequest? request, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var user = User.Identity?.Name;
            if (!TryGetScope(out var orgId, out var branchId) || string.IsNullOrWhiteSpace(user) || !await InScopeAsync(id, orgId, branchId, ct)) return Forbid();
            return Ok(await Service.CloseAsync(id, request?.ExceptionReason, user, ct));
        });

    private async Task<IActionResult> RunAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (BusinessDayException ex) { return StatusCode(ex.StatusCode, ex.Message); }
        catch (ZReadingException ex) { return StatusCode(ex.StatusCode, ex.Message); }
        catch (Exception ex) when (SqlState(ex) == "42P01")
        {
            return StatusCode(503, "Business-day tables are not installed. Apply POS.Api/Migrations/BusinessDays.sql.");
        }
        catch (Exception ex) when (SqlState(ex) is "23505" or "23514" or "40001" or "40P01")
        {
            return Conflict("The business day was changed by another request. Reload and try again.");
        }
    }

    private static string? SqlState(Exception ex) =>
        (ex as Npgsql.PostgresException ?? ex.InnerException as Npgsql.PostgresException)?.SqlState;
}
