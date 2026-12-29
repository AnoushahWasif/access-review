using System.Text.Json;
using System.Text.Json.Nodes;

namespace AccessReview.Core.Approvals;

/// <summary>Who is doing something: an Admin on their own, or one whose request another Admin approved.</summary>
public sealed record Actor(Guid Id, Guid? ApprovalId = null, Guid? ApprovedBy = null)
{
    public bool IsApproved => ApprovalId is not null;

    /// <summary>The audit data for the action, plus who approved it if somebody had to.</summary>
    public JsonObject AuditData(object? data)
    {
        var json = JsonSerializer.SerializeToNode(data ?? new { }, JsonSerializerOptions.Web)!.AsObject();
        if (IsApproved)
        {
            json["approvalId"] = ApprovalId;
            json["approvedBy"] = ApprovedBy;
        }
        return json;
    }
}
