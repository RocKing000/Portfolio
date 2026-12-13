using System.Diagnostics;
using Kyc.API.Contracts.V1;

namespace Kyc.API.Services.Processing;

/// <summary>
/// Decision D11: every call to the processing service carries the service key, when one is configured, and a correlation id.
/// The id is the caller's <c>X-Correlation-ID</c> when it is well formed, otherwise the id of the current request. The key is
/// never logged; without one the processing service refuses everything but health.
/// </summary>
public sealed class ProcessingServiceHandler(string? serviceKey, IHttpContextAccessor? context) : DelegatingHandler
{
    private const int MaxCorrelationLength = 64;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove(ContractInfo.ServiceKeyHeader);
        if (!string.IsNullOrWhiteSpace(serviceKey)) request.Headers.TryAddWithoutValidation(ContractInfo.ServiceKeyHeader, serviceKey);
        request.Headers.Remove(ContractInfo.CorrelationHeader);
        request.Headers.TryAddWithoutValidation(ContractInfo.CorrelationHeader, CorrelationId());
        return base.SendAsync(request, cancellationToken);
    }

    private string CorrelationId()
    {
        var http = context?.HttpContext;
        var sent = http?.Request.Headers[ContractInfo.CorrelationHeader].ToString();
        if (IsWellFormed(sent)) return sent!;
        if (IsWellFormed(http?.TraceIdentifier)) return http!.TraceIdentifier;
        return Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
    }

    private static bool IsWellFormed(string? id) =>
        id is { Length: > 0 and <= MaxCorrelationLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
}
