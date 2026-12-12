using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Api;
using Eolent.Approvals.Contracts;
using Eolent.Identity.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Approvals.Tests;

/// <summary>
/// The Approvals module in a real pipeline (tenancy, authentication, permissions, errors, the data layer on the in-memory provider): what the endpoints do over HTTP. The in-memory provider enforces no unique
/// index and has no transactions, so what the database enforces is tested on PostgreSQL and SQL Server in the data contract. People and roles are a fake directory; mail is a recording sender.
/// </summary>
public sealed class ApprovalsHost : IAsyncDisposable
{
    public static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    public static readonly Guid Bob = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    public static readonly Guid Carol = Guid.Parse("c0000000-0000-4000-8000-000000000003");
    public static readonly Guid Robot = Guid.Parse("f0000000-0000-4000-8000-000000000006");

    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<TenantInfo?>(id == ConformanceFixture.TenantA ? new(id, "alpha", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Directory : IPrincipalDirectory
    {
        private static readonly Dictionary<string, Guid[]> Roles = new(StringComparer.OrdinalIgnoreCase) { ["Budget owner"] = [Bob], ["Finance"] = [Carol] };

        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>(Roles.TryGetValue(roleName, out var ids) ? ids : []);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Select(static id => new PrincipalContact(id, id.ToString("N")[..8] + "@example.test", null))]);
    }

    public sealed class Mailbox : IMailSender
    {
        public ConcurrentQueue<MailMessage> Sent { get; } = new();

        public Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken)
        {
            Sent.Enqueue(message);
            return Task.FromResult(MailQueueResult.Queued);
        }
    }

    private sealed class NoTransformation : Microsoft.AspNetCore.Authentication.IClaimsTransformation
    {
        public Task<System.Security.Claims.ClaimsPrincipal> TransformAsync(System.Security.Claims.ClaimsPrincipal principal) => Task.FromResult(principal);
    }

    public Mailbox Mail { get; } = new();

    public ApprovalsHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new ApprovalFlow("purchase-request", 1,
        [
            new ApprovalStepDefinition("Budget owner", StepApprovers.OfRoles("Budget owner"), DeadlineWorkingDays: 3),
            new ApprovalStepDefinition("Finance", StepApprovers.OfRoles("Finance")),
        ]));
        builder.Services.AddEolent(modules => modules
            .AddModule(new Eolent.Audit.Api.AuditModule())
            .AddModule(new Eolent.Identity.Api.IdentityModule())
            .AddModule(new Eolent.Settings.Api.SettingsModule())
            .AddModule(new Eolent.Jobs.Api.JobsModule())
            .AddModule(new ApprovalsModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization();
        var grants = new InMemoryGrantStore();
        grants.Set(Ann, ConformanceFixture.TenantA, false, "Approvals.Requests", "Approvals.Requests.Submit", "Approvals.Flows", "Approvals.Flows.Read");
        grants.Set(Bob, ConformanceFixture.TenantA, false);
        grants.Set(Carol, ConformanceFixture.TenantA, false);
        grants.Set(Robot, ConformanceFixture.TenantA, false, "Approvals.Requests", "Approvals.Requests.Submit");
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentAudit();
        builder.Services.AddSingleton<IPrincipalDirectory>(new Directory());
        builder.Services.AddSingleton<IMailSender>(Mail);
        builder.Services.AddEolentTestAuthentication(_issuer);
        // The identity module maps tokens to principals in its database; here the principals are the test tokens themselves.
        builder.Services.Replace(ServiceDescriptor.Transient<Microsoft.AspNetCore.Authentication.IClaimsTransformation, NoTransformation>());
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentApprovals();
        // Only the operations of this module are described: the other modules are hosted for their services, not their endpoints.
        _app.MapEolentOpenApi(options =>
        {
            options.Title = "Eolent Approvals";
            options.CheckManifests = false;
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public HttpClient Client(Guid subject, Guid? onBehalfOf = null)
    {
        var client = _app.GetTestClient();
        var principal = onBehalfOf is { } user
            ? new TestPrincipal("test", subject, ConformanceFixture.TenantA, user)
            : new TestPrincipal("test", subject, ConformanceFixture.TenantA);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    public static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _issuer.Dispose();
    }
}
