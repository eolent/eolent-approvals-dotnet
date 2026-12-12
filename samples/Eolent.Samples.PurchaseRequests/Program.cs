using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Api;
using Eolent.Approvals.Contracts;
using Eolent.Audit.Api;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Jobs.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Events;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Mail.Api;
using Eolent.Samples.PurchaseRequests;
using Eolent.Settings.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// A purchase-request application on Eolent: a person asks for a purchase, the budget owner and (above 500) finance approve it, and the requester hears the outcome by e-mail.
// The sample shows how a module (here only a few lines in this host) uses Approvals: it declares a flow, calls IApprovals.SubmitAsync in its unit of work, and reacts to approvals.request.approved
// and approvals.request.rejected. THIS SAMPLE IS NOT FOR PRODUCTION: tokens come from the test issuer, and the purchase requests live in memory.
var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("The purchase request sample uses test tokens and runs only in Development.");
}

var connection = builder.Configuration["PURCHASE_SAMPLE_CONNECTION"] ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=eolent_purchase_sample";
builder.Configuration.AddInMemoryCollection(Sample.IdentitySettings());
using var key = System.Security.Cryptography.RSA.Create(2048);
var issuer = new TestTokenIssuer(key);

builder.Services.AddSingleton(Sample.Flow());
builder.Services.AddEolent(modules => modules
    .AddModule(new AuditModule())
    .AddModule(new IdentityModule())
    .AddModule(new SettingsModule())
    .AddModule(new JobsModule())
    .AddModule(new MailModule())
    .AddModule(new ApprovalsModule()));
builder.Services.AddEolentTenancy(options =>
{
    options.Mode = TenancyMode.SingleTenant;
    options.BuiltInTenantId = Sample.Tenant;
    options.BuiltInTenantName = "Sample company";
});
builder.Services.AddEolentAuthorization();
builder.Services.AddScoped<IGrantStore>(static provider => provider.GetRequiredService<IdentityGrantStore>());
builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
builder.Services.AddEolentSettings();
builder.Services.AddEolentDataProtection(builder.Configuration);
builder.Services.AddEolentOutgoingAddresses(builder.Configuration);
builder.Services.AddEolentListQueries();
builder.Services.AddEolentData<SampleContext>((_, options) => options.UseEolentPostgreSql(connection));
builder.Services.AddEolentAudit();
builder.Services.AddEolentOutbox();
builder.Services.AddEolentJobs(options => options.PollInterval = TimeSpan.FromSeconds(2));
builder.Services.AddEolentTestAuthentication(issuer);
builder.Services.AddSingleton<PurchaseRequests>();
// Registered after the modules, so it starts after the identity module has seeded the people.
builder.Services.AddHostedService(provider => new Seeder(provider));
builder.Services.AddSingleton<IEventSubscriber, PurchaseOutcomeSubscriber>();

var app = builder.Build();
app.UseEolentProblemDetails();
app.UseRouting();
app.UseAuthentication();
app.UseEolentAuthenticationCheck();
app.UseEolentTenancy();
app.UseEolentAuthorization();
app.MapEolentIdentity();
app.MapEolentJobs();
app.MapEolentSettings();
app.MapEolentAudit();
app.MapEolentApprovals();

// The application's own part: a purchase request, kept in memory, that asks Approvals for a decision.
app.MapPost("/demo/purchase-requests", async (HttpContext context, PurchaseRequests store, IApprovals approvals, IUnitOfWork unit) =>
{
    var body = await context.Request.ReadFromJsonAsync<NewPurchase>(context.RequestAborted) ?? throw new BadHttpRequestException("A body is needed.");
    if (string.IsNullOrWhiteSpace(body.Title) || body.Amount <= 0)
    {
        throw new BadHttpRequestException("A title and a positive amount are needed.");
    }

    var item = new PurchaseItem(Guid.CreateVersion7(), body.Title.Trim(), body.Amount);
    var view = await approvals.SubmitAsync(
        new SubmitApproval(Sample.FlowName, new ApprovalSubject("purchasing", "PurchaseRequest", item.Id.ToString(), $"{item.Title}, {item.Amount} EUR", "/purchase-requests/" + item.Id), JsonSerializer.SerializeToElement(new { amount = item.Amount }), item.Id.ToString()),
        context.RequestAborted);
    await unit.CommitAsync(context.RequestAborted);

    // Kept only once the approval request is saved, so a refused submission leaves nothing behind.
    store.Add(item);
    return Results.Created("/demo/purchase-requests/" + item.Id, new { item.Id, item.Title, item.Amount, item.Status, approvalRequestId = view.Id });
}).RequireAuthenticatedCaller();
app.MapGet("/demo/purchase-requests", (PurchaseRequests store) => Results.Ok(store.All())).RequireAuthenticatedCaller();

