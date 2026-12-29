using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform.Identity;

namespace UnitToko.Platform.Mongo.Migrations;

/// <summary>J09: creates empty bank statement decision storage only. Imports staged before this version are not changed: they read as
/// awaiting a decision and cannot be the source of a new bank receipt or match until a second person approves them. Receipts and matches
/// already recorded from them stay as they are; no approval is invented for old rows.</summary>
internal sealed class BankStatementDecisionMigration(IMongoDatabase database) : IMigrationStep
{
    public int Version => 124;
    public async Task ApplyAsync(MigrationLease lease, CancellationToken ct)
    {
        static InvalidOperationException Invalid() => new("Bank statement decision migration needs complete predecessor history and empty compatible storage");
        var history = await database.GetCollection<BsonDocument>("schemaMigrations").WithReadConcern(ReadConcern.Majority)
            .Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).Limit(Version + 1).ToListAsync(ct);
        if (!MigrationHistory.IsValid(history, Version) || history.Count != Version || history.Take(Version - 1).Any(row => row["state"] != "applied") ||
            history[^1]["state"] != "applying") throw Invalid();
        await lease.RenewAsync(ct);
        var name = BankStatementDecisionSchemas.Collection;
        var rows = database.GetCollection<BsonDocument>(name).WithReadConcern(ReadConcern.Majority);
        var definition = await AccountContactStorage.DefinitionAsync(database, name, ct);
        var indexes = definition is null ? [] : (await (await rows.Indexes.ListAsync(ct)).ToListAsync(ct)).ToArray();
        if (definition is not null && (!AccountContactStorage.SafeDefinition(definition, BankStatementDecisionSchemas.Validator()) ||
            !AccountContactStorage.SafeIndexes(indexes, BankStatementDecisionSchemas.Keys))) throw Invalid();
        if (await rows.Find(new BsonDocument()).Limit(1).AnyAsync(ct)) throw Invalid();
        // A decision effect without its storage would be an orphan; refuse rather than adopt it.
        var operations = new BsonDocument("$in", new BsonArray { BankStatementDecisionSchemas.Approve, BankStatementDecisionSchemas.Reject });
        foreach (var (collection, field) in new[] { ("auditEvents", "kind"), ("idempotencyRecords", "operation"), ("outboxEvents", "kind") })
            if (await database.GetCollection<BsonDocument>(collection).WithReadConcern(ReadConcern.Majority).Find(new BsonDocument(field, operations)).Limit(1).AnyAsync(ct)) throw Invalid();
        await lease.RenewAsync(ct);
        if (definition is null) await database.RunCommandAsync<BsonDocument>(new BsonDocument { { "create", name },
            { "validator", BankStatementDecisionSchemas.Validator() }, { "validationLevel", "strict" }, { "validationAction", "error" },
            { "writeConcern", WriteConcern.WMajority.ToBsonDocument() } }, cancellationToken: ct);
        foreach (var key in BankStatementDecisionSchemas.Keys.Where(key => !indexes.Any(index => AccountContactStorage.Matches(index, key))))
            await rows.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(key.Key, new CreateIndexOptions { Name = key.Name, Unique = key.Unique }), cancellationToken: ct);
        await BankStatementDecisionSchemas.RequireStorageAsync(database, ct);
    }
}
