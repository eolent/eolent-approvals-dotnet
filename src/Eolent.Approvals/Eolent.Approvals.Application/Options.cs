namespace Eolent.Approvals.Application;

/// <summary>The limits of the module and the names of its settings.</summary>
public sealed class ApprovalsOptions
{
    /// <summary>The most reminders one step sends (PRD W2).</summary>
    public int MaxRemindersPerStep { get; set; } = 10;

    /// <summary>The most steps one run of the reminder job handles.</summary>
    public int MaxStepsPerRun { get; set; } = 200;

    /// <summary>The longest <c>data</c> of a submit, in bytes (PRD S1).</summary>
    public int MaxDataBytes { get; set; } = 16 * 1024;
}

/// <summary>The names of the module's settings (all of scope tenant).</summary>
public static class ApprovalsSettings
{
    /// <summary>An IANA time zone name; deadlines end at midnight there. <c>UTC</c> by default.</summary>
    public const string TimeZone = "Approvals.TimeZone";

    /// <summary>Flow names, comma-separated, whose requesters may decide their own request (PRD D5). Empty by default.</summary>
    public const string AllowSelfApproval = "Approvals.AllowSelfApproval";

    /// <summary>The address of the application, put before a relative link of a subject in e-mails (<c>https://app.example.com</c>).</summary>
    public const string BaseUrl = "Approvals.BaseUrl";
}

/// <summary>The codes of the errors of the module (declared in <c>module.json</c>).</summary>
public static class ApprovalErrors
{
    /// <summary>The subject already has a pending request of the flow.</summary>
    public const string AlreadyPending = "Approvals.Requests.AlreadyPending";

    /// <summary>A step has nobody to decide.</summary>
    public const string NoApprover = "Approvals.Requests.NoApprover";

    /// <summary>The step is not the current one any more.</summary>
    public const string StepChanged = "Approvals.Requests.StepChanged";

    /// <summary>The person decided this step already.</summary>
    public const string AlreadyDecided = "Approvals.Requests.AlreadyDecided";

    /// <summary>The requester may not decide their own request.</summary>
    public const string OwnRequest = "Approvals.Requests.OwnRequest";

    /// <summary>An agent never decides.</summary>
    public const string AgentsCannotDecide = "Approvals.AgentsCannotDecide";

    /// <summary>The request is final.</summary>
    public const string NotPending = "Approvals.Requests.NotPending";

    /// <summary>No flow of that name is registered.</summary>
    public const string UnknownFlow = "Approvals.Flows.Unknown";

    /// <summary>A delegation is not allowed.</summary>
    public const string InvalidDelegation = "Approvals.Delegations.Invalid";
}