// Development only: the test tokens of the sample's people, so that a script (scripts/e2e.sh) or a person with curl can act as them.
app.MapGet("/demo/tokens", () => Results.Ok(Sample.People.ToDictionary(static p => p.Key, p => issuer.Issue(new TestPrincipal(p.Key, p.Value.Id, Sample.Tenant)))));

await using (var scope = app.Services.CreateAsyncScope())
{
    var context = scope.ServiceProvider.GetRequiredService<SampleContext>();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await context.Database.EnsureCreatedAsync();
            break;
        }
        catch (Exception exception) when (attempt < 30 && exception is not OperationCanceledException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}

await app.RunAsync();
return 0;

namespace Eolent.Samples.PurchaseRequests
{
    /// <summary>The body of the sample's create operation.</summary>
    internal sealed record NewPurchase(string Title, decimal Amount);

    /// <summary>A purchase request of the sample.</summary>
    internal sealed class PurchaseItem(Guid id, string title, decimal amount)
    {
        public Guid Id { get; } = id;

        public string Title { get; } = title;

        public decimal Amount { get; } = amount;

        public string Status { get; set; } = "waiting for approval";
    }

    /// <summary>The sample's data: in memory, so the sample needs no table of its own.</summary>
    internal sealed class PurchaseRequests
    {
        private readonly ConcurrentDictionary<Guid, PurchaseItem> _items = new();

        public void Add(PurchaseItem item) => _items[item.Id] = item;

        public IReadOnlyList<PurchaseItem> All() => [.. _items.Values.OrderBy(static i => i.Title, StringComparer.Ordinal)];

        public void SetStatus(string id, string status)
        {
            if (Guid.TryParse(id, out var key) && _items.TryGetValue(key, out var item))
            {
                item.Status = status;
            }
        }
    }

    /// <summary>The module's reaction to a decision: it learns the outcome from the events of Approvals, never from its tables.</summary>
    internal sealed class PurchaseOutcomeSubscriber(PurchaseRequests store) : IEventSubscriber
    {
        /// <inheritdoc />
        public IReadOnlyCollection<string> EventTypes { get; } = [ApprovalEvents.RequestApproved, ApprovalEvents.RequestRejected, ApprovalEvents.RequestWithdrawn, ApprovalEvents.RequestCancelled];

        /// <inheritdoc />
        public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            using var data = JsonDocument.Parse(envelope.Data.GetRawText());
            var subject = data.RootElement.GetProperty("subject");
            if (subject.GetProperty("module").GetString() == "purchasing")
            {
                store.SetStatus(subject.GetProperty("entityId").GetString()!, Status(envelope.Type));
            }

            return Task.CompletedTask;
        }

