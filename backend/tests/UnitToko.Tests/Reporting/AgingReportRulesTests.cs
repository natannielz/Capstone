using UnitToko.Modules.Accounting;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Reporting;

namespace UnitToko.Tests.Reporting;

public sealed class AgingReportRulesTests
{
    [Theory]
    [InlineData(0, AgingReportRules.NotDue)] [InlineData(1, AgingReportRules.Days1To30)] [InlineData(30, AgingReportRules.Days1To30)]
    [InlineData(31, AgingReportRules.Days31To60)] [InlineData(60, AgingReportRules.Days31To60)] [InlineData(61, AgingReportRules.Days61To90)]
    [InlineData(90, AgingReportRules.Days61To90)] [InlineData(91, AgingReportRules.Over90)] [InlineData(400, AgingReportRules.Over90)]
    public void Buckets_follow_days_past_the_stored_balance_policy_due_date(int days, string bucket) => Assert.Equal(bucket, AgingReportRules.Bucket(days));

    [Fact]
    public void Due_today_is_not_yet_due_and_one_day_later_is_overdue_by_the_existing_policy()
    {
        var due = new DateOnly(2026, 11, 1);
        var today = ReceivablesPolicy.Calculate(new Money(100m), new Money(0m), new Money(0m), due, due);
        Assert.Equal(("due", 0, AgingReportRules.NotDue), (today.Aging, today.DaysOverdue, AgingReportRules.Bucket(today.DaysOverdue)));
        var later = ReceivablesPolicy.Calculate(new Money(100m), new Money(40m), new Money(10m), due, due.AddDays(31));
        Assert.Equal(("overdue", 31, 50m, AgingReportRules.Days31To60), (later.Aging, later.DaysOverdue, later.Outstanding.Value, AgingReportRules.Bucket(later.DaysOverdue)));
        Assert.Throws<DomainValidationException>(() => AgingReportRules.Bucket(-1));
    }

    [Fact]
    public void Totals_are_the_exact_sum_of_every_row_in_every_bucket()
    {
        var (buckets, total) = AgingReportRules.Totals([(AgingReportRules.NotDue, new Money(10.01m)), (AgingReportRules.Over90, new Money(5m)),
            (AgingReportRules.Over90, new Money(0.99m)), (AgingReportRules.NoDueDate, new Money(7m))]);
        Assert.Equal(AgingReportRules.Buckets, buckets.Select(bucket => bucket.Bucket));
        Assert.Equal(23m, total.Value); Assert.Equal(total.Value, buckets.Sum(bucket => bucket.Outstanding.Value));
        Assert.Equal((2, 5.99m), (buckets.Single(b => b.Bucket == AgingReportRules.Over90).Count, buckets.Single(b => b.Bucket == AgingReportRules.Over90).Outstanding.Value));
        Assert.Equal(0, buckets.Single(b => b.Bucket == AgingReportRules.Days1To30).Count);
    }

    [Theory]
    [InlineData("2026-12-02", "2026-12-01")] [InlineData("2025-11-30", "2026-12-01")] [InlineData("2026-02-30", "2026-03-01")] [InlineData("", "2026-03-01")]
    public void A_period_must_be_ordered_real_dates_at_most_a_year_apart(string from, string to) =>
        Assert.Throws<DomainValidationException>(() => AgingReportRules.Period(from, to));

    [Fact]
    public void A_one_day_and_a_full_year_period_are_accepted()
    {
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 1)), AgingReportRules.Period("2026-12-01", "2026-12-01"));
        Assert.Equal(new DateOnly(2026, 12, 1), AgingReportRules.Period("2025-12-02", "2026-12-01").To);
    }
}
