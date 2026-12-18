using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Ordering;

namespace UnitToko.Platform.Mongo.Migrations;

/// <summary>Creates empty storage for after-sales replacement decisions and lets the order stock-source transition collection accept
/// the replacement kind. Existing rows, reservations, movements and transitions are read, never rewritten.</summary>
internal sealed class OrderReplacementMigration(IMongoDatabase database) : IMigrationStep
{
    public int Version => 125;
    public async Task ApplyAsync(MigrationLease lease, CancellationToken ct)
    {
        static InvalidOperationException Invalid() => new("Order replacement migration needs complete predecessor history and empty compatible storage");
        var history = await database.GetCollection<BsonDocument>("schemaMigrations").WithReadConcern(ReadConcern.Majority)
            .Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).Limit(Version + 1).ToListAsync(ct);
        if (!MigrationHistory.IsValid(history, Version) || history.Count != Version || history.Take(Version - 1).Any(row => row["state"] != "applied") ||
            history[^1]["state"] != "applying") throw Invalid();
        await lease.RenewAsync(ct);
        var sourceName = OrderStockSourceRecords.Transitions;
        // Every retained transition must still satisfy the version-114 contract; only the kind enum widens.
        var source = await OrderLineageMigrationCapture.ReadAsync(database, sourceName, OrderSubstitutionSchemas.StockSourceValidator(sourceName),
            OrderReplacementSchemas.StockSourceValidator(sourceName), ct);
        var name = OrderReplacementSchemas.Collection;
        var rows = database.GetCollection<BsonDocument>(name).WithReadConcern(ReadConcern.Majority);
        var definition = await AccountContactStorage.DefinitionAsync(database, name, ct);
        var indexes = definition is null ? [] : (await (await rows.Indexes.ListAsync(ct)).ToListAsync(ct)).ToArray();
        if (definition is not null && (!AccountContactStorage.SafeDefinition(definition, OrderReplacementSchemas.Validator()) ||
            !AccountContactStorage.SafeIndexes(indexes, OrderReplacementSchemas.Keys))) throw Invalid();
        if (await rows.Find(new BsonDocument()).Limit(1).AnyAsync(ct) ||
            await database.GetCollection<BsonDocument>("movements").WithReadConcern(ReadConcern.Majority)
                .Find(new BsonDocument("source.namespace", "ordering.replacement")).Limit(1).AnyAsync(ct)) throw Invalid();
        await lease.RenewAsync(ct);
        if (definition is null) await database.RunCommandAsync<BsonDocument>(new BsonDocument { { "create", name },
            { "validator", OrderReplacementSchemas.Validator() }, { "validationLevel", "strict" }, { "validationAction", "error" },
            { "writeConcern", WriteConcern.WMajority.ToBsonDocument() } }, cancellationToken: ct);
        foreach (var key in OrderReplacementSchemas.Keys.Where(key => !indexes.Any(index => AccountContactStorage.Matches(index, key))))
            await rows.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(key.Key, new CreateIndexOptions { Name = key.Name, Unique = key.Unique }), cancellationToken: ct);
        await source.ApplyAsync(database, lease, ct);
        await OrderReplacementSchemas.RequireStorageAsync(database, ct);
        await OrderStockSourceStorage.RequireAsync(database, ct);
    }
}
