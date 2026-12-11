using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Kyc.API.Services;
using Microsoft.AspNetCore.Mvc;

namespace Kyc.API.Controllers;

[ApiController]
[Produces("application/json")]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
public abstract class ApiControllerBase : ControllerBase
{
    protected Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    protected string CurrentUserName =>
        User.FindFirstValue(JwtRegisteredClaimNames.UniqueName) ?? User.Identity?.Name ?? "anonymous";

    protected string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

    protected AdminActor Actor => new(CurrentUserId, CurrentUserName, ClientIp);
}
