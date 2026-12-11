using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Approvals.Application;
using Eolent.Approvals.Contracts;
using Eolent.Approvals.Domain;

namespace Eolent.Approvals.Tests;

/// <summary>The use cases, with the store replaced by a list in memory: the rules of the module are tested without a database.</summary>
public sealed class ApprovalRequestServiceTests
{
    private sealed class MemoryStore : IApprovalRequestStore
    {
        public List<ApprovalRequest> Rows { get; } = [];

        public Task<ApprovalRequest?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<ApprovalRequest>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ApprovalRequest>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<IReadOnlyList<ApprovalRequest>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ApprovalRequest>>([.. Rows.Where(r => r.Name.Contains(text, StringComparison.Ordinal)).Take(limit)]);

        public Task<ApprovalRequestPage> ListAsync(int limit, ApprovalRequestPosition? after, CancellationToken cancellationToken)
            => Task.FromResult(new ApprovalRequestPage([.. Rows.OrderByDescending(static r => r.CreatedAt).Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(ApprovalRequest entity) => Rows.Add(entity);
    }

    private sealed class CountingUnit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private static (ApprovalRequestService Service, MemoryStore Store, CountingUnit Unit) Create()
    {
        var store = new MemoryStore();
        var unit = new CountingUnit();
        return (new ApprovalRequestService(store, unit, new Ids(), TimeProvider.System), store, unit);
    }

    [Fact]
    public async Task A_new_entity_is_stored_and_committed_once()
    {
        var (service, store, unit) = Create();
        var created = await service.CreateAsync(new CreateApprovalRequest("First"), CancellationToken.None);
        Assert.Equal("First", Assert.Single(store.Rows).Name);
        Assert.Equal(created.Id, store.Rows[0].Id);
        Assert.Equal(1, unit.Commits);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_name_that_is_empty_is_refused_and_nothing_is_stored(string name)
    {
        var (service, store, unit) = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(new CreateApprovalRequest(name), CancellationToken.None));
        Assert.Empty(store.Rows);
        Assert.Equal(0, unit.Commits);
    }

    [Fact]
    public async Task A_name_that_is_too_long_is_refused()
    {
        var (service, _, _) = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(new CreateApprovalRequest(new string('x', CreateApprovalRequestValidator.NameLength + 1)), CancellationToken.None));
    }

    [Fact]
    public async Task A_change_without_a_name_leaves_the_entity_alone()
    {
        var (service, _, unit) = Create();
        var created = await service.CreateAsync(new CreateApprovalRequest("First"), CancellationToken.None);
        await service.UpdateAsync(created, new UpdateApprovalRequest(), CancellationToken.None);
        Assert.Equal("First", created.Name);
        Assert.Equal(2, unit.Commits);
    }

    [Fact]
    public async Task A_change_with_a_name_renames_the_entity()
    {
        var (service, _, _) = Create();
        var created = await service.CreateAsync(new CreateApprovalRequest("First"), CancellationToken.None);
        await service.UpdateAsync(created, new UpdateApprovalRequest { Name = "Second" }, CancellationToken.None);
        Assert.Equal("Second", created.Name);
    }

    [Fact]
    public async Task An_entity_that_does_not_exist_is_not_found()
    {
        var (service, _, _) = Create();
        await Assert.ThrowsAsync<EolentException>(() => service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task The_lookup_for_other_modules_finds_by_id_by_many_ids_and_by_text()
    {
        var (service, _, _) = Create();
        var first = await service.CreateAsync(new CreateApprovalRequest("Alpha"), CancellationToken.None);
        var second = await service.CreateAsync(new CreateApprovalRequest("Beta"), CancellationToken.None);
        Assert.Equal("Alpha", (await service.GetAsync(first.Id, CancellationToken.None))?.Name);
        Assert.Null(await service.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(2, (await service.GetManyAsync([first.Id, second.Id, Guid.NewGuid()], CancellationToken.None)).Count);
        Assert.Equal("Beta", Assert.Single(await service.SearchAsync("et", 10, CancellationToken.None)).Name);
    }

    [Fact]
    public async Task The_total_counts_every_entity_of_the_tenant()
    {
        var (service, _, _) = Create();
        await service.CreateAsync(new CreateApprovalRequest("A"), CancellationToken.None);
        await service.CreateAsync(new CreateApprovalRequest("B"), CancellationToken.None);
        Assert.Equal(2, await service.CountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_lookup_refuses_an_unbounded_request()
    {
        var (service, _, _) = Create();
        var tooMany = Enumerable.Range(0, IApprovalRequestLookup.MaxItems + 1).Select(static _ => Guid.NewGuid()).ToList();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetManyAsync(tooMany, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", IApprovalRequestLookup.MaxItems + 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", 0, CancellationToken.None));
    }
}
