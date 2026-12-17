using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Kyc.API.Data;
using Kyc.API.Models;
using Kyc.API.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Kyc.API.Middleware;

/// <summary>An endpoint an approver-only account may call. Without this attribute such an account is refused.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ApproverAccessAttribute : Attribute;

/// <summary>
/// Narrows an account whose only staff authority is second approval: the marked endpoints, and only for cases that are
/// waiting for a second approval or that it has answered. Administrators and operators are not affected.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ApproverScopedAttribute : TypeFilterAttribute
{
    public ApproverScopedAttribute() : base(typeof(ApproverScopeFilter)) { }
}

public sealed class ApproverScopeFilter(KycDbContext db) : IAsyncActionFilter
{
    public static bool IsApproverOnly(ClaimsPrincipal user) =>
        !user.IsInRole(Roles.Administrator) && !user.IsInRole(Roles.KycOperator);

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        if (IsApproverOnly(user))
        {
            var ct = context.HttpContext.RequestAborted;
            var known = Guid.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId);
            var allowed = known && context.ActionDescriptor.EndpointMetadata.OfType<ApproverAccessAttribute>().Any()
                && await ApproverAuthority.IdentityAsync(db, userId, ct) is { IsApprover: true };
            var raw = context.RouteData.Values.GetValueOrDefault("sessionId") ?? context.RouteData.Values.GetValueOrDefault("id");
            if (allowed && raw is not null)
                allowed = Guid.TryParse(raw.ToString(), out var caseId)
                    && (await ApproverAuthority.VisibleCasesAsync(db, userId, ct)).Contains(caseId);
            if (!allowed)
            {
                context.Result = new ObjectResult(new ProblemDetails
                {
                    Status = 403, Title = "Access denied.", Extensions = { ["code"] = "FORBIDDEN" },
                }) { StatusCode = 403 };
                return;
            }
        }
        await next();
    }
}
