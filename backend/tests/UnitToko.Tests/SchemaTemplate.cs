using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform;
using UnitToko.Platform.Mongo;

namespace UnitToko.Tests;

/// <summary>
/// Runs the full migration chain once per test process and copies its result into each new test database.
/// Migration tests keep calling <see cref="CollectionMigrations"/> themselves.
/// </summary>
internal sealed record SchemaTemplate(IReadOnlyList<SchemaTemplate.Table> Tables)
{
    internal sealed record Table(string Name, BsonDocument Options, BsonArray Indexes, IReadOnlyList<BsonDocument> Documents);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static SchemaTemplate? current;
    private static DateTimeOffset migratedAt;

    /// <summary>Same result as ApplyAsync on an empty database at <paramref name="clock"/>'s time.</summary>
    public static async Task ApplyCurrentAsync(IMongoDatabase database, IClock clock)
    {
        SchemaTemplate template;
        await Gate.WaitAsync();
        try
        {
            // Migration records store the clock's time, so a copy is valid only for the same start time.
            if (current is null || migratedAt != clock.UtcNow)
            {
                await new CollectionMigrations(database, clock).ApplyAsync();
                current = await CaptureAsync(database);
                migratedAt = clock.UtcNow;
                return;
            }
            template = current;
        }
        finally { Gate.Release(); }
        await template.CopyToAsync(database);
    }

    public static async Task<SchemaTemplate> CaptureAsync(IMongoDatabase database)
    {
        var tables = new List<Table>();
        foreach (var info in (await (await database.ListCollectionsAsync()).ToListAsync()).OrderBy(info => info["name"].AsString, StringComparer.Ordinal))
        {
            if (info["type"] != "collection") throw new NotSupportedException($"Cannot copy {info["type"]} {info["name"]}.");
            var collection = database.GetCollection<BsonDocument>(info["name"].AsString);
            tables.Add(new(info["name"].AsString, info["options"].AsBsonDocument,
                new((await (await collection.Indexes.ListAsync()).ToListAsync()).Where(index => index["name"] != "_id_")),
                await collection.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync()));
        }
        return new(tables);
    }

    private Task CopyToAsync(IMongoDatabase database) =>
        Parallel.ForEachAsync(Tables, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (table, _) =>
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("create", table.Name).AddRange(table.Options));
            if (table.Indexes.Count > 0)
                await database.RunCommandAsync<BsonDocument>(new BsonDocument { { "createIndexes", table.Name }, { "indexes", table.Indexes } });
            if (table.Documents.Count > 0)
                await database.GetCollection<BsonDocument>(table.Name).InsertManyAsync(table.Documents);
        });
}
