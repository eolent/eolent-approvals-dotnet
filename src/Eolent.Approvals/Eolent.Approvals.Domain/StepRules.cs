using System.Collections.Generic;
using System.Linq;

namespace Eolent.Approvals.Domain;

/// <summary>The rules of one step that need no database (PRD D3 and W3).</summary>
public static class StepRules
{
    /// <summary>The rule names stored in the snapshot and shown by the API.</summary>
    public const string Any = "any";

    /// <summary>Every approver must approve.</summary>
    public const string All = "all";

    /// <summary>
    /// Whether the step is approved. Under <c>any</c> the first approval settles it. Under <c>all</c> every original assignee must have approved, or one approval of the escalation fallback
    /// is enough: escalation can unblock a step and never makes it harder to complete (PRD W3).
    /// </summary>
    public static bool IsApproved(string rule, IReadOnlyCollection<ApprovalAssignment> assignments)
    {
        if (assignments.Count == 0)
        {
            return false;
        }

        if (rule == Any)
        {
            return assignments.Any(static a => a.Approved);
        }

        return assignments.Where(static a => a.Source == AssigneeSources.Fallback).Any(static a => a.Approved)
            || assignments.Where(static a => a.Source == AssigneeSources.Approver).All(static a => a.Approved);
    }
}
