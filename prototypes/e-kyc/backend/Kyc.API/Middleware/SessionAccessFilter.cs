using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Kyc.API.Middleware;

/// <summary>
/// Protects applicant session endpoints. The caller must present the session's capability token
/// (returned once at creation) in <c>X-KYC-Session-Token</c>. Authenticated administrators and
/// operators may read (GET) any session but cannot drive an applicant's workflow.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class SessionAccessAttribute : TypeFilterAttribute
{
    public SessionAccessAttribute() : base(typeof(SessionAccessFilter)) { }
}

public sealed class SessionAccessFilter(IKycSessionService sessions) : IAsyncActionFilter
{
    public const string HeaderName = "X-KYC-Session-Token";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.RouteData.Values.TryGetValue("id", out var raw) || !Guid.TryParse(raw?.ToString(), out var id))
        {
            context.Result = new NotFoundResult();
            return;
        }

        var http = context.HttpContext;
        var isStaffRead = HttpMethods.IsGet(http.Request.Method)
            && (http.User.IsInRole(Roles.Administrator) || http.User.IsInRole(Roles.KycOperator));

        if (!isStaffRead)
        {
            var token = http.Request.Headers[HeaderName].ToString();
            if (string.IsNullOrEmpty(token) || token.Length > 128 || !await sessions.ValidateAccessTokenAsync(id, token, http.RequestAborted))
            {
                // Same response for "no such session" and "wrong token" to avoid session enumeration.
                context.Result = new ObjectResult(new ProblemDetails
                {
                    Status = 403, Title = "A valid session token is required.", Extensions = { ["code"] = "SESSION_TOKEN_INVALID" },
                }) { StatusCode = 403 };
                return;
            }
        }
        await next();
    }
}