        private static string Status(string eventType) => eventType switch
        {
            ApprovalEvents.RequestApproved => "approved",
            ApprovalEvents.RequestRejected => "rejected",
            ApprovalEvents.RequestWithdrawn => "withdrawn",
            _ => "cancelled",
        };
    }

    /// <summary>The context of the sample: the kernel's, with the models of the installed modules.</summary>
    internal sealed class SampleContext(DbContextOptions<SampleContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    internal sealed class Seeder(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Sample.SeedAsync(services, services.GetRequiredService<IConfiguration>());

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal static class Sample
    {
        public static readonly Guid Tenant = Guid.Parse("5a3d7d1e-0000-4000-8000-000000000001");

        internal sealed record Person(Guid Id, string Email, string[] Roles);

        public static readonly IReadOnlyDictionary<string, Person> People = new Dictionary<string, Person>(StringComparer.Ordinal)
        {
            ["ann"] = new(Guid.Parse("a0000000-0000-4000-8000-000000000001"), "ann@example.com", []),
            ["bob"] = new(Guid.Parse("b0000000-0000-4000-8000-000000000002"), "bob@example.com", ["Budget owner"]),
            ["carol"] = new(Guid.Parse("c0000000-0000-4000-8000-000000000003"), "carol@example.com", ["Finance"]),
            ["dave"] = new(Guid.Parse("d0000000-0000-4000-8000-000000000004"), "dave@example.com", ["Finance"]),
            ["erin"] = new(Guid.Parse("e0000000-0000-4000-8000-000000000005"), "erin@example.com", ["Director"]),
        };

        /// <summary>The flow: the budget owner decides within a working day (a reminder is due at once, so a sample run shows one), finance decides above 500 EUR, the director is the fallback.</summary>
        public const string FlowName = "purchase-request";

        public static ApprovalFlow Flow() => new(FlowName, 1,
        [
            new ApprovalStepDefinition("Budget owner", StepApprovers.OfRoles("Budget owner"), DeadlineWorkingDays: 1, RemindBefore: TimeSpan.FromDays(30), RemindEvery: TimeSpan.FromDays(1), Escalation: StepApprovers.OfRoles("Director")),
            new ApprovalStepDefinition("Finance", StepApprovers.OfRoles("Finance"), ApproverRule.Any, SkipWhen: static data => data.TryGetProperty("amount", out var amount) && amount.GetDecimal() <= 500m),
        ]);

        /// <summary>The settings of the identity module: the test issuer passes as it is and the people are seeded. Every person may submit and read the flows; the module's own permissions are what the flow needs.</summary>
        public static IReadOnlyDictionary<string, string?> IdentitySettings()
        {
            string[] permissions = ["Approvals.Requests", "Approvals.Requests.Submit", "Approvals.Flows", "Approvals.Flows.Read", "Approvals.Delegations", "Jobs.Runs.Read", "Approvals.Reminders", "Approvals.Reminders.Run"];
            var principals = People.Select(p => (new TestPrincipal(p.Key, p.Value.Id, Tenant), p.Value.Email, p.Key == "erin", (IReadOnlyCollection<string>)permissions)).ToArray();
            var settings = new Dictionary<string, string?>(IdentitySeedSettings.Build(principals), StringComparer.Ordinal)
            {
                ["Eolent:OutgoingAddresses:Exempt:0"] = "127.0.0.1:1025",
            };
            return settings;
        }

        /// <summary>Roles for the flow's steps, their holders, and the mail relay (a local mail catcher on port 1025, see compose.yaml).</summary>
        public static async Task SeedAsync(IServiceProvider services, IConfiguration configuration)
        {
            using var tenant = AmbientTenantContext.Use(Tenant);
            // The seed acts as the sample's administrator (erin), because granting a role needs the permissions it holds.
            using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, People["erin"].Id, Tenant));
            await using var scope = services.CreateAsyncScope();
            var identity = scope.ServiceProvider.GetRequiredService<IdentityService>();
            foreach (var roleName in People.Values.SelectMany(static p => p.Roles).Distinct(StringComparer.Ordinal))
            {
                Eolent.Identity.Domain.Role? role = null;
                foreach (var existing in (await identity.ListRolesAsync(200, null, CancellationToken.None)).Items)
                {
                    if (existing.Name == roleName)
                    {
                        role = existing;
                    }
                }

                role ??= await identity.CreateRoleAsync(new CreateRole(roleName), CancellationToken.None);
                foreach (var person in People.Where(p => p.Value.Roles.Contains(roleName)))
                {
                    var user = await identity.GetUserAsync(person.Value.Id, CancellationToken.None);
                    if (!(await identity.RoleIdsOfAsync([user.Id], CancellationToken.None)).GetValueOrDefault(user.Id, []).Contains(role.Id))
                    {
                        await identity.AssignAsync(user, role, CancellationToken.None);
                    }
                }
            }

            var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
            await settings.SetAsync("Mail.Smtp.Host", SettingLevel.Global, configuration["PURCHASE_SAMPLE_SMTP_HOST"] ?? "127.0.0.1");
            await settings.SetAsync("Mail.Smtp.Port", SettingLevel.Global, 1025);
            await settings.SetAsync("Mail.Smtp.Security", SettingLevel.Global, "none");
            await settings.SetAsync("Mail.Sender.TenantDomains", SettingLevel.Global, "example.com");
            await settings.SetAsync("Mail.Sender.Address", SettingLevel.Tenant, "approvals@example.com", new SettingContext(Tenant));
            await settings.SetAsync("Approvals.BaseUrl", SettingLevel.Tenant, "https://app.example.com", new SettingContext(Tenant));
        }
    }
}
