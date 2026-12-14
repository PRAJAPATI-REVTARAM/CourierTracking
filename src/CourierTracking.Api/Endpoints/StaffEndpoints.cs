using CourierTracking.Infrastructure.Identity;
using CourierTracking.Infrastructure.Auditing;
using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Queries;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>
/// Staff accounts (Branch Manager, Staff, Delivery Agent). Administrator accounts are provisioned separately and cannot be
/// changed here. Every change that affects access updates the security stamp, which revokes the user's API tokens.
/// </summary>
public static class StaffEndpoints
{
    public static RouteGroupBuilder MapStaffEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/staff", async (OrganizationQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct,
            string? search = null, string? role = null, Guid? branchId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.IsAdmin)
            {
                // Branch managers see their own branch's team, read-only.
                if (scope.BranchId is not Guid own || !scope.BranchActive) return TypedResults.Ok(new List<StaffDto>());
                branchId = own;
            }
            return TypedResults.Ok(await queries.StaffAsync(search, role, branchId, ct));
        }).RequireAuthorization(ApiPolicies.StaffView);

        ops.MapGet("/staff/assignment-options", async (Guid branchId, OrganizationQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.IsAdmin && scope.BranchId != branchId) return Results.Forbid();
            var candidates = (await queries.StaffAsync(null, null, branchId, ct))
                .Where(s => !s.IsLocked && s.Roles.Any(r => r is StaffRoles.Staff or StaffRoles.BranchManager or StaffRoles.DeliveryAgent))
                .Select(s => s with { BranchName = null }).ToList();
            return TypedResults.Ok(candidates);
        }).RequireAuthorization(ApiPolicies.AssignmentManage);

        ops.MapPost("/staff", async (CreateStaffRequest r, IValidator<CreateStaffRequest> validator, AppDbContext db, UserManager<AppUser> users,
            RoleManager<IdentityRole> roles, CancellationToken ct) =>
        {
            if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
            if (!await db.Branches.AnyAsync(x => x.Id == r.BranchId && x.IsActive, ct)) return EndpointResults.Invalid(nameof(r.BranchId), "Select an active branch.");
            if (!await roles.RoleExistsAsync(r.Role)) await roles.CreateAsync(new IdentityRole(r.Role));

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var account = new AppUser { UserName = r.Email.Trim(), Email = r.Email.Trim(), EmailConfirmed = true, DisplayName = r.Name.Trim(), BranchId = r.BranchId };
            var created = await users.CreateAsync(account, r.Password);
            if (!created.Succeeded) return IdentityProblem(created);
            var assigned = await users.AddToRoleAsync(account, r.Role);
            if (!assigned.Succeeded) return IdentityProblem(assigned);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/v1/staff/{account.Id}", new { account.Id });
        }).RequireAuthorization(ApiPolicies.OrgManage);

        ops.MapPut("/staff/{id}", async (string id, UpdateStaffRequest r, IValidator<UpdateStaffRequest> validator, AppDbContext db, UserManager<AppUser> users,
            OrganizationQueries queries, TokenRevocation tokens, ClaimsPrincipal principal, CancellationToken ct) =>
        {
            if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
            var target = await TargetAsync(id, users, principal);
            if (target.Problem is not null) return target.Problem;
            var account = target.User!;
            if (!await db.Branches.AnyAsync(x => x.Id == r.BranchId && x.IsActive, ct)) return EndpointResults.Invalid(nameof(r.BranchId), "Select an active branch.");

            var currentRoles = await users.GetRolesAsync(account);
            var roleChanged = !currentRoles.Contains(r.Role) || currentRoles.Count(StaffRoles.Assignable.Contains) != 1;
            var branchChanged = account.BranchId != r.BranchId;
            if (roleChanged || branchChanged)
            {
                // Assignment checks (role and branch must match the shipment) only run when work is assigned, so existing
                // assignments would silently become invalid. Require them to be reassigned first.
                var open = await queries.ActiveAssignmentsAsync(account.Id, ct);
                if (open > 0) return EndpointResults.Conflict($"{account.DisplayName} has {open} active shipment assignment(s). Reassign them before changing role or branch.");
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            account.DisplayName = r.Name.Trim();
            account.BranchId = r.BranchId;
            if (roleChanged)
            {
                var remove = await users.RemoveFromRolesAsync(account, currentRoles.Where(StaffRoles.Assignable.Contains));
                if (!remove.Succeeded) return IdentityProblem(remove);
                var add = await users.AddToRoleAsync(account, r.Role);
                if (!add.Succeeded) return IdentityProblem(add);
            }
            // UpdateSecurityStampAsync also saves the profile changes above.
            var saved = roleChanged || branchChanged ? await users.UpdateSecurityStampAsync(account) : await users.UpdateAsync(account);
            if (!saved.Succeeded) return IdentityProblem(saved);
            await tx.CommitAsync(ct);
            tokens.Forget(account.Id);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage).WithSummary("Change a staff member's name, role or branch (blocked while they have active assignments).");

        ops.MapPost("/staff/{id}/lock", async (string id, SetStaffLockRequest r, UserManager<AppUser> users, OrganizationQueries queries, TokenRevocation tokens,
            ClaimsPrincipal principal, CancellationToken ct) =>
        {
            var target = await TargetAsync(id, users, principal);
            if (target.Problem is not null) return target.Problem;
            var account = target.User!;
            IdentityResult result;
            if (r.Locked)
            {
                await users.SetLockoutEnabledAsync(account, true);
                result = await users.SetLockoutEndDateAsync(account, DateTimeOffset.MaxValue);
                if (result.Succeeded) result = await users.UpdateSecurityStampAsync(account); // revokes API tokens and, at next validation, the Web cookie
            }
            else
            {
                result = await users.SetLockoutEndDateAsync(account, null);
                if (result.Succeeded) result = await users.ResetAccessFailedCountAsync(account);
            }
            if (!result.Succeeded) return IdentityProblem(result);
            tokens.Forget(account.Id);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage).WithSummary("Lock (disable sign-in and revoke tokens) or unlock a staff account.");

        ops.MapPost("/staff/{id}/mfa/reset", async (string id, UserManager<AppUser> users, MfaService mfa, TokenRevocation tokens, AuditTrail audit,
            ClaimsPrincipal principal, CancellationToken ct) =>
        {
            var target = await TargetAsync(id, users, principal);
            if (target.Problem is not null) return target.Problem;
            var account = target.User!;
            await mfa.AdminResetAsync(account);
            tokens.Forget(account.Id);
            await audit.SecurityAsync(AuditActions.MfaReset, account.Id, account.UserName, "Two-step verification reset by an administrator", ct: ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage).WithSummary("Remove two-step verification from an account (lost phone). The person is signed out and sets it up again.");

        ops.MapPost("/staff/{id}/reset-password", async (string id, ResetStaffPasswordRequest r, UserManager<AppUser> users, TokenRevocation tokens,
            ClaimsPrincipal principal, CancellationToken ct) =>
        {
            var target = await TargetAsync(id, users, principal);
            if (target.Problem is not null) return target.Problem;
            var account = target.User!;

            // Validate first, then replace the hash and stamp in one update, so a rejected password never leaves the account without one.
            var errors = new List<IdentityError>();
            foreach (var validator in users.PasswordValidators)
            {
                var check = await validator.ValidateAsync(users, account, r.NewPassword ?? "");
                if (!check.Succeeded) errors.AddRange(check.Errors);
            }
            if (errors.Count > 0) return IdentityProblem(IdentityResult.Failed([.. errors]));

            account.PasswordHash = users.PasswordHasher.HashPassword(account, r.NewPassword!);
            var saved = await users.UpdateSecurityStampAsync(account);
            if (!saved.Succeeded) return IdentityProblem(saved);
            tokens.Forget(account.Id);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage).WithSummary("Set a new temporary password and sign the user out everywhere.");

        return ops;
    }

    /// <summary>Loads a staff account that the caller may manage: it must exist, must not be the caller, and must not be an administrator.</summary>
    private static async Task<(AppUser? User, IResult? Problem)> TargetAsync(string id, UserManager<AppUser> users, ClaimsPrincipal principal)
    {
        var account = await users.FindByIdAsync(id);
        if (account is null) return (null, EndpointResults.NotFound("Staff account not found."));
        if (account.Id == users.GetUserId(principal)) return (null, EndpointResults.Forbidden("You cannot change your own account here."));
        if (await users.IsInRoleAsync(account, StaffRoles.Admin)) return (null, EndpointResults.Forbidden("Administrator accounts are managed separately."));
        return (account, null);
    }

    private static IResult IdentityProblem(IdentityResult result) =>
        TypedResults.ValidationProblem(result.Errors.GroupBy(e => e.Code.Contains("Password", StringComparison.Ordinal) ? "Password" : e.Code.Contains("Email", StringComparison.Ordinal) || e.Code.Contains("UserName", StringComparison.Ordinal) ? "Email" : e.Code)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()), title: "Please correct the highlighted fields.");
}
