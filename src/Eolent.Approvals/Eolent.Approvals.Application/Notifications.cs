using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Approvals.Application;

/// <summary>The kinds of e-mail the module sends (PRD N1).</summary>
public enum MailKind
{
    /// <summary>A step became current: the assignees are asked to decide.</summary>
    StepStarted,

    /// <summary>A step is near or past its deadline: the assignees who have not decided are reminded.</summary>
    Reminder,

    /// <summary>The fallback of a step was added.</summary>
    Escalated,

    /// <summary>The requester is told the outcome.</summary>
    Approved,

    /// <summary>The requester is told the outcome, with the comment.</summary>
    Rejected,

    /// <summary>The requester is told that the request was withdrawn.</summary>
    Withdrawn,

    /// <summary>The requester is told that the owning module cancelled the request.</summary>
    Cancelled,
}

/// <summary>
/// Queues the module's e-mails through the kernel's mail sender, in the unit of work of the change that causes them (ADR 0027): a rolled-back change sends nothing, and the key
/// <c>approvals:&lt;kind&gt;:&lt;request&gt;:&lt;step&gt;:&lt;n&gt;:&lt;hash of request and person&gt;</c> makes a repeat send once. The text is the module's localized message in the tenant's default culture (a person has no language
/// of their own yet); it holds the request's title and link, never the record or its data. Without the mail module the sender refuses quietly and nothing is sent.
/// </summary>
public sealed class ApprovalNotifier(IMailSender mail, IPrincipalDirectory directory, IMessageLocalizer localizer, IDefaultCultureProvider cultures, ISettings settings, ITenantContext tenants)
{
    /// <summary>Queues one message of <paramref name="kind"/> for each of <paramref name="recipients"/>. <paramref name="number"/> tells repeats apart (the reminder number).</summary>
    public async Task SendAsync(MailKind kind, ApprovalRequest request, string? stepName, int stepIndex, int number, IReadOnlyCollection<Guid> recipients, string? comment, DateTimeOffset? dueAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(recipients);
        if (recipients.Count == 0)
        {
            return;
        }

        var tenantId = tenants.CurrentTenantId;
        var context = new LocalizationContext(
            null,
            tenantId,
            await cultures.GetTenantDefaultAsync(tenantId, cancellationToken).ConfigureAwait(false),
            await cultures.GetDeploymentDefaultAsync(cancellationToken).ConfigureAwait(false));
        var link = await AbsoluteLinkAsync(request.Link, tenantId, cancellationToken).ConfigureAwait(false);
        var arguments = new Dictionary<string, object?>
        {
            ["title"] = request.Title,
            ["flow"] = request.Flow,
            ["step"] = stepName ?? string.Empty,
            ["link"] = link ?? string.Empty,
            ["comment"] = comment ?? string.Empty,
            ["dueAt"] = dueAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? string.Empty,
        };
        var subject = localizer.Localize($"Approvals.Mail.{kind}.Subject", context, arguments)?.Text;
        var body = localizer.Localize($"Approvals.Mail.{kind}.Body", context, arguments)?.Text;
        if (subject is null || body is null)
        {
            return;
        }

        var text = link is null || body.Contains(link, StringComparison.Ordinal) ? body : body + "\n\n" + link;
        var html = "<p>" + WebUtility.HtmlEncode(text).Replace("\n\n", "</p><p>", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>";
        foreach (var chunk in recipients.Chunk(IPrincipalLookup.MaxItems))
        {
            foreach (var contact in await directory.GetContactsAsync(chunk, cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(contact.Email))
                {
                    // A person with no real address still decides in the application; nobody is mailed a made-up one.
                    continue;
                }

                var key = string.Create(CultureInfo.InvariantCulture, $"approvals:{kind.ToString().ToLowerInvariant()}:{request.Id:N}:{stepIndex}:{number}:{Recipient(request.Id, contact.Id)}");
                await mail.QueueAsync(new MailMessage(key, [contact.Email], Trim(subject), text, html), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The recipient's part of a mail key: a one-way hash of the request and the person, so the key holds no identifier of a person (hub ADR 0027) and still differs per recipient.</summary>
    private static string Recipient(Guid requestId, Guid principalId)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{requestId:N}:{principalId:N}")), 0, 12).ToLowerInvariant();

    private async Task<string?> AbsoluteLinkAsync(string? link, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(link))
        {
            return null;
        }

        if (Uri.TryCreate(link, UriKind.Absolute, out var absolute))
        {
            return absolute.Scheme is "http" or "https" ? link : null;
        }

        var baseUrl = (await settings.GetAsync<string>(ApprovalsSettings.BaseUrl, new SettingContext(tenantId), cancellationToken).ConfigureAwait(false)).Trim().TrimEnd('/');
        return baseUrl.Length == 0 ? null : baseUrl + "/" + link.TrimStart('/');
    }

    // A subject line has no line break and fits the mail sender's limit.
    private static string Trim(string subject)
    {
        var line = subject.ReplaceLineEndings(" ");
        return line.Length <= MailLimits.MaxSubjectLength ? line : line[..MailLimits.MaxSubjectLength];
    }
}

/// <summary>Finds the people who decide a step: the holders of its roles and the users that its settings list (PRD S4).</summary>
public sealed class ApproverResolver(IPrincipalDirectory directory, ISettings settings, ITenantContext tenants)
{
    /// <summary>The distinct active people for <paramref name="roles"/> and <paramref name="namedUserSettings"/>, in a stable order.</summary>
    public async Task<IReadOnlyList<Guid>> ResolveAsync(IReadOnlyList<string> roles, IReadOnlyList<string> namedUserSettings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(namedUserSettings);
        var ids = new HashSet<Guid>();
        foreach (var role in roles)
        {
            foreach (var id in await directory.GetRoleHolderIdsAsync(role, cancellationToken).ConfigureAwait(false))
            {
                ids.Add(id);
            }
        }

        var named = new HashSet<Guid>();
        var context = new SettingContext(tenants.CurrentTenantId);
        foreach (var name in namedUserSettings)
        {
            var value = await settings.GetAsync<string>(name, context, cancellationToken).ConfigureAwait(false);
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (Guid.TryParse(part, out var id))
                {
                    named.Add(id);
                }
            }
        }

        // A named user may be disabled or gone: only active users decide.
        foreach (var chunk in named.Chunk(IPrincipalLookup.MaxItems))
        {
            foreach (var contact in await directory.GetContactsAsync(chunk, cancellationToken).ConfigureAwait(false))
            {
                ids.Add(contact.Id);
            }
        }

        return [.. ids.Order()];
    }
}
