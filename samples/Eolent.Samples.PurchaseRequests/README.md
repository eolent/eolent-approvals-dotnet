# Purchase request sample

A small application on Eolent that uses the Approvals add-on: a person asks for a purchase, the budget owner approves it, finance approves it too when the amount is above 500 EUR, and the requester gets an e-mail with the outcome.

What it shows:

- a flow declared in code (`Sample.Flow()`): two steps, roles as approvers, a deadline in working days, reminders, a fallback approver (the director), and a step that is skipped for small amounts;
- `IApprovals.SubmitAsync` called in the same unit of work as the application's own change;
- the application learning the outcome from the events `approvals.request.approved` and `approvals.request.rejected` (`PurchaseOutcomeSubscriber`), never from the tables of Approvals;
- the kernel's outgoing e-mail (ADR 0027) through a local mail catcher.

**Not for production.** The people come from the identity module's development seed, the tokens from the test issuer (`GET /demo/tokens`), and the purchase requests live in memory: a restart loses them while the approvals stay in the database, and `GET /demo/purchase-requests` lists every request to any signed-in person (a real module scopes the list). `GET /demo/tokens` hands out the tokens of every sample person without authentication, which is why the host starts only in Development.

## Run it

You need a PostgreSQL and a mail catcher that listens on SMTP port 1025 (the hub's `conformance/mail-catcher/server.mjs --smtp-port 1025 --http-port 8097` does, and shows what arrived at `GET /received`).

```bash
docker run -d --rm --name approvals-sample-pg -e POSTGRES_PASSWORD=postgres -p 55432:5432 postgres:17-alpine
docker exec approvals-sample-pg psql -U postgres -c "create database eolent_purchase_sample"
PURCHASE_SAMPLE_CONNECTION="Host=localhost;Port=55432;Username=postgres;Password=postgres;Database=eolent_purchase_sample" \
  ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5188 \
  dotnet run -c Release --project samples/Eolent.Samples.PurchaseRequests
```

Then `scripts/e2e.sh` runs the whole story against it: submit, My approvals, the four-eyes refusal (the requester cannot decide), approve in two steps, reject, the e-mails in the catcher, and a reminder sent by the job `Approvals.Reminders.Run`.
