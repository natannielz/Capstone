using MongoDB.Bson;
using UnitToko.Modules.Identity;
using UnitToko.Platform.Authorization;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Documents;

namespace UnitToko.Tests.Ordering;

public sealed partial class RefundSettlementTests
{
    [WindowsStorageFact]
    public async Task Recorded_payouts_of_a_case_list_by_their_transfer_for_the_independent_verifier_only() {
        await using var data = await Data.CreateAsync(fixture); var caseId = data.PayoutRecord["caseId"].AsInt64;
        var listed = await data.Service.ListSettlementPayoutsAsync(data.Verifier, caseId, null);
        var item = Assert.Single(listed.Items); Assert.False(listed.HasMore); Assert.Equal(data.PayoutId, item["payoutId"].AsInt64); Assert.False(item["verified"].AsBoolean);
        Assert.Equal(data.PayoutRecord["input"]["transferReference"], item["transferReference"]); Assert.Equal(data.PayoutRecord["input"]["amount"], item["amount"]);
        Assert.Empty((await data.Service.ListSettlementPayoutsAsync(data.Verifier, caseId, data.PayoutId)).Items);
        var preview = await data.PreviewAsync(); await data.VerifyAsync(preview, "settlement-list-verified");
        Assert.True(Assert.Single((await data.Service.ListSettlementPayoutsAsync(data.Verifier, caseId, null)).Items)["verified"].AsBoolean);
        // The recorder cannot verify their own payout, so it is not offered to them.
        await data.Catalog.Base.AddGrantAsync(data.Payout.Actor, 991000 + data.Payout.Actor.UserId, CatalogAuthoringTestData.Shop, [Permissions.DisbursementVerify, Permissions.CaseRead, Permissions.InvoiceRead, Permissions.PaymentReviewRead]);
        Assert.Empty((await data.Service.ListSettlementPayoutsAsync(data.Payout.Actor, caseId, null)).Items);
        // Another owner's verifier gets no record of this case, and a stale factor is refused like every other settlement read.
        var stranger = await data.Catalog.ActorAsync(99902, CatalogAuthoringTestData.OtherOwner, Permissions.DisbursementVerify, Permissions.CaseRead, Permissions.InvoiceRead, Permissions.PaymentReviewRead);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.ListSettlementPayoutsAsync(stranger, caseId, null));
        var stale = await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.ListSettlementPayoutsAsync(data.Verifier with { AuthenticatedAt = data.Clock.UtcNow.AddMinutes(-6) }, caseId, null));
        Assert.Equal("step_up_required", stale.Code);
    }
}
