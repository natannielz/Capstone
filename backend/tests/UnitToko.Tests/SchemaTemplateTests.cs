using System.Diagnostics;
using MongoDB.Bson;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Persistence;
using Xunit.Abstractions;

namespace UnitToko.Tests;

[Collection("Mongo")]
public sealed class SchemaTemplateTests(MongoFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Copied_test_database_equals_a_fully_migrated_one()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 9, 28, 0, 0, 0, TimeSpan.Zero));
        var names = new[] { "migrated", "first", "copied" }.Select(name => $"{fixture.DatabaseName}_{name}").ToArray();
        try
        {
            var databases = names.Select(name => fixture.Client.GetDatabase(name)).ToArray();
            var watch = Stopwatch.StartNew();
            await new CollectionMigrations(databases[0], clock).ApplyAsync();
            output.WriteLine($"migrated in {watch.ElapsedMilliseconds} ms");
            await SchemaTemplate.ApplyCurrentAsync(databases[1], clock);
            watch.Restart();
            await SchemaTemplate.ApplyCurrentAsync(databases[2], clock);
            output.WriteLine($"copied in {watch.ElapsedMilliseconds} ms");

            Assert.True(await new CollectionMigrations(databases[2], clock).IsCurrentAsync());
            Assert.Equal(Describe(await SchemaTemplate.CaptureAsync(databases[0])), Describe(await SchemaTemplate.CaptureAsync(databases[2])));
        }
        finally { foreach (var name in names) await fixture.Client.DropDatabaseAsync(name); }
    }

    private static string[] Describe(SchemaTemplate schema) => schema.Tables.SelectMany(table =>
        new[] { $"{table.Name} {table.Options.ToJson()}" }
            .Concat(table.Indexes.OrderBy(index => index["name"].AsString, StringComparer.Ordinal).Select(index => $"{table.Name} index {index.ToJson()}"))
            .Concat(table.Documents.Select(document => $"{table.Name} document {document.ToJson()}"))).ToArray();
}
