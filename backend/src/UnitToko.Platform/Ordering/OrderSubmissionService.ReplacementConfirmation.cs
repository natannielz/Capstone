using MongoDB.Bson;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Authorization;

namespace UnitToko.Platform.Ordering;

public sealed partial class OrderSubmissionService
{
    // Temporary stub: the buyer confirmation worker's file replaces this one at merge.
    public Task<BsonDocument> ConfirmReplacementAsync(ActorContext actor, long returnId, string recordHash, AuthorizationCommandMetadata metadata, CancellationToken ct = default) =>
        throw new NotImplementedException();
}
