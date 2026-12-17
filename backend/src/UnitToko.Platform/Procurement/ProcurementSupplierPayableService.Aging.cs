using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Modules.Reporting;
using UnitToko.Platform.Authorization;
using B = UnitToko.Platform.Procurement.ProcurementSupplierPayableBson;
using R = UnitToko.Platform.Procurement.ProcurementRequestBson;

namespace UnitToko.Platform.Procurement;

public sealed partial class ProcurementSupplierPayableService
{
    /// <summary>Open supplier payables recorded in the period, aged from the verified payable head at today's business date.
    /// The due date is the purchase order's stored payment-terms due date; without one the row says so and is never given one.</summary>
    public async Task<PayablesAgingReport> AgingAsync(ActorContext actor, string from, string to, CancellationToken ct = default)
    {
        var period = AgingReportRules.Period(from, to); await StorageAsync(ct);
        return await authorization.ReadAsync<PayablesAgingReport>(actor, async (authority, tx, token) => {
            foreach (var permission in new[] { Permissions.ProcurementPayableRead, Permissions.ProcurementRead })
                AuthorizationStore.Require(ScopePolicy.Compile(actor, authority, permission, Now));
            var today = AccountingCalendar.BusinessDate(Now); var rows = new List<PayableAgingRow>();
            // shortcut: scans every payable head and keeps the readable ones; add a location index filter when payables reach the row limit.
            var raws = await Rows(B.Payables).Find(tx, new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync(token);
            foreach (var raw in raws) {
                try { _ = ReadQuery(actor, authority, R.Location(raw["location"])); }
                catch (AuthorizationDeniedException) { continue; }
                var recorded = AccountingCalendar.BusinessDate(new DateTimeOffset(raw["recordedAt"].ToUniversalTime()));
                if (!AgingReportRules.InPeriod(recorded, period.From, period.To)) continue;
                if (rows.Count >= AgingReportRules.MaximumRows) throw AgingReportRules.TooLarge();
                var payable = await PayableRootAsync(tx, raw["_id"].AsInt64, token);
                var capacity = await PayableOnlyCapacityAsync(tx, payable, token);
                var amount = Money.Parse(capacity["totalAmount"].AsString); var applied = Money.Parse(capacity["appliedAmount"].AsString);
                var outstanding = Money.Parse(capacity["remainingAmount"].AsString);
                if (Money.Add(applied, outstanding) != amount) throw B.Broken();
                if (outstanding.Value == 0) continue;
                var valuation = await valuations.ReadPayableSourceAsync(database, tx, payable["valuationAllocationId"].AsInt64, token);
                var stored = valuation.Receipt["source"]["proposal"]["input"]["paymentTerms"]["dueDate"];
                DateOnly? due = stored.IsBsonNull ? null : PurchaseOrderBson.Date(stored);
                var days = 0; var bucket = AgingReportRules.NoDueDate;
                if (due is { } dueDate) {
                    // The receivable balance policy ages any stored balance; the payable head supplies total, applied and remaining.
                    var balance = ReceivablesPolicy.Calculate(amount, applied, new Money(0m), dueDate, today);
                    if (balance.Outstanding != outstanding) throw B.Broken();
                    days = balance.DaysOverdue; bucket = AgingReportRules.Bucket(days);
                }
                rows.Add(new(new(payable["_id"].AsInt64), payable["supplierName"].AsString, payable["commercialReference"].AsString,
                    payable["invoiceDocumentReference"].AsString, AgingReportRules.Date(recorded), due is { } value ? AgingReportRules.Date(value) : null,
                    amount, applied, outstanding, days, bucket));
            }
            await CompleteReadAsync(actor, authority, tx, null, token);
            var (buckets, total) = AgingReportRules.Totals(rows.Select(row => (row.Bucket, row.Outstanding)));
            return new PayablesAgingReport(AgingReportRules.Date(today), AgingReportRules.Date(period.From), AgingReportRules.Date(period.To),
                [.. rows.OrderByDescending(row => row.DaysOverdue).ThenBy(row => row.PayableId.Value)], buckets, total);
        }, ct);
    }
}
