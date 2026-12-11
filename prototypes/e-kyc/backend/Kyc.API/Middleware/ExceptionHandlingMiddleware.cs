using Kyc.API.Interfaces;
using Kyc.API.Services.Auth;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Middleware;

/// <summary>
/// Maps domain exceptions to RFC 7807 problem responses with a stable <c>code</c> extension,
/// so every API error has the same shape. Internal details are never returned to clients.
/// </summary>
public sealed class ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            var (status, code, title, errors) = ex switch
            {
                RequestValidationException v => (400, "VALIDATION_FAILED", v.Message, v.Errors),
                AuthenticationFailedException a => (401, "AUTHENTICATION_FAILED", a.Message, null),
                UnauthorizedAccessException => (403, "FORBIDDEN", "Access denied.", null),
                Kyc.API.Services.Tasks.TaskSubmissionException t => (400, "TASK_REJECTED", t.Message, null),
                Kyc.API.Services.Tasks.IdempotencyConflictException ic => (409, "IDEMPOTENCY_CONFLICT", ic.Message, null),
                KeyNotFoundException k => (404, "NOT_FOUND", k.Message, null),
                WorkflowViolationException w => (409, w.Code, w.Message, null),
                DbUpdateConcurrencyException => (409, "CONCURRENT_UPDATE", "The session was updated by another request. Refresh and retry.", null),
                ProcessingUnavailableException p => (503, "PROCESSING_UNAVAILABLE", p.Message, null),
                EvidenceDeletedException d => (410, "EVIDENCE_DELETED", d.Message, null),
                IdentifierUnavailableException i => (410, "IDENTIFIER_UNAVAILABLE", i.Message, null),
                EvidenceUnavailableException => (500, "EVIDENCE_UNAVAILABLE", "The image cannot be served. The incident was logged.", null),
                OperationCanceledException when context.RequestAborted.IsCancellationRequested => (499, "CLIENT_CLOSED_REQUEST", "Request cancelled.", null),
                _ => (500, "INTERNAL_ERROR", "An unexpected error occurred.", (IReadOnlyDictionary<string, string[]>?)null),
            };

            if (status >= 500) logger.LogError(ex, "Unhandled error for {Method} {Path}", context.Request.Method, context.Request.Path);
            else logger.LogInformation("Request {Method} {Path} rejected: {Code}", context.Request.Method, context.Request.Path, code);

            var problem = new ProblemDetails
            {
                Status = status,
                Title = title,
                Type = $"https://ekyc.local/errors/{code.ToLowerInvariant()}",
                Instance = context.Request.Path,
            };
            problem.Extensions["code"] = code;
            problem.Extensions["traceId"] = context.TraceIdentifier;
            if (errors is not null) problem.Extensions["errors"] = errors;

            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
        }
    }
}
