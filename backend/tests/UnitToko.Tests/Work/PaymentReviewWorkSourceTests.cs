using System.Runtime.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform.Billing;
using UnitToko.Tests.Documents;
using UnitToko.Tests.Ordering;

namespace UnitToko.Tests.Work;

/// <summary>J11 step 2 against real records: the deadline of a waiting proof is the stored due date of the invoice it pays.</summary>
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class PaymentReviewWorkSourceTests(MongoFixture fixture)
{
    [WindowsStorageFact]
    public async Task Deadline_is_the_stored_invoice_due_date_of_the_waiting_proof_and_ends_when_it_is_no_longer_waiting_for_the_reader() {
        await using var data = await PaymentVerificationTestData.CreateAsync(fixture); await PaymentReviewActionTests.Grant(data);
        data.NewService(data.Read.Catalog.Client, out var invoices);
        var source = new PaymentReviewWorkSource(data.Read.Payment.Service, invoices);
        var stored = InvoiceBson.Date((await data.Rows(InvoiceBson.Invoices).Find(new BsonDocument()).SingleAsync())["dueDate"]);

        var waiting = await source.ReadAsync(data.Reader, default);
        Assert.Equal(1, waiting!.Count); Assert.False(waiting.HasMore); Assert.Equal(stored, waiting.DueOn);

        // Claimed by another reviewer, the proof no longer waits for the reader, so its due date is not the reader's deadline.
        var shown = await data.Service.ReadReviewActionsAsync(data.Reviewer, data.Read.DeclarationId);
        await data.Service.RecordReviewActionAsync(data.Reviewer, data.Read.DeclarationId, 0, new(shown.Binding, "claim"), PaymentVerificationTestData.Meta("work-source-claim"));
        Assert.Null(await source.ReadAsync(data.Reader, default));
    }
}
