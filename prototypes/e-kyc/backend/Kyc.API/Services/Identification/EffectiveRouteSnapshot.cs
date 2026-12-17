using Kyc.API.Models;

namespace Kyc.API.Services.Identification;

/// <summary>
/// Turns a routed snapshot into the snapshot the requirement engine and verifier should work on: the neutral ANY_SUPPORTED /
/// ANY_PAGE requirement is replaced by the concrete requirement of the server-established route (same key, the selected type,
/// the route's pages). The stored snapshot is never modified; this view is built at load time and never persisted.
/// With no established route the requirement stays neutral, so no page can satisfy it. Legacy and unrouted snapshots are returned unchanged.
/// </summary>
public static class EffectiveRouteSnapshot
{
    public static WorkflowSnapshot Resolve(WorkflowSnapshot snapshot, string? selectedDocumentType)
    {
        if (!snapshot.IsRouted || snapshot.Requirements is not { Count: > 0 } requirements) return snapshot;
        if (selectedDocumentType is null || !RouteCatalogue.Types.Contains(selectedDocumentType)
            || !Enum.TryParse<RequiredDocumentType>(selectedDocumentType, out var type)) return snapshot;
        var roles = RouteCatalogue.RolesFor(selectedDocumentType);
        var resolved = requirements.Select(r => r.DocumentType != RequiredDocumentType.ANY_SUPPORTED ? r : r with
        {
            DocumentType = type, OcrProfile = type.ToString(),
            Sides = roles.Select((role, i) => new RequirementSideSnapshot(role, Label(role), null, i + 1, true)).ToList(),
        }).ToList();
        return snapshot with { Requirements = resolved };
    }

    private static string Label(string role) => role switch
    {
        "FRONT" => "Front", "BACK" => "Back", "INFO_PAGE" => "Photo page", "ADDRESS_PAGE" => "Address page", _ => role,
    };
}
