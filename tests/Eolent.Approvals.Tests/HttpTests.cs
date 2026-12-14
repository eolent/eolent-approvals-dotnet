using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Eolent.Approvals.Tests;

/// <summary>The module over HTTP, end to end on the in-memory provider: submit, "My approvals", decide, the refusals, the flows page.</summary>
public sealed class HttpTests
{
    private static object Submit(string id) => new { flow = "purchase-request", subject = new { module = "purchasing", entityType = "PurchaseRequest", entityId = id, title = "Laptop for Ann, 1 200 EUR", link = "/purchasing/" + id } };

    [Fact]
    public async Task A_request_goes_through_its_two_steps_and_the_requester_is_told()
    {
        await using var host = new ApprovalsHost();
        var created = await host.Client(ApprovalsHost.Ann).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(Submit("pr-1")));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var request = await ApprovalsHost.ReadAsync(created);
        var id = request.GetProperty("id").GetGuid();
        Assert.Equal("pending", request.GetProperty("state").GetString()?.ToLowerInvariant());

        // Bob (budget owner) sees it in My approvals; Carol (finance) does not yet.
        var bobInbox = await ApprovalsHost.ReadAsync(await host.Client(ApprovalsHost.Bob).GetAsync(new Uri("/api/v1/approvals/inbox", UriKind.Relative)));
        Assert.Equal(id, Assert.Single(bobInbox.GetProperty("items").EnumerateArray()).GetProperty("requestId").GetGuid());
        var carolInbox = await ApprovalsHost.ReadAsync(await host.Client(ApprovalsHost.Carol).GetAsync(new Uri("/api/v1/approvals/inbox", UriKind.Relative)));
        Assert.Empty(carolInbox.GetProperty("items").EnumerateArray());

        var decide = new Uri($"/api/v1/approvals/requests/{id}/actions/decide", UriKind.Relative);
        Assert.Equal(HttpStatusCode.OK, (await host.Client(ApprovalsHost.Bob).PostAsync(decide, ApprovalsHost.Json(new { step = 0, outcome = "approve" }))).StatusCode);
        var final = await host.Client(ApprovalsHost.Carol).PostAsync(decide, ApprovalsHost.Json(new { step = 1, outcome = "approve" }));
        Assert.Equal(HttpStatusCode.OK, final.StatusCode);
        Assert.Equal("approved", (await ApprovalsHost.ReadAsync(final)).GetProperty("state").GetString()?.ToLowerInvariant());
        Assert.Contains(host.Mail.Sent, m => m.Subject.StartsWith("Approved:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_cannot_decide_and_a_stranger_cannot_even_look()
    {
        await using var host = new ApprovalsHost();
        var created = await host.Client(ApprovalsHost.Ann).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(Submit("pr-2")));
        var id = (await ApprovalsHost.ReadAsync(created)).GetProperty("id").GetGuid();

        var agent = await host.Client(ApprovalsHost.Robot, ApprovalsHost.Bob).PostAsync(new Uri($"/api/v1/approvals/requests/{id}/actions/decide", UriKind.Relative), ApprovalsHost.Json(new { step = 0, outcome = "approve" }));
        Assert.Equal(HttpStatusCode.Forbidden, agent.StatusCode);
        Assert.Equal("Approvals.AgentsCannotDecide", (await ApprovalsHost.ReadAsync(agent)).GetProperty("code").GetString());

        var stranger = await host.Client(ApprovalsHost.Carol).GetAsync(new Uri($"/api/v1/approvals/requests/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Forbidden, stranger.StatusCode);
        var requester = await host.Client(ApprovalsHost.Ann).GetAsync(new Uri($"/api/v1/approvals/requests/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, requester.StatusCode);
    }

    [Fact]
    public async Task Submitting_needs_the_permission_and_a_known_flow()
    {
        await using var host = new ApprovalsHost();
        var denied = await host.Client(ApprovalsHost.Bob).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(Submit("pr-3")));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var unknown = await host.Client(ApprovalsHost.Ann).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(new { flow = "nope", subject = new { module = "m", entityType = "E", entityId = "1", title = "t" } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal("Approvals.Flows.Unknown", (await ApprovalsHost.ReadAsync(unknown)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_flows_page_shows_the_declared_flow()
    {
        await using var host = new ApprovalsHost();
        var flows = await ApprovalsHost.ReadAsync(await host.Client(ApprovalsHost.Ann).GetAsync(new Uri("/api/v1/approvals/flows", UriKind.Relative)));
        var flow = Assert.Single(flows.GetProperty("items").EnumerateArray());
        Assert.Equal("purchase-request", flow.GetProperty("name").GetString());
        Assert.Equal(["Budget owner", "Finance"], flow.GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("name").GetString()!).ToArray());
    }

    private static async Task<HttpResponseMessage> PostWithKeyAsync(HttpClient client, string path, object body, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = ApprovalsHost.Json(body) };
        message.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(message);
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task Deciding_twice_with_the_same_key_answers_the_first_answer_and_another_key_is_refused()
    {
        await using var host = new ApprovalsHost();
        var created = await host.Client(ApprovalsHost.Ann).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(Submit("pr-4")));
        var id = (await ApprovalsHost.ReadAsync(created)).GetProperty("id").GetGuid();
        var path = $"/api/v1/approvals/requests/{id}/actions/decide";
        var bob = host.Client(ApprovalsHost.Bob);
        var body = new { step = 0, outcome = "approve" };

        var first = await PostWithKeyAsync(bob, path, body, "decide-1");
        var repeat = await PostWithKeyAsync(bob, path, body, "decide-1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await repeat.Content.ReadAsStringAsync());

        var other = await PostWithKeyAsync(bob, path, body, "decide-2");
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task Withdrawing_twice_with_the_same_key_answers_the_first_answer()
    {
        await using var host = new ApprovalsHost();
        var created = await host.Client(ApprovalsHost.Ann).PostAsync(new Uri("/api/v1/approvals/requests", UriKind.Relative), ApprovalsHost.Json(Submit("pr-5")));
        var id = (await ApprovalsHost.ReadAsync(created)).GetProperty("id").GetGuid();
        var path = $"/api/v1/approvals/requests/{id}/actions/withdraw";
        var ann = host.Client(ApprovalsHost.Ann);

        Assert.Equal(HttpStatusCode.NoContent, (await PostWithKeyAsync(ann, path, new { }, "withdraw-1")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostWithKeyAsync(ann, path, new { }, "withdraw-1")).StatusCode);
        // A withdrawal is safe to repeat even under another key (PRD X3), so the key adds nothing to its outcome but is accepted.
        Assert.Equal(HttpStatusCode.NoContent, (await PostWithKeyAsync(ann, path, new { }, "withdraw-2")).StatusCode);
    }
}
