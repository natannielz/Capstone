using System.Runtime.Versioning;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Documents;
using D = UnitToko.Tests.Procurement.ProcurementSettlementTestData;

namespace UnitToko.Tests.Procurement;

[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class ProcurementSettlementImportPickerTests(MongoFixture fixture)
{
    [WindowsStorageFact]
    public async Task Unapproved_import_is_not_offered_and_never_blocks_the_approved_ones()
    {
        await using var data = await D.CreateAsync(fixture);
        var staged = (await data.Disbursement.Bank.Statements.StageAsync("settlement-awaiting", data.DebitOriginal("ADV-DEBIT-0002"), "synthetic-awaiting.csv"))["importId"].AsInt64;
        var offered = (await data.Service.BankImportsAsync(data.Verifier, data.DisbursementId))["items"].AsBsonArray.Select(item => item["id"].AsInt64).ToArray();
        Assert.Contains(data.BankImportId, offered); Assert.DoesNotContain(staged, offered);
        // Choosing the unapproved import directly is still refused.
        var refused = await Assert.ThrowsAsync<PersistenceConflictException>(() => data.PreviewAsync(input: data.Input() with { BankImportId = staged }));
        Assert.Equal("bank_statement_not_approved", refused.Code);
    }
}
