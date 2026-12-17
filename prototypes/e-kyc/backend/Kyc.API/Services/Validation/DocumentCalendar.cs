using Kyc.API.Configuration;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Validation;

/// <summary>"Today" for document dates: the injected clock in the configured document time zone.</summary>
public sealed class DocumentCalendar(TimeProvider clock, IOptions<ProcessingOptions> options)
{
    public DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(),
        TimeZoneInfo.FindSystemTimeZoneById(options.Value.DocumentTimeZone)).DateTime);
}
