using System.Collections.Immutable;
using System.Globalization;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Contracts;

namespace UnitToko.Modules.Reporting;

/// <summary>Read-only aging of stored balances. The program spec names no bucket boundaries, so the report states its own:
/// not yet due (due today included), 1-30, 31-60, 61-90 and over 90 days past the due date, plus no stored due date.</summary>
public static class AgingReportRules
{
    public const string NotDue = "not_due", Days1To30 = "days_1_30", Days31To60 = "days_31_60", Days61To90 = "days_61_90",
        Over90 = "over_90", NoDueDate = "no_due_date";
    public static readonly ImmutableArray<string> Buckets = [NotDue, Days1To30, Days31To60, Days61To90, Over90, NoDueDate];
    // shortcut: the whole scope is read in one transaction and refused above this size, never truncated; page it when a shop exceeds it.
    public const int MaximumRows = 2_000;
    public const int MaximumPeriodDays = 366;

    public static string Bucket(int daysOverdue) => daysOverdue switch
    {
        < 0 => throw new DomainValidationException("aging_report_invalid", "Days overdue cannot be negative"),
        0 => NotDue, <= 30 => Days1To30, <= 60 => Days31To60, <= 90 => Days61To90, _ => Over90
    };

    public static (DateOnly From, DateOnly To) Period(string from, string to)
    {
        var start = AccountingReportRules.EndDate(from); var end = AccountingReportRules.EndDate(to);
        if (start > end || end.DayNumber - start.DayNumber >= MaximumPeriodDays)
            throw new DomainValidationException("invalid_aging_report_period", "Select a start date on or before the end date, at most one year apart");
        return (start, end);
    }

    public static bool InPeriod(DateOnly date, DateOnly from, DateOnly to) => date >= from && date <= to;
    public static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DomainValidationException TooLarge() => new("aging_report_too_large",
        "This selection exceeds the supported report size; select a shorter period");

    /// <summary>Totals are the sums of every returned row, per bucket and overall; no row is left out.</summary>
    public static (ImmutableArray<AgingBucketTotal> Buckets, Money Outstanding) Totals(IEnumerable<(string Bucket, Money Outstanding)> rows)
    {
        var list = rows.ToArray();
        var buckets = Buckets.Select(bucket => new AgingBucketTotal(bucket, list.Count(row => row.Bucket == bucket),
            list.Where(row => row.Bucket == bucket).Aggregate(new Money(0m), (sum, row) => Money.Add(sum, row.Outstanding)))).ToImmutableArray();
        return (buckets, buckets.Aggregate(new Money(0m), (sum, bucket) => Money.Add(sum, bucket.Outstanding)));
    }
}

public sealed record AgingBucketTotal(string Bucket, int Count, Money Outstanding);
public sealed record ReceivableAgingRow(LongId InvoiceId, string InvoiceNumber, string BuyerName, string IssueDate, string DueDate,
    Money Total, Money AllocatedPayment, Money ApprovedCredit, Money Outstanding, string PaymentState, int DaysOverdue, string Bucket);
public sealed record ReceivablesAgingReport(string BusinessDate, string From, string To, IReadOnlyList<ReceivableAgingRow> Rows,
    IReadOnlyList<AgingBucketTotal> Buckets, Money Outstanding);
public sealed record PayableAgingRow(LongId PayableId, string SupplierName, string CommercialReference, string InvoiceDocumentReference,
    string RecordedDate, string? DueDate, Money Amount, Money Applied, Money Outstanding, int DaysOverdue, string Bucket);
public sealed record PayablesAgingReport(string BusinessDate, string From, string To, IReadOnlyList<PayableAgingRow> Rows,
    IReadOnlyList<AgingBucketTotal> Buckets, Money Outstanding);
public sealed record InvoiceReadyRow(LongId ShipmentId, LongId ReceiptId, string ReceivedDate, string BuyerName, int AcceptedLines,
    bool Invoiced, int DaysSinceReceipt);
public sealed record InvoiceReadyReport(string BusinessDate, string From, string To, IReadOnlyList<InvoiceReadyRow> Rows, int ReadyCount);
