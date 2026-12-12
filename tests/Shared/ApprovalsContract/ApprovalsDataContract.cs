using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Api;
using Eolent.Approvals.Application;
using Eolent.Approvals.Contracts;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Approvals.DataContract;

/// <summary>
/// What the database does for Approvals, run on each real provider: a request runs its steps in order, four-eyes and agents are refused, a decision counts once, delegates decide for the delegator,
/// reminders and the escalation happen once however often the job runs, and a final request frees the record for a new one. Identity is a fake (people and roles are a dictionary), the mail sender records
/// what it is given and ignores a key it has seen, like the real one.
/// </summary>
public abstract class ApprovalsDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly Guid Carol = Guid.Parse("c0000000-0000-4000-8000-000000000003");
    private static readonly Guid Dave = Guid.Parse("d0000000-0000-4000-8000-000000000004");
    private static readonly Guid Erin = Guid.Parse("e0000000-0000-4000-8000-000000000005");
    private static readonly Guid Robot = Guid.Parse("f0000000-0000-4000-8000-000000000006");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Directory : IPrincipalDirectory
    {
        public Dictionary<string, List<Guid>> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<Guid> Active { get; } = [Ann, Bob, Carol, Dave, Erin];

        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>(Roles.TryGetValue(roleName, out var ids) ? [.. ids.Where(Active.Contains).Order()] : []);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Where(Active.Contains).Select(static id => new PrincipalContact(id, id.ToString("N")[..8] + "@example.test", "Person " + id.ToString("N")[..4]))]);
    }

    private sealed class Mailbox : IMailSender
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _keys = [];

        public ConcurrentQueue<MailMessage> Sent { get; } = new();

        public Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_keys.Add(message.Key))
                {
                    return Task.FromResult(MailQueueResult.AlreadyQueued);
                }
            }

            Sent.Enqueue(message);
            return Task.FromResult(MailQueueResult.Queued);
        }
    }

    private sealed class Callers : ICallerAccessor
    {
        public Caller? Current { get; set; }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class World : IAsyncDisposable
    {
        public required ServiceProvider Host { get; init; }

        public required Directory People { get; init; }

        public required Mailbox Mail { get; init; }

        public required Callers Who { get; init; }

        public required Clock Time { get; init; }

        public ValueTask DisposeAsync() => Host.DisposeAsync();

        public void As(Guid user) => Who.Current = new Caller(PrincipalKind.User, user, TenantA);

        public void AsAgent(Guid agent, Guid onBehalfOf) => Who.Current = new Caller(PrincipalKind.Agent, agent, TenantA, onBehalfOf);

        public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = Host.CreateAsyncScope();
            return await work(scope.ServiceProvider);
        }

        public Task<ApprovalRequestView> SubmitAsync(string flow, string entityId, string? key = null, string? data = null)
            => InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().SubmitAndCommitAsync(
                new SubmitApproval(flow, new ApprovalSubject("purchasing", "PurchaseRequest", entityId, "Laptop for Ann", "/purchasing/" + entityId), data is null ? null : JsonDocument.Parse(data).RootElement.Clone(), key),
                CancellationToken.None));

        public Task<ApprovalRequestView> DecideAsync(Guid requestId, int step, string outcome, string? comment = null)
            => InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().DecideAsync(requestId, new DecideRequest(step, outcome, comment), CancellationToken.None));

        public Task<int> RunJobAsync() => InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().RunDueAsync(CancellationToken.None));

        public Task<int> SetAsync(string name, string value) => InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ISettings>().SetAsync(name, SettingLevel.Tenant, value, new SettingContext(TenantA));
            return 0;
        });
    }

    private static ApprovalFlow Purchase() => new("purchase-request", 1,
    [
        new ApprovalStepDefinition("Budget owner", StepApprovers.OfRoles("Budget owner"), DeadlineWorkingDays: 3, RemindBefore: TimeSpan.FromHours(24), RemindEvery: TimeSpan.FromHours(12), Escalation: StepApprovers.OfRoles("Director")),
        new ApprovalStepDefinition("Finance", StepApprovers.OfRoles("Finance"), ApproverRule.All),
    ]);

    private static ApprovalFlow Skippable() => new("small-purchase", 1,
    [
        new ApprovalStepDefinition("Director", StepApprovers.OfRoles("Director"), SkipWhen: static data => data.TryGetProperty("amount", out var a) && a.GetDecimal() < 1000m),
    ]);

    private async Task<World> NewWorldAsync()
    {
        var database = Guid.NewGuid().ToString();
        var people = new Directory();
        people.Roles["Budget owner"] = [Bob];
        people.Roles["Finance"] = [Carol, Dave];
        people.Roles["Director"] = [Erin];
        var mail = new Mailbox();
        var who = new Callers();
        var time = new Clock(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddSingleton(Purchase());
        services.AddSingleton(Skippable());
        services.AddEolent(m => m.AddModule(new Eolent.Audit.Api.AuditModule()).AddModule(new Eolent.Identity.Api.IdentityModule()).AddModule(new Eolent.Settings.Api.SettingsModule()).AddModule(new Eolent.Jobs.Api.JobsModule()).AddModule(new ApprovalsModule()));
        services.AddEolentTenancy();
        services.AddEolentAuthorization();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        services.AddEolentAudit();
        services.AddEolentSettings();
        services.AddSingleton<IPrincipalDirectory>(people);
        services.AddSingleton<IMailSender>(mail);
        services.AddSingleton<ICallerAccessor>(who);
        services.AddSingleton<TimeProvider>(time);
        var host = services.BuildServiceProvider(validateScopes: true);
        await Task.CompletedTask;
        return new World { Host = host, People = people, Mail = mail, Who = who, Time = time };
    }

    [Fact]
    public async Task A_request_runs_its_steps_in_order_and_the_requester_hears_the_outcome()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-1");
        Assert.Equal(ApprovalState.Pending, request.State);
        Assert.Equal(0, request.CurrentStep);
        Assert.Equal([Bob], request.Steps[0].Assignees);
        Assert.NotNull(request.Steps[0].DueAt);
        Assert.Single(w.Mail.Sent);

        w.As(Bob);
        var afterFirst = await w.DecideAsync(request.Id, 0, "approve");
        Assert.Equal(1, afterFirst.CurrentStep);
        Assert.Equal([Carol, Dave], afterFirst.Steps[1].Assignees);

        // "all": one approval is not enough.
        w.As(Carol);
        var afterOne = await w.DecideAsync(request.Id, 1, "approve");
        Assert.Equal(ApprovalState.Pending, afterOne.State);
        w.As(Dave);
        var done = await w.DecideAsync(request.Id, 1, "approve");
        Assert.Equal(ApprovalState.Approved, done.State);
        Assert.Null(done.CurrentStep);
        Assert.Equal(3, done.Decisions.Count);
        Assert.Contains(w.Mail.Sent, m => m.Subject.StartsWith("Approved:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_requester_cannot_decide_their_own_request_unless_the_flow_allows_it()
    {
        await using var w = await NewWorldAsync();
        w.People.Roles["Budget owner"] = [Ann, Bob];
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-2");
        Assert.Contains(Ann, request.Steps[0].Assignees);
        var refused = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(request.Id, 0, "approve"));
        Assert.Equal(ApprovalErrors.OwnRequest, refused.Code);
        Assert.Equal(403, refused.Status);

        await w.SetAsync(ApprovalsSettings.AllowSelfApproval, "purchase-request");
        var allowed = await w.DecideAsync(request.Id, 0, "approve");
        Assert.Equal(1, allowed.CurrentStep);
    }

    [Fact]
    public async Task An_agent_never_decides_even_for_an_approver()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-3");
        w.AsAgent(Robot, Bob);
        var refused = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(request.Id, 0, "approve"));
        Assert.Equal(ApprovalErrors.AgentsCannotDecide, refused.Code);
    }

    [Fact]
    public async Task A_rejection_needs_a_comment_ends_the_request_and_frees_the_record()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-4");
        w.As(Bob);
        await Assert.ThrowsAsync<EolentValidationException>(() => w.DecideAsync(request.Id, 0, "reject"));
        var rejected = await w.DecideAsync(request.Id, 0, "reject", "Too expensive");
        Assert.Equal(ApprovalState.Rejected, rejected.State);
        Assert.Contains(w.Mail.Sent, m => m.Subject.StartsWith("Rejected:", StringComparison.Ordinal) && m.Text.Contains("Too expensive", StringComparison.Ordinal));

        var again = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(request.Id, 0, "approve"));
        Assert.Equal(ApprovalErrors.NotPending, again.Code);

        // The final request does not block a new one for the same record.
        w.As(Ann);
        var second = await w.SubmitAsync("purchase-request", "pr-4");
        Assert.NotEqual(request.Id, second.Id);
    }

    [Fact]
    public async Task A_second_request_for_the_same_record_is_refused_unless_it_is_a_repeat()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var first = await w.SubmitAsync("purchase-request", "pr-5", "key-1");
        var repeat = await w.SubmitAsync("purchase-request", "pr-5", "key-1");
        Assert.Equal(first.Id, repeat.Id);
        var other = await Assert.ThrowsAsync<EolentException>(() => w.SubmitAsync("purchase-request", "pr-5", "key-2"));
        Assert.Equal(ApprovalErrors.AlreadyPending, other.Code);
        Assert.Equal(409, other.Status);
    }

    [Fact]
    public async Task A_step_with_nobody_to_decide_refuses_the_request_and_saves_nothing()
    {
        await using var w = await NewWorldAsync();
        w.People.Roles["Budget owner"] = [];
        w.As(Ann);
        var refused = await Assert.ThrowsAsync<EolentException>(() => w.SubmitAsync("purchase-request", "pr-6"));
        Assert.Equal(ApprovalErrors.NoApprover, refused.Code);
        w.People.Roles["Budget owner"] = [Bob];
        var ok = await w.SubmitAsync("purchase-request", "pr-6");
        Assert.Equal(ApprovalState.Pending, ok.State);
    }

    [Fact]
    public async Task A_step_whose_condition_holds_is_skipped_and_a_request_with_every_step_skipped_is_approved_at_once()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var small = await w.SubmitAsync("small-purchase", "pr-7", data: """{ "amount": 250 }""");
        Assert.Equal(ApprovalState.Approved, small.State);
        Assert.Empty(small.Decisions);
        Assert.Equal("skipped", small.Steps[0].State);
        var large = await w.SubmitAsync("small-purchase", "pr-8", data: """{ "amount": 5000 }""");
        Assert.Equal(ApprovalState.Pending, large.State);
    }

    [Fact]
    public async Task A_delegate_decides_for_the_delegator_during_the_delegation_only()
    {
        await using var w = await NewWorldAsync();
        w.As(Bob);
        await w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().DelegateAsync(Bob, Erin, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 18), null, CancellationToken.None);
            return 0;
        });
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-9");

        w.As(Erin);
        var inbox = await w.InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().InboxAsync(CancellationToken.None));
        var item = Assert.Single(inbox);
        Assert.Equal(Bob, item.OnBehalfOf);

        var decided = await w.DecideAsync(request.Id, 0, "approve");
        Assert.Equal(Erin, decided.Decisions[0].DecidedBy);
        Assert.Equal(Bob, decided.Decisions[0].OnBehalfOf);
        Assert.Equal(1, decided.CurrentStep);

        // After the delegation ended a delegate is nobody.
        w.As(Ann);
        var next = await w.SubmitAsync("purchase-request", "pr-10");
        w.Time.Advance(TimeSpan.FromDays(10));
        w.As(Erin);
        var refused = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(next.Id, 0, "approve"));
        Assert.Equal(403, refused.Status);
    }

    [Fact]
    public async Task Reminders_and_the_escalation_happen_once_however_often_the_job_runs()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-11");
        var started = w.Mail.Sent.Count;

        // Before the first reminder nothing happens.
        Assert.Equal(0, await w.RunJobAsync());

        // Monday 09:00 + 3 working days = end of Thursday; the first reminder is 24 hours before.
        w.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await w.RunJobAsync());
        Assert.Equal(0, await w.RunJobAsync());
        Assert.Equal(started + 1, w.Mail.Sent.Count);
        Assert.Contains(w.Mail.Sent, m => m.Subject.StartsWith("Reminder:", StringComparison.Ordinal));

        // Past the deadline: the fallback is added once and told.
        w.Time.Advance(TimeSpan.FromDays(2));
        await w.RunJobAsync();
        await w.RunJobAsync();
        w.As(Ann);
        var view = await w.InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().GetAsync(request.Id, true, CancellationToken.None));
        Assert.Contains(Erin, view.Steps[0].Assignees);
        Assert.Single(w.Mail.Sent, static m => m.Subject.StartsWith("Approval overdue:", StringComparison.Ordinal));

        // The fallback can decide.
        w.As(Erin);
        var decided = await w.DecideAsync(request.Id, 0, "approve");
        Assert.Equal(1, decided.CurrentStep);
    }

    [Fact]
    public async Task A_fallback_who_is_already_an_approver_keeps_one_assignment_and_only_new_people_are_told()
    {
        await using var w = await NewWorldAsync();

        // The fallback role holds the budget owner too, who is already an approver of the step (PRD W3).
        w.People.Roles["Director"] = [Bob, Erin];
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-12");

        w.Time.Advance(TimeSpan.FromDays(6));
        Assert.True(await w.RunJobAsync() >= 1);
        Assert.Equal(0, await w.RunJobAsync());

        var view = await w.InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().GetAsync(request.Id, true, CancellationToken.None));
        Assert.Single(view.Steps[0].Assignees, Bob);
        Assert.Single(view.Steps[0].Assignees, Erin);

        // Only the person who was added is told about the escalation (the count the event carries).
        Assert.Single(w.Mail.Sent, static m => m.Subject.StartsWith("Approval overdue:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_step_that_is_current_after_its_first_reminder_instant_gets_one_reminder_at_the_next_run()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        await w.SubmitAsync("purchase-request", "pr-13");

        // The job did not run for days: the first reminder instant is long past, still only one reminder goes out now, and none again at the same time.
        w.Time.Advance(TimeSpan.FromDays(3.5));
        Assert.Equal(1, await w.RunJobAsync());
        Assert.Equal(0, await w.RunJobAsync());
        Assert.Single(w.Mail.Sent, static m => m.Subject.StartsWith("Reminder:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_approved_and_rejected_events_carry_the_subject_and_outcome_that_owning_modules_read()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var skipped = await w.SubmitAsync("small-purchase", "pr-20", data: "{\"amount\":500}");
        Assert.Equal(ApprovalState.Approved, skipped.State);
        var second = await w.SubmitAsync("purchase-request", "pr-21");
        w.As(Bob);
        await w.DecideAsync(second.Id, 0, "reject", "Too expensive");

        var messages = await w.InScopeAsync(sp => sp.GetRequiredService<IOutboxStore>().GetDueAsync(200, w.Time.GetUtcNow().AddYears(1), CancellationToken.None));

        // A module that owns the record reads these fields from the event (the purchase request sample does): they are part of the contract.
        var approved = Assert.Single(messages, static m => m.Type == ApprovalEvents.RequestApproved);
        var approvedData = JsonDocument.Parse(approved.Json).RootElement.GetProperty("data");
        Assert.Equal(skipped.Id, approvedData.GetProperty("requestId").GetGuid());
        Assert.Equal(Ann, approvedData.GetProperty("requestedBy").GetGuid());
        Assert.Equal("purchasing", approvedData.GetProperty("subject").GetProperty("module").GetString());
        Assert.Equal("PurchaseRequest", approvedData.GetProperty("subject").GetProperty("entityType").GetString());
        Assert.Equal("pr-20", approvedData.GetProperty("subject").GetProperty("entityId").GetString());
        Assert.Equal(JsonValueKind.String, approvedData.GetProperty("decidedAt").ValueKind);

        var rejected = Assert.Single(messages, static m => m.Type == ApprovalEvents.RequestRejected);
        var rejectedData = JsonDocument.Parse(rejected.Json).RootElement.GetProperty("data");
        Assert.Equal(second.Id, rejectedData.GetProperty("requestId").GetGuid());
        Assert.Equal("pr-21", rejectedData.GetProperty("subject").GetProperty("entityId").GetString());
        Assert.Equal("purchasing", rejectedData.GetProperty("subject").GetProperty("module").GetString());
        Assert.Equal(Bob, rejectedData.GetProperty("decidedBy").GetGuid());
        Assert.Equal("Budget owner", rejectedData.GetProperty("step").GetString());
    }

    [Fact]
    public async Task Without_the_read_permission_a_person_lists_the_requests_they_took_part_in()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-30");
        var none = new RequestFilter(null, null, null, null, null, null);
        Task<IReadOnlyList<Guid>> Visible(Guid who)
        {
            w.As(who);
            return w.InScopeAsync(async sp => (IReadOnlyList<Guid>)[.. (await sp.GetRequiredService<ApprovalService>().ListAsync(none, false, 50, null, CancellationToken.None)).Items.Select(static i => i.Id)]);
        }

        // The requester and the current assignee see it; somebody who has nothing to do with it does not.
        Assert.Equal([request.Id], await Visible(Ann));
        Assert.Equal([request.Id], await Visible(Bob));
        Assert.Empty(await Visible(Erin));

        // A person who decided still sees it afterwards, and the next assignee sees it once the step is theirs.
        w.As(Bob);
        await w.DecideAsync(request.Id, 0, "approve");
        Assert.Equal([request.Id], await Visible(Bob));
        Assert.Equal([request.Id], await Visible(Carol));

        // The active delegate of an assignee sees it too.
        w.As(Carol);
        await w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().DelegateAsync(Carol, Erin, DateOnly.FromDateTime(w.Time.GetUtcNow().UtcDateTime), DateOnly.FromDateTime(w.Time.GetUtcNow().UtcDateTime).AddDays(3), null, CancellationToken.None);
            return 0;
        });
        Assert.Equal([request.Id], await Visible(Erin));
    }

    [Fact]
    public async Task A_delegate_lists_only_the_requests_of_the_flows_the_delegation_covers()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-31");
        var none = new RequestFilter(null, null, null, null, null, null);
        var today = DateOnly.FromDateTime(w.Time.GetUtcNow().UtcDateTime);
        Task<int> Count(Guid who)
        {
            w.As(who);
            return w.InScopeAsync(async sp => (await sp.GetRequiredService<ApprovalService>().ListAsync(none, false, 50, null, CancellationToken.None)).Items.Count);
        }

        // Bob delegates for another flow only: Erin sees nothing of this one; the same delegation for this flow shows it.
        w.As(Bob);
        await w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().DelegateAsync(Bob, Erin, today, today.AddDays(3), ["small-purchase"], CancellationToken.None);
            return 0;
        });
        Assert.Equal(0, await Count(Erin));

        w.As(Bob);
        await w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().DelegateAsync(Bob, Dave, today, today.AddDays(3), ["purchase-request"], CancellationToken.None);
            return 0;
        });
        Assert.Equal(1, await Count(Dave));
        Assert.Equal(request.Id, (await w.InScopeAsync(sp => sp.GetRequiredService<ApprovalService>().GetAsync(request.Id, false, CancellationToken.None))).Id);
    }

    [Fact]
    public async Task The_requester_can_withdraw_and_the_owning_module_can_cancel()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var first = await w.SubmitAsync("purchase-request", "pr-12");
        w.As(Bob);
        var forbidden = await Assert.ThrowsAsync<EolentException>(() => w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().WithdrawAndCommitAsync(first.Id, CancellationToken.None);
            return 0;
        }));
        Assert.Equal(403, forbidden.Status);

        w.As(Ann);
        await w.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<ApprovalService>().WithdrawAndCommitAsync(first.Id, CancellationToken.None);
            await sp.GetRequiredService<ApprovalService>().WithdrawAndCommitAsync(first.Id, CancellationToken.None);
            return 0;
        });
        var second = await w.SubmitAsync("purchase-request", "pr-12");
        var cancelled = await w.InScopeAsync(async sp =>
        {
            var count = await sp.GetRequiredService<IApprovals>().CancelAsync(new ApprovalSubjectKey("purchasing", "PurchaseRequest", "pr-12"), "record-deleted", CancellationToken.None);
            await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return count;
        });
        Assert.Equal(1, cancelled);
        var views = await w.InScopeAsync(sp => sp.GetRequiredService<IApprovals>().GetForSubjectAsync(new ApprovalSubjectKey("purchasing", "PurchaseRequest", "pr-12"), CancellationToken.None));
        Assert.Equal([ApprovalState.Withdrawn, ApprovalState.Cancelled], views.Select(static v => v.State).Order());
        Assert.Contains(views, v => v.Id == second.Id);
    }

    [Fact]
    public async Task The_same_person_cannot_decide_the_same_step_twice()
    {
        await using var w = await NewWorldAsync();
        w.As(Ann);
        var request = await w.SubmitAsync("purchase-request", "pr-13");
        w.As(Bob);
        await w.DecideAsync(request.Id, 0, "approve");
        // Step 1 is now current; Bob decided step 0, not this one, and is no assignee of it.
        var refused = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(request.Id, 0, "approve"));
        Assert.Equal(ApprovalErrors.StepChanged, refused.Code);
        w.As(Carol);
        await w.DecideAsync(request.Id, 1, "approve");
        var twice = await Assert.ThrowsAsync<EolentException>(() => w.DecideAsync(request.Id, 1, "approve"));
        Assert.Equal(ApprovalErrors.AlreadyDecided, twice.Code);
    }
}
