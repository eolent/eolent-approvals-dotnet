using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Eolent.Approvals.Contracts;
using Eolent.Approvals.Domain;
using Eolent.Kernel.Jobs;

namespace Eolent.Approvals.Application;

/// <summary>The steps a request runs on, stored with it as JSON so it never depends on old code being present (PRD F3). No delegates, no data.</summary>
public sealed record FlowSnapshot(string Name, int Version, IReadOnlyList<StepSnapshot> Steps);

/// <summary>One step of a <see cref="FlowSnapshot"/>.</summary>
public sealed record StepSnapshot(
    string Name,
    string Rule,
    bool HasSkipCondition,
    int? DeadlineWorkingDays,
    string Calendar,
    int? RemindBeforeSeconds,
    int? RemindEverySeconds,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> NamedUserSettings,
    IReadOnlyList<string> EscalationRoles,
    IReadOnlyList<string> EscalationNamedUserSettings,
    bool HasEscalation);

/// <summary>The flows that the application registered, checked once at start-up (PRD F1). A problem stops the application with one message that lists them all.</summary>
public sealed class FlowRegistry
{
    /// <summary>The most steps a flow may have.</summary>
    public const int MaxSteps = 10;

    private readonly Dictionary<string, ApprovalFlow> _flows;

    /// <summary>Checks and keeps <paramref name="flows"/>; the highest version of a name is the current one.</summary>
    public FlowRegistry(IEnumerable<ApprovalFlow> flows)
    {
        ArgumentNullException.ThrowIfNull(flows);
        var all = flows.ToList();
        var problems = new List<string>();
        foreach (var flow in all)
        {
            Check(flow, problems);
        }

        foreach (var duplicate in all.GroupBy(static f => (f.Name, f.Version)).Where(static g => g.Count() > 1))
        {
            problems.Add($"flow \"{duplicate.Key.Name}\" version {duplicate.Key.Version} is registered more than once");
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The approval flows are not valid: " + string.Join("; ", problems) + ".");
        }

        _flows = all.GroupBy(static f => f.Name).ToDictionary(static g => g.Key, static g => g.MaxBy(static f => f.Version)!, StringComparer.Ordinal);
    }

    /// <summary>The current version of every flow, by name.</summary>
    public IReadOnlyCollection<ApprovalFlow> Current => _flows.Values;

    /// <summary>The current version of the flow, or null.</summary>
    public ApprovalFlow? Find(string name) => _flows.GetValueOrDefault(name);

    /// <summary>The snapshot of <paramref name="flow"/>.</summary>
    public static FlowSnapshot Snapshot(ApprovalFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return new FlowSnapshot(
            flow.Name,
            flow.Version,
            [.. flow.Steps.Select(static s => new StepSnapshot(
                s.Name,
                s.Rule == ApproverRule.All ? StepRules.All : StepRules.Any,
                s.SkipWhen is not null,
                s.DeadlineWorkingDays,
                s.Calendar,
                s.RemindBefore is { } before ? (int)before.TotalSeconds : null,
                s.RemindEvery is { } every ? (int)every.TotalSeconds : null,
                s.Approvers.Roles,
                s.Approvers.NamedUserSettings,
                s.Escalation?.Roles ?? [],
                s.Escalation?.NamedUserSettings ?? [],
                s.Escalation is not null))]);
    }

    /// <summary>Reads a snapshot written by <see cref="Snapshot"/>.</summary>
    public static FlowSnapshot Read(string json) => JsonSerializer.Deserialize<FlowSnapshot>(json, SnapshotJson) ?? throw new InvalidOperationException("The flow snapshot of a request is empty.");

    /// <summary>Writes <paramref name="snapshot"/>.</summary>
    public static string Write(FlowSnapshot snapshot) => JsonSerializer.Serialize(snapshot, SnapshotJson);

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private static void Check(ApprovalFlow flow, List<string> problems)
    {
        var name = flow.Name ?? string.Empty;
        if (name.Length is 0 or > 100 || !name.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
        {
            problems.Add($"flow name \"{name}\" must be 1 to 100 lower-case letters, digits and hyphens");
        }

        if (flow.Version < 1)
        {
            problems.Add($"flow \"{name}\" needs a version of 1 or more");
        }

        if (flow.Steps is null || flow.Steps.Count is 0 or > MaxSteps)
        {
            problems.Add($"flow \"{name}\" needs one to {MaxSteps} steps");
            return;
        }

        foreach (var duplicate in flow.Steps.GroupBy(static s => s.Name, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            problems.Add($"flow \"{name}\" has two steps named \"{duplicate.Key}\"");
        }

        foreach (var step in flow.Steps)
        {
            var where = $"step \"{step.Name}\" of flow \"{name}\"";
            if (string.IsNullOrWhiteSpace(step.Name) || step.Name.Length > 100)
            {
                problems.Add($"a step of flow \"{name}\" needs a name of 1 to 100 characters");
            }

            if (step.Approvers is null || (step.Approvers.Roles.Count == 0 && step.Approvers.NamedUserSettings.Count == 0))
            {
                problems.Add($"{where} has no approvers");
            }

            if ((step.RemindBefore is not null || step.RemindEvery is not null || step.Escalation is not null) && step.DeadlineWorkingDays is null)
            {
                problems.Add($"{where} has a reminder or an escalation but no deadline");
            }

            if (step.RemindEvery is not null && step.RemindBefore is null)
            {
                problems.Add($"{where} has RemindEvery but no RemindBefore");
            }

            if (step.DeadlineWorkingDays is < 1 or > 365)
            {
                problems.Add($"{where} has a deadline outside 1 to 365 working days");
            }

            if (WorkingDayCalendars.BuiltIn(step.Calendar ?? string.Empty) is null)
            {
                problems.Add($"{where} names the calendar \"{step.Calendar}\", which is not one of {string.Join(", ", WorkingDayCalendars.BuiltInNames)}");
            }

            if (step.Escalation is { } escalation && escalation.Roles.Count == 0 && escalation.NamedUserSettings.Count == 0)
            {
                problems.Add($"{where} has an escalation with nobody in it");
            }
        }
    }
}

/// <summary>The deadline of a step (PRD W1): the end of the n-th working day after the day it started, in the tenant's time zone.</summary>
public static class Deadlines
{
    /// <summary>The instant the deadline ends, or null when the step has none.</summary>
    public static DateTimeOffset? DueAt(DateTimeOffset started, int? workingDays, string calendar, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (workingDays is not { } days)
        {
            return null;
        }

        var cal = WorkingDayCalendars.BuiltIn(calendar) ?? WorkingDayCalendars.BuiltIn(WorkingDayCalendars.WorkingDays)!;
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(started, zone).DateTime);
        var counted = 0;
        while (counted < days)
        {
            local = local.AddDays(1);
            if (cal.IsWorkingDay(local))
            {
                counted++;
            }
        }

        var endOfDay = local.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(endOfDay, zone), TimeSpan.Zero);
    }

    /// <summary>The time zone of a tenant's setting; UTC when it is empty or unknown.</summary>
    public static TimeZoneInfo Zone(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(name.Trim());
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return TimeZoneInfo.Utc;
            }
        }

        return TimeZoneInfo.Utc;
    }
}
