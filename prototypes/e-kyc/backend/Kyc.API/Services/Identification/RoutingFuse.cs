using Kyc.API.Contracts.V1;
using Kyc.API.Models;
using Kyc.API.Services.Assurance;

namespace Kyc.API.Services.Identification;

/// <summary>Whether a session may be routed by identification. Asked before a routed session is opened and before any page is identified.</summary>
public interface IRoutingFuse
{
    /// <summary>Empty only when this version may be routed.</summary>
    IReadOnlyList<string> ClosedReasons(WorkflowSnapshot snapshot);
}

/// <summary>
/// The production fuse of the identified journey, and the only one in the product. While <see cref="LiveRoutingApproved"/> is false
/// every routed version is closed, in every environment: it reads no environment name and no setting. The refusal also lists which
/// mandatory verification capabilities are missing. The constant is deliberately compile-time: opening it is a code change, made
/// only when the AD-5 evaluation evidence and the AD-10 approvals exist. Automated tests replace the registered service inside
/// their own test host; nothing a deployment can set does that.
/// </summary>
public sealed class RoutingFuse : IRoutingFuse
{
    public const bool LiveRoutingApproved = false;

    public IReadOnlyList<string> ClosedReasons(WorkflowSnapshot snapshot) => snapshot.IsRouted ? Reasons() : [];

    public static IReadOnlyList<string> Reasons()
    {
        var reasons = new List<string>();
        if (!LiveRoutingApproved) reasons.Add("LIVE_ROUTING_NOT_APPROVED (AD-5 evaluation evidence and AD-10 approvals are not recorded)");
        foreach (var type in RouteCatalogue.Types)
        {
            var kind = Enum.Parse<DocumentKind>(type);
            foreach (var (page, layers) in AssuranceRoutes.For(kind).Pages)
                foreach (var layer in layers.Where(l => l.Applies && l.Mandatory && l.Today != CheckOutcome.PASSED))
                    reasons.Add($"MANDATORY_CAPABILITY_MISSING {type}/{page}/{layer.Layer} ({layer.Today})");
        }
        return reasons;
    }
}
