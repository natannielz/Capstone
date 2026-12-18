using MongoDB.Bson;
using UnitToko.Modules.Identity.Contracts;
using DomainQuery = UnitToko.Modules.Organizations.HistoricalReadQuery;

namespace UnitToko.Platform.Authorization;

internal static class HistoricalReadBson
{
    internal static BsonDocument Event(long id, ActorContext actor, HistoricalReadSource source, DomainQuery query,
        string operation, string correlationId, BsonDocument selection, long count, DateTimeOffset now) => new()
    {
        { "_id", id }, { "schemaVersion", 1 }, { "actorId", actor.UserId }, { "actorGrantVersion", actor.GrantVersion },
        { "source", source.Key }, { "permission", query.Request.Permission }, { "purpose", query.Request.Purpose },
        { "operation", operation }, { "targetScope", AuthorizationBson.Scope(query.Request.TargetScope) },
        { "grantIds", new BsonArray(query.Clauses.Select(clause => clause.Grant.Id).Distinct().Order().Select(value => new BsonInt64(value))) },
        { "membershipIds", new BsonArray(query.Clauses.Select(clause => clause.Membership.Id).Distinct().Order().Select(value => new BsonInt64(value))) },
        { "selection", selection }, { "resultCount", count }, { "correlationId", correlationId }, { "createdAt", now.UtcDateTime }
    };

    /// <summary>A profile's display text, or null when the profile is missing or the stored text is not safe to show.</summary>
    internal static string? Label(BsonDocument? profile, string field) => profile is not null && profile.TryGetValue(field, out var value) &&
        value.IsString && value.AsString.Length is > 0 and <= 256 && !value.AsString.Any(char.IsControl) ? value.AsString : null;

    internal static HistoricalMetadata Metadata(BsonDocument row) => new(row["_id"].AsInt64,
        row.TryGetValue("publicId", out var publicId) ? publicId.AsString : null,
        row.TryGetValue("displayName", out var displayName) ? displayName.AsString : null);
}
