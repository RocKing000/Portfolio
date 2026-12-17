using Kyc.API.Data;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services.Identification;

/// <summary>
/// When the pages of a document stop being the ones the case is about (replacement, or a reviewer asking for them again), everything
/// worked out from them stops being current in the same unit of work. Nothing is deleted: rows stay as history. Does not save.
/// </summary>
public static class RouteSupersession
{
    public static async Task SupersedeDerivedAsync(KycDbContext db, Guid sessionId, string requirementKey, CancellationToken ct)
    {
        foreach (var reading in await db.DocumentOcrResults.Where(o => o.KycSessionId == sessionId && o.RequirementKey == requirementKey && o.IsCurrent).ToListAsync(ct))
            reading.IsCurrent = false;
        foreach (var comparison in await db.FaceComparisons.Where(c => c.KycSessionId == sessionId && c.DocumentKey == requirementKey && c.IsCurrent).ToListAsync(ct))
            comparison.IsCurrent = false;
        // Check results carry no selection: every result about the document, and the face match made against it, is superseded.
        foreach (var result in await db.VerificationResults.Where(r => r.KycSessionId == sessionId && r.IsCurrent
                     && (r.Station == StationKey.DOCUMENT_VERIFICATION || r.CheckType == CheckType.FACE_MATCH)).ToListAsync(ct))
            result.IsCurrent = false;
    }
}
