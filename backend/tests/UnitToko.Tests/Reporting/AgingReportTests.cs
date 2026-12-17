using System.Runtime.Versioning;
using MongoDB.Bson;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Inventory;
using UnitToko.Modules.Procurement;
using UnitToko.Modules.Reporting;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Inventory;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Billing;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Documents;
using UnitToko.Tests.Ordering;
using UnitToko.Tests.Procurement;
using Xunit.Abstractions;

namespace UnitToko.Tests.Reporting;

/// <summary>J10 step 2 and 3: aging and invoice-ready read the stored balances in scope; the auditor reads them and can change nothing.</summary>
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class AgingReportTests(MongoFixture fixture, ITestOutputHelper output)
{
    private static string Day(DateOnly value) => AgingReportRules.Date(value);
    private static DateTimeOffset JakartaNoon(DateOnly value) => new DateTimeOffset(value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(7)).ToUniversalTime();
    private static void Totals<TRow>(IReadOnlyList<TRow> rows, IReadOnlyList<AgingBucketTotal> buckets, Money total, Func<TRow, (string Bucket, Money Outstanding)> pick)
    {
        Assert.Equal(AgingReportRules.Buckets, buckets.Select(bucket => bucket.Bucket));
        Assert.Equal(rows.Sum(row => pick(row).Outstanding.Value), total.Value);
        Assert.Equal(total.Value, buckets.Sum(bucket => bucket.Outstanding.Value));
        foreach (var bucket in buckets) Assert.Equal(rows.Count(row => pick(row).Bucket == bucket.Bucket), bucket.Count);
    }

    [WindowsStorageFact]
    public async Task Receivables_age_by_the_stored_balance_through_every_boundary_with_partial_payment_settlement_and_scope()
    {
        await using var data = await PaymentAllocationTests.Data.CreateAsync(fixture);
        var invoices = data.Source.Read.Payment.Invoice.Service; var catalog = data.Source.Read.Catalog; var clock = catalog.Clock;
        var auditor = await catalog.Base.AddAuditorAsync(9951, CatalogAuthoringTestData.Shop);
        var other = await catalog.ActorAsync(9952, CatalogAuthoringTestData.OtherOwner, Permissions.InvoiceRead);
        var issued = data.Source.Read.Payment.Issued; var total = issued.Detail.Total.Value; var issue = issued.Detail.IssueDate; var due = issued.Detail.DueDate;
        output.WriteLine($"invoice total {total}, issued {issue}, due {due}");

        var report = await invoices.AgingAsync(auditor, Day(issue), Day(issue));
        var row = Assert.Single(report.Rows);
        Assert.Equal((data.InvoiceId, AgingReportRules.NotDue, "unpaid", total, 0), (row.InvoiceId.Value, row.Bucket, row.PaymentState, row.Outstanding.Value, row.DaysOverdue));
        Totals(report.Rows, report.Buckets, report.Outstanding, item => (item.Bucket, item.Outstanding));
        Assert.Empty((await invoices.AgingAsync(auditor, Day(issue.AddDays(1)), Day(issue.AddDays(30)))).Rows);
        Assert.Empty((await invoices.AgingAsync(other, Day(issue), Day(issue))).Rows);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => invoices.AgingAsync(data.Source.Read.Payment.Invoice.Dispatch.Courier, Day(issue), Day(issue)));
        Assert.Equal("invalid_aging_report_period", (await Assert.ThrowsAsync<DomainValidationException>(() => invoices.AgingAsync(auditor, Day(due), Day(issue)))).Code);

        var input = data.Input(0, 1000m); var preview = await data.Service.PreviewAsync(data.Actor, data.VerificationId, input);
        await data.Service.AllocateAsync(data.Actor, data.VerificationId, preview.Binding, input, PaymentAllocationTests.Data.Meta("aging-partial"));
        row = Assert.Single((await invoices.AgingAsync(auditor, Day(issue), Day(issue))).Rows);
        Assert.Equal(("partial", 1000m, 0m, total - 1000m), (row.PaymentState, row.AllocatedPayment.Value, row.ApprovedCredit.Value, row.Outstanding.Value));

        foreach (var (days, bucket) in new[] { (0, AgingReportRules.NotDue), (1, AgingReportRules.Days1To30), (30, AgingReportRules.Days1To30),
            (31, AgingReportRules.Days31To60), (60, AgingReportRules.Days31To60), (61, AgingReportRules.Days61To90), (90, AgingReportRules.Days61To90), (91, AgingReportRules.Over90) })
        {
            clock.UtcNow = JakartaNoon(due.AddDays(days));
            report = await invoices.AgingAsync(auditor, Day(issue), Day(issue)); row = Assert.Single(report.Rows);
            Assert.Equal((bucket, days, total - 1000m), (row.Bucket, row.DaysOverdue, row.Outstanding.Value));
            Assert.Equal(Day(due.AddDays(days)), report.BusinessDate);
            Totals(report.Rows, report.Buckets, report.Outstanding, item => (item.Bucket, item.Outstanding));
        }
    }

    [WindowsStorageFact]
    public async Task Approved_credit_reduces_the_aged_balance_and_a_settled_invoice_leaves_the_report()
    {
        await using var data = await ReturnFinancialApprovalTests.Data.CreateAsync(fixture, "credit");
        var payment = data.Source.Payment; var invoices = payment.Invoice.Service; var issue = payment.Issued.Detail.IssueDate; var total = payment.Issued.Detail.Total.Value;
        var auditor = await payment.Invoice.Order.Prices.Catalog.Base.AddAuditorAsync(9953, CatalogAuthoringTestData.Shop);
        Assert.Equal(total - 1000m, Assert.Single((await invoices.AgingAsync(auditor, Day(issue), Day(issue))).Rows).Outstanding.Value);
        await data.ApproveAsync(await data.PreviewAsync(), ReturnFinancialApprovalTests.Data.Meta("aging-credit"));
        var outstanding = total - 1000m - 1000.02m; output.WriteLine($"invoice total {total}, outstanding after credit {outstanding}");
        var report = await invoices.AgingAsync(auditor, Day(issue), Day(issue));
        if (outstanding == 0) { Assert.Empty(report.Rows); Assert.Equal(0m, report.Outstanding.Value); }
        else {
            var row = Assert.Single(report.Rows);
            Assert.Equal((1000m, 1000.02m, outstanding), (row.AllocatedPayment.Value, row.ApprovedCredit.Value, row.Outstanding.Value));
            Assert.Equal(outstanding, report.Outstanding.Value);
        }
    }

    [WindowsStorageFact]
    public async Task Supplier_payables_age_from_the_stored_purchase_order_due_date_and_a_missing_due_date_stays_missing()
    {
        await using (var dated = await ProcurementSupplierPayableTestData.CreateAsync(fixture, withAdvance: false))
        {
            var today = AccountingCalendar.BusinessDate(dated.Clock.UtcNow);
            var auditor = await dated.Base.AddAuditorAsync(9961, CatalogAuthoringTestData.Shop);
            var proposal = await dated.ProposeAsync("aging-recognize"); await dated.DecideAsync(proposal["proposalId"].AsInt64, "aging-recognize-approved");
            var report = await dated.Service.AgingAsync(auditor, Day(today), Day(today)); var row = Assert.Single(report.Rows);
            Assert.Equal((11250m, 0m, 11250m, AgingReportRules.NotDue), (row.Amount.Value, row.Applied.Value, row.Outstanding.Value, row.Bucket));
            Assert.NotNull(row.DueDate); var due = DateOnly.ParseExact(row.DueDate!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); output.WriteLine($"payable recorded {row.RecordedDate}, due {due}");
            Assert.Empty((await dated.Service.AgingAsync(dated.Outsider, Day(today), Day(today))).Rows);
            foreach (var (days, bucket) in new[] { (1, AgingReportRules.Days1To30), (31, AgingReportRules.Days31To60), (91, AgingReportRules.Over90) })
            {
                dated.Clock.UtcNow = JakartaNoon(due.AddDays(days));
                report = await dated.Service.AgingAsync(auditor, Day(today), Day(today)); row = Assert.Single(report.Rows);
                Assert.Equal((bucket, days), (row.Bucket, row.DaysOverdue));
                Totals(report.Rows, report.Buckets, report.Outstanding, item => (item.Bucket, item.Outstanding));
            }
        }
        await using var data = await ProcurementSupplierPayableTestData.CreateAsync(fixture, withAdvance: true);
        var day = AccountingCalendar.BusinessDate(data.Clock.UtcNow);
        var reader = await data.Base.AddAuditorAsync(9962, CatalogAuthoringTestData.Shop);
        var recognized = await data.DecideAsync((await data.ProposeAsync("aging-advance-recognize"))["proposalId"].AsInt64, "aging-advance-recognized");
        var applied = await data.ProposeAsync("aging-advance-apply", data.Apply(recognized["payableId"].AsInt64));
        await data.DecideAsync(applied["proposalId"].AsInt64, "aging-advance-applied");
        var partial = await data.Service.AgingAsync(reader, Day(day), Day(day)); var only = Assert.Single(partial.Rows);
        Assert.Equal((11250m, 4000m, 7250m, AgingReportRules.NoDueDate, 0), (only.Amount.Value, only.Applied.Value, only.Outstanding.Value, only.Bucket, only.DaysOverdue));
        Assert.Null(only.DueDate);
        Totals(partial.Rows, partial.Buckets, partial.Outstanding, item => (item.Bucket, item.Outstanding));

        // Auditor writes in procurement, catalog and inventory are refused by the server and change nothing.
        var before = await data.StateAsync();
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.PreviewAsync(reader, data.Recognize()));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Catalog.CategoryAsync(reader, CatalogAuthoringTestData.Shop, "AUDIT"));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => new StockCountService(data.Database, data.Unit, new(data.Database), data.Clock)
            .RecordCountAsync(reader, new(CatalogAuthoringTestData.Warehouse, 1, 1, 1, 1), new("aging-auditor-count", "Synthetic auditor count attempt", "synthetic-auditor")));
        Assert.Equal(before, await data.StateAsync());
    }

    [WindowsStorageFact]
    public async Task Invoice_ready_lists_accepted_receipts_until_invoiced_and_the_auditor_cannot_order_release_or_issue()
    {
        await using var data = await InvoiceReleaseTestData.CreateAsync(fixture);
        var today = Day(AccountingCalendar.BusinessDate(data.Clock.UtcNow));
        var auditor = await data.Dispatch.Base.AddAuditorAsync(9971, CatalogAuthoringTestData.Shop);
        var ready = await data.Releases.ReadyAsync(auditor, today, today); var row = Assert.Single(ready.Rows);
        Assert.Equal((data.Receipt.Id.Value, false, 0, 1), (row.ReceiptId.Value, row.Invoiced, row.DaysSinceReceipt, ready.ReadyCount));
        Assert.Empty((await data.Releases.ReadyAsync(data.Outsider, today, today)).Rows);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Releases.ReadyAsync(data.Finance, today, today));

        var original = await data.ProtectedAsync();
        var release = await data.Releases.PreviewAsync(data.Maker, data.Input);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Releases.ProposeAsync(auditor, data.Input, release.Binding, InvoiceReleaseTestData.Meta("auditor-release")));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Dispatch.Orders.PreviewAsync(auditor, data.Dispatch.Input));
        Assert.Equal(original, await data.ProtectedAsync());

        await data.DecideAsync(await data.ProposeAsync());
        var invoice = await data.Invoices.PreviewAsync(data.Finance, data.Selection);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Invoices.IssueAsync(auditor, data.Selection, invoice.Review, InvoiceReleaseTestData.Meta("auditor-invoice")));
        await data.Invoices.IssueAsync(data.Finance, data.Selection, invoice.Review, InvoiceReleaseTestData.Meta("aging-invoice"));
        ready = await data.Releases.ReadyAsync(auditor, today, today);
        Assert.Equal((true, 0), (Assert.Single(ready.Rows).Invoiced, ready.ReadyCount));
        var receivable = Assert.Single((await data.Invoices.AgingAsync(auditor, today, today)).Rows);
        Assert.Equal(("unpaid", AgingReportRules.NotDue), (receivable.PaymentState, receivable.Bucket));
    }
}
