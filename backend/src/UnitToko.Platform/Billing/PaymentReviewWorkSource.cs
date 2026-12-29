using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Work;

namespace UnitToko.Platform.Billing;

/// <summary>"Pekerjaan saya": submitted payment proofs waiting for the actor (unassigned, or assigned to the actor).
/// Reads through the review queue with its own authorisation and purpose; the correlation marks the summary origin.</summary>
public sealed class PaymentReviewWorkSource(PaymentDraftService payments, InvoiceService invoices) : IWorkSource
{
    public string Key => "billing.payment-reviews";
    public string Area => "finance";
    public string Label => "Bukti pembayaran menunggu pemeriksaan";
    public string Href => "/billing/payment-reviews";
    public bool AvailableTo(Func<string, bool> allowed) => allowed(Permissions.PaymentReviewRead) && allowed(Permissions.InvoiceRead);

    public async Task<WorkCount?> ReadAsync(ActorContext actor, CancellationToken ct)
    {
        var page = await payments.ListReviewQueueAsync(actor, null, new AuthorizationReadMetadata("payment-review", "work-summary-" + Guid.NewGuid().ToString("N")), ct);
        // The only stored deadline here is the due date of the invoices a waiting proof pays; each is read through the invoice owner's own authorised read.
        var due = await ReadDueDatesAsync(page.Items.Where(entry => IsWaiting(entry.State, entry.AssigneeId, actor.UserId)).SelectMany(entry => entry.Declaration.Invoices.Select(invoice => invoice.InvoiceId.Value)),
            async id => (await invoices.ReadAsync(actor, id, ct)).Detail.DueDate);
        return Summarize(page.Items.Select(entry => (entry.State, entry.AssigneeId, entry.Declaration.Submission?.SubmittedAt,
            entry.Declaration.Invoices.Select(invoice => due.TryGetValue(invoice.InvoiceId.Value, out var day) ? (DateOnly?)day : null).Min())), page.HasMore, actor.UserId);
    }

    /// <summary>A refused or missing invoice only leaves its deadline out (the count stays and nothing about the invoice is shown); a session-level denial
    /// and every other failure still fail the read.</summary>
    internal static async Task<Dictionary<long, DateOnly>> ReadDueDatesAsync(IEnumerable<long> invoiceIds, Func<long, Task<DateOnly>> read) {
        var due = new Dictionary<long, DateOnly>();
        foreach (var id in invoiceIds.Distinct()) {
            try { due[id] = await read(id); }
            catch (AuthorizationDeniedException error) when (!WorkSummaryService.IsSessionDenial(error)) { }
        }
        return due;
    }

    private static bool IsWaiting(string state, long? assigneeId, long actorId) => state == "pending" || state == "assigned" && assigneeId == actorId;

    /// <summary>Waiting = unassigned, or assigned to this actor. Nothing waiting on page one with more pages = still to be checked.
    /// DueOn = earliest invoice due date among waiting proofs on this page (an unread page may hold an earlier one when hasMore).</summary>
    internal static WorkCount? Summarize(IEnumerable<(string State, long? AssigneeId, DateTimeOffset? SubmittedAt, DateOnly? DueOn)> entries, bool hasMore, long actorId)
    {
        var waiting = entries.Where(entry => IsWaiting(entry.State, entry.AssigneeId, actorId)).ToArray();
        if (waiting.Length == 0) return hasMore ? new(0, true, null) : null;
        return new(waiting.Length, hasMore, waiting.Select(entry => entry.SubmittedAt).Where(time => time.HasValue).Min(), waiting.Select(entry => entry.DueOn).Where(day => day.HasValue).Min());
    }
}
