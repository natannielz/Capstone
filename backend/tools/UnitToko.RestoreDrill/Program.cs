using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Integrity;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Operations;

// Q09 restore tooling. "capture" and "verify" work against any environment (run capture before the backup, verify after
// the restore). "drill" is the timed end-to-end rehearsal on a synthetic database in a throwaway local mongod.
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
try
{
    var command = args.FirstOrDefault();
    var options = Options(args.Skip(1).ToArray());
    return command switch
    {
        "capture" => await CaptureAsync(options),
        "verify" => await VerifyAsync(options),
        "drill" => await DrillAsync(options),
        _ => Usage(),
    };
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or MongoException or TimeoutException)
{
    Console.Error.WriteLine("restore drill: " + exception.Message);
    return 2;
}

int Usage()
{
    Console.Error.WriteLine("""
        usage:
          capture --mongo-uri <uri> --database <name> [--evidence-root <dir>] --key-directories <dir>;<dir> --out <manifest.json>
          verify  --mongo-uri <uri> --database <name> [--evidence-root <dir>] --key-directories <dir>;<dir> --manifest <manifest.json>
          drill   --mongod <mongod.exe> --work <empty dir> [--port 27091] [--documents 20000] [--evidence-objects 200] [--api <UnitToko.Api.dll>]
        """);
    return 2;
}

async Task<int> CaptureAsync(Dictionary<string, string> options)
{
    var manifest = await RestoreVerification.CaptureAsync(Database(options), Optional(options, "evidence-root"), DateTimeOffset.UtcNow, default, KeyDirectories(options));
    var absent = manifest.KeyDirectories!.Where(directory => !directory.Present).Select(directory => directory.Name).ToArray();
    if (absent.Length > 0) throw new ArgumentException("Key directory not found: " + string.Join(", ", absent) + "; the backup set would not be readable.");
    await File.WriteAllTextAsync(Required(options, "out"), JsonSerializer.Serialize(manifest, json));
    Console.WriteLine($"captured {manifest.Collections.Count} collections, {manifest.Evidence.Count} evidence objects, " +
        $"{manifest.KeyDirectories!.Count} key directories ({manifest.KeyDirectories.Sum(directory => directory.Files.Count)} files), schema {manifest.SchemaVersion}");
    return 0;
}

async Task<int> VerifyAsync(Dictionary<string, string> options)
{
    var expected = JsonSerializer.Deserialize<RestoreManifest>(await File.ReadAllTextAsync(Required(options, "manifest")), json)
        ?? throw new InvalidOperationException("The manifest is empty.");
    var actual = await RestoreVerification.CaptureAsync(Database(options), Optional(options, "evidence-root"), DateTimeOffset.UtcNow, default, KeyDirectories(options));
    return Report(RestoreVerification.Compare(expected, actual));
}

int Report(IReadOnlyList<string> findings)
{
    foreach (var finding in findings) Console.WriteLine("FAIL " + finding);
    Console.WriteLine(findings.Count == 0 ? "restore verified: every collection, evidence object and key file matches" : $"restore rejected: {findings.Count} difference(s)");
    return findings.Count == 0 ? 0 : 1;
}

async Task<int> DrillAsync(Dictionary<string, string> options)
{
    var mongod = Path.GetFullPath(Required(options, "mongod"));
    if (!File.Exists(mongod)) throw new ArgumentException("Supply the existing mongod executable; the drill never downloads software.");
    var api = Optional(options, "api") is { } apiPath ? Path.GetFullPath(apiPath) : null;
    if (api is not null && !File.Exists(api)) throw new ArgumentException("Supply the built UnitToko.Api.dll for --api.");
    if (api is not null && Path.GetFileNameWithoutExtension(Environment.ProcessPath) != "dotnet") throw new ArgumentException("Run the drill as dotnet <tool.dll> to start the app.");
    var work = Path.GetFullPath(Required(options, "work"));
    if (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any()) throw new ArgumentException("The work directory must be new or empty.");
    var port = int.Parse(Optional(options, "port") ?? "27091", System.Globalization.CultureInfo.InvariantCulture);
    var documents = int.Parse(Optional(options, "documents") ?? "20000", System.Globalization.CultureInfo.InvariantCulture);
    var objects = int.Parse(Optional(options, "evidence-objects") ?? "200", System.Globalization.CultureInfo.InvariantCulture);
    if (port is < 1024 or > 65534 || port == 27028) throw new ArgumentException("Use a free local port other than the development database's 27028.");
    if (documents is < 1 or > 1_000_000 || objects is < 1 or > 10_000) throw new ArgumentException("Synthetic volume is out of range.");
    EnsurePortFree(port);
    if (api is not null) EnsurePortFree(port + 1);
    const string databaseName = "unittoko_restore_drill", replicaSet = "restoredrill", application = "UnitToko.RestoreDrill.Synthetic";
    string source = Path.Combine(work, "source"), backup = Path.Combine(work, "backup"), restore = Path.Combine(work, "restore");
    // The restore set, backed up and restored together: database files, evidence store and every key directory the app
    // needs (Identity:Keys:Directory holds the Data Protection key ring and the provenance seal ring; the certificate
    // folder holds the PKCS#12 file that decrypts them). The certificate password stays in memory, like a managed secret.
    static string[] KeySet(string root) => [Path.Combine(root, "keys"), Path.Combine(root, "certificates")];
    var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    X509Certificate2 Certificate(string root) =>
        X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "certificates", "identity.pfx"), password, X509KeyStorageFlags.EphemeralKeySet);
    var timings = new Dictionary<string, long>();
    var clock = Stopwatch.StartNew();
    long Lap(string name) { var elapsed = clock.ElapsedMilliseconds; timings[name] = elapsed; clock.Restart(); return elapsed; }

    // 1. Source: synthetic identity keys, then a throwaway replica set holding the full current schema, synthetic rows,
    // evidence objects and one record protected and sealed with those keys.
    foreach (var folder in new[] { "db", "evidence", "keys", "certificates" }) Directory.CreateDirectory(Path.Combine(source, folder));
    using (var rsa = RSA.Create(2048))
    using (var created = new CertificateRequest("CN=UnitToko restore drill (synthetic)", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
               .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1)))
        await File.WriteAllBytesAsync(Path.Combine(source, "certificates", "identity.pfx"), created.Export(X509ContentType.Pfx, password));
    var sessionValue = "drill-session-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    string protectedValue; BsonDocument seal;
    using (var certificate = Certificate(source))
    {
        var protector = SessionPayloadProtector.CreatePersistent(Path.Combine(source, "keys"), application, certificate);
        SealKeyRing.Provision(protector.Provider, Path.Combine(source, "keys"));
        protectedValue = protector.Protect(RestoreVerification.ProbePurpose, sessionValue);
        seal = ProvenanceSeal.Create(SealKeyRing.Load(protector.Provider, Path.Combine(source, "keys")), "restoreDrill", 1, "synthetic", new BsonArray(), new BsonArray(), DateTimeOffset.UtcNow);
    }
    Lap("keySetupMs");
    RestoreManifest expected;
    using (var node = await LocalNode.StartAsync(mongod, Path.Combine(source, "db"), Path.Combine(work, "source-mongod.log"), port, replicaSet, initiate: true))
    {
        var database = node.Client.GetDatabase(databaseName);
        await new CollectionMigrations(database, new SystemClock()).ApplyAsync();
        Lap("schemaMigrationMs");
        await SeedAsync(database, Path.Combine(source, "evidence"), documents, objects);
        await database.GetCollection<BsonDocument>("restoreDrillProtected").InsertOneAsync(
            new BsonDocument { { "_id", 1L }, { "protectedPayload", protectedValue }, { "seal", seal } });
        Lap("syntheticSeedMs");
        expected = await RestoreVerification.CaptureAsync(database, Path.Combine(source, "evidence"), DateTimeOffset.UtcNow, default, KeySet(source));
        await File.WriteAllTextAsync(Path.Combine(work, "manifest.json"), JsonSerializer.Serialize(expected, json));
        Lap("captureMs");
        await node.StopAsync();
    }
    // 2. Backup: a clean shutdown, then one copy of the whole set (data files, evidence root, key directories).
    clock.Restart();
    var bytes = CopyTree(source, backup);
    Lap("backupMs");
    // 3. Restore into a fresh location and start a node on it.
    CopyTree(backup, restore);
    Lap("restoreCopyMs");
    IReadOnlyList<string> findings, readBack, control, keyControl, readBackControl;
    ApiRun? app = null, appControl = null;
    using (var node = await LocalNode.StartAsync(mongod, Path.Combine(restore, "db"), Path.Combine(work, "restore-mongod.log"), port, replicaSet, initiate: false))
    {
        Lap("restoreStartupMs");
        var database = node.Client.GetDatabase(databaseName);
        Task<RestoreManifest> Capture() => RestoreVerification.CaptureAsync(database, Path.Combine(restore, "evidence"), DateTimeOffset.UtcNow, default, KeySet(restore));
        IReadOnlyList<string> ReadProtected()
        {
            var row = database.GetCollection<BsonDocument>("restoreDrillProtected").Find(new BsonDocument("_id", 1L)).Single();
            using var certificate = Certificate(restore);
            return RestoreVerification.ReadBack(Path.Combine(restore, "keys"), application, certificate, row["protectedPayload"].AsString, sessionValue, row["seal"].AsBsonDocument);
        }
        findings = RestoreVerification.Compare(expected, await Capture());
        Lap("verifyMs");
        readBack = ReadProtected();
        Lap("readBackMs");
        // The real app on the restored set: it must load the restored keys and seal ring, and report ready on the restored data.
        if (api is not null) { app = await RunApiAsync(api, restore, password, port, Path.Combine(work, "api-restored.log")); Lap("appReadyMs"); }
        // Negative control 1: remove one evidence object from the restored copy; verification must now refuse it.
        var victim = Directory.EnumerateFiles(Path.Combine(restore, "evidence"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
        File.Delete(victim);
        control = RestoreVerification.Compare(expected, await Capture()).Where(finding => finding.Contains("evidence object", StringComparison.Ordinal)).ToArray();
        // Negative control 2: the key directory is left out of the restored set; verification, read-back and app start must all refuse.
        Directory.Move(Path.Combine(restore, "keys"), Path.Combine(restore, "keys-withheld"));
        keyControl = RestoreVerification.Compare(expected, await Capture()).Where(finding => finding.StartsWith("key ", StringComparison.Ordinal)).ToArray();
        readBackControl = ReadProtected();
        if (api is not null) appControl = await RunApiAsync(api, restore, password, port, Path.Combine(work, "api-without-keys.log"));
        await node.StopAsync();
    }
    var passed = findings.Count == 0 && readBack.Count == 0 && (api is null || app!.Ready)
        && control.Count == 1 && control[0].StartsWith("evidence object missing: ", StringComparison.Ordinal)
        && keyControl.Count == 1 && keyControl[0].StartsWith("key directory missing: keys ", StringComparison.Ordinal)
        && readBackControl.SequenceEqual(["protected identity keys cannot be loaded from the restored key directory"])
        && (api is null || appControl!.RefusedKeys);
    var report = new {
        result = passed ? "passed" : "failed", ranAt = DateTimeOffset.UtcNow, mongod = Path.GetFileName(mongod), schemaVersion = expected.SchemaVersion,
        collections = expected.Collections.Count, syntheticDocuments = documents, evidenceObjects = expected.Evidence.Count,
        keyDirectories = expected.KeyDirectories!.Select(directory => $"{directory.Name} ({directory.Files.Count} files)"), backupBytes = bytes,
        timingsMs = timings, backupMs = timings["backupMs"],
        recoveryMs = timings["restoreCopyMs"] + timings["restoreStartupMs"] + timings["verifyMs"] + timings["readBackMs"] + timings.GetValueOrDefault("appReadyMs"),
        findings, readBack,
        app = app is null ? "not run (no --api)" : app.Ready ? "started on the restored set and /health/ready answered 200" : $"did not become ready (exit {app.ExitCode})",
        negativeControls = new {
            evidence = control, keyDirectory = keyControl, keyReadBack = readBackControl,
            app = appControl is null ? "not run" : appControl.RefusedKeys ? "refused to start: protected identity key material is missing" : $"did not refuse as expected (ready {appControl.Ready}, exit {appControl.ExitCode})",
        },
    };
    await File.WriteAllTextAsync(Path.Combine(work, "drill-report.json"), JsonSerializer.Serialize(report, json));
    Console.WriteLine(JsonSerializer.Serialize(report, json));
    // Only what this drill created: the synthetic set and its throwaway keys. The report, manifest and logs stay.
    foreach (var folder in new[] { source, backup, restore }) Directory.Delete(folder, recursive: true);
    return passed ? 0 : 1;
}

// Starts the built API on the restored set as an operator would (environment configuration, Production), waits for
// /health/ready, then stops it. Inherited database, key, storage and host settings are removed so it can only reach the drill node.
// The sign-in settings are the synthetic values of IdentityRuntimeTests; startup never contacts the provider.
static async Task<ApiRun> RunApiAsync(string api, string restore, string password, int mongoPort, string logPath)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(api)!,
        RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(api);
    foreach (var name in start.Environment.Keys.Where(name => new[] { "Mongo__", "Identity__", "Evidence__", "Integrity__", "Release__", "Kestrel__", "ASPNETCORE_", "DOTNET_ENVIRONMENT", "ConnectionStrings__" }
                 .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray()) start.Environment.Remove(name);
    var apiPort = mongoPort + 1;
    foreach (var (name, value) in new Dictionary<string, string> {
                 ["ASPNETCORE_ENVIRONMENT"] = "Production", ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{apiPort}", ["Logging__LogLevel__Default"] = "Warning",
                 ["Mongo__Uri"] = $"mongodb://127.0.0.1:{mongoPort}/?replicaSet=restoredrill", ["Mongo__Database"] = "unittoko_restore_drill",
                 ["Release__Profile"] = "release1", ["Integrity__SealsRequired"] = "true", ["Identity__TrustedProxies__0"] = "127.0.0.1",
                 ["Identity__Auth0__Enabled"] = "true", ["Identity__Auth0__Issuer"] = "https://login.unit-toko.co.id/",
                 ["Identity__Auth0__PublicOrigin"] = "https://portal.unit-toko.co.id", ["Identity__Auth0__ClientId"] = "restore-drill",
                 ["Identity__Auth0__ClientSecret"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)), ["Identity__Auth0__ConnectionId"] = "con_restore_drill",
                 ["Identity__Auth0__ConnectionName"] = "restore-drill", ["Identity__Auth0__ClaimsNamespace"] = "https://portal.unit-toko.co.id/claims/",
                 ["Identity__Keys__Directory"] = Path.Combine(restore, "keys"), ["Identity__Keys__ApplicationName"] = "UnitToko.RestoreDrill.Synthetic",
                 ["Identity__Keys__CertificatePath"] = Path.Combine(restore, "certificates", "identity.pfx"), ["Identity__Keys__CertificatePassword"] = password,
             }) start.Environment[name] = value;
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the API.");
    var log = new System.Text.StringBuilder();
    process.OutputDataReceived += (_, line) => { if (line.Data is not null) lock (log) log.AppendLine(line.Data); };
    process.ErrorDataReceived += (_, line) => { if (line.Data is not null) lock (log) log.AppendLine(line.Data); };
    process.BeginOutputReadLine(); process.BeginErrorReadLine();
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    var waited = Stopwatch.StartNew(); var ready = false;
    while (!ready && !process.HasExited && waited.Elapsed < TimeSpan.FromSeconds(120))
    {
        try { ready = (await http.GetAsync($"http://127.0.0.1:{apiPort}/health/ready")).IsSuccessStatusCode; }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException) { }
        if (!ready) await Task.Delay(500);
    }
    if (!process.HasExited) process.Kill(entireProcessTree: true);
    await process.WaitForExitAsync();
    string text; lock (log) text = log.ToString();
    await File.WriteAllTextAsync(logPath, text);
    return new(ready, ready ? null : process.ExitCode, !ready && text.Contains("Persistent protected identity key material is missing or invalid.", StringComparison.Ordinal));
}

static async Task SeedAsync(IMongoDatabase database, string evidenceRoot, int documents, int objects)
{
    // Synthetic only: random bytes and generated numbers, never real names, amounts or files.
    var rows = database.GetCollection<BsonDocument>("restoreDrillSynthetic");
    for (var start = 0; start < documents; start += 1000)
        await rows.InsertManyAsync(Enumerable.Range(start, Math.Min(1000, documents - start)).Select(index => new BsonDocument {
            { "_id", (long)index + 1 }, { "reference", "DRILL-" + (index + 1).ToString("D7", System.Globalization.CultureInfo.InvariantCulture) },
            { "quantity", index % 97 }, { "amount", new BsonDecimal128(index * 1.25m) }, { "payload", new BsonBinaryData(RandomNumberGenerator.GetBytes(768)) },
        }));
    for (var index = 0; index < objects; index++)
    {
        var folder = Path.Combine(evidenceRoot, "objects", (index % 16).ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"drill-{index:D5}.bin"), RandomNumberGenerator.GetBytes(16_384 + index * 397 % 81_920));
    }
}

static long CopyTree(string from, string to)
{
    long bytes = 0;
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(to, Path.GetRelativePath(from, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, overwrite: false); bytes += new FileInfo(file).Length;
    }
    return bytes;
}

static void EnsurePortFree(int port)
{
    try { var listener = new TcpListener(IPAddress.Loopback, port); listener.Start(); listener.Stop(); }
    catch (SocketException) { throw new InvalidOperationException($"Port {port} is in use; choose another with --port."); }
}

IMongoDatabase Database(Dictionary<string, string> options)
{
    var name = Required(options, "database");
    if (name is "admin" or "local" or "config") throw new ArgumentException("Verify an application database, not a system database.");
    return new MongoClient(Required(options, "mongo-uri")).GetDatabase(name);
}

// Every directory holding key material the app needs: Identity:Keys:Directory and the folders of the identity certificates.
static string[] KeyDirectories(Dictionary<string, string> options) =>
    Required(options, "key-directories").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } directories
        ? directories : throw new ArgumentException("--key-directories needs at least one directory.");
static string Required(Dictionary<string, string> options, string name) =>
    options.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new ArgumentException("--" + name + " is required.");
static string? Optional(Dictionary<string, string> options, string name) => options.GetValueOrDefault(name);
static Dictionary<string, string> Options(string[] values)
{
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < values.Length; index += 2)
    {
        if (!values[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= values.Length) throw new ArgumentException("Options are --name value pairs.");
        options[values[index][2..]] = values[index + 1];
    }
    return options;
}

sealed record ApiRun(bool Ready, int? ExitCode, bool RefusedKeys);

/// <summary>A throwaway single-node replica set on 127.0.0.1, stopped cleanly so its data files can be copied.</summary>
sealed class LocalNode : IDisposable
{
    private readonly Process process;
    public MongoClient Client { get; }
    private LocalNode(Process process, MongoClient client) { this.process = process; Client = client; }

    public static async Task<LocalNode> StartAsync(string mongod, string dbPath, string logPath, int port, string replicaSet, bool initiate)
    {
        var start = new ProcessStartInfo(mongod) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--bind_ip", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--replSet", replicaSet,
                     "--dbpath", dbPath, "--logpath", logPath, "--logappend", "--wiredTigerCacheSizeGB", "0.25" }) start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start mongod.");
        try
        {
            var direct = new MongoClient($"mongodb://127.0.0.1:{port}/?directConnection=true&serverSelectionTimeoutMS=1000");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                if (process.HasExited) throw new InvalidOperationException("mongod stopped during startup; see " + logPath);
                try { await direct.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: deadline.Token); break; }
                catch (TimeoutException) { await Task.Delay(250, deadline.Token); }
            }
            if (initiate)
                await direct.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("replSetInitiate", new BsonDocument { { "_id", replicaSet },
                    { "members", new BsonArray { new BsonDocument { { "_id", 0 }, { "host", "127.0.0.1:" + port } } } } }), cancellationToken: deadline.Token);
            var client = new MongoClient($"mongodb://127.0.0.1:{port}/?replicaSet={replicaSet}&serverSelectionTimeoutMS=2000");
            while (true)
            {
                try
                {
                    var hello = await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: deadline.Token);
                    if (hello.GetValue("isWritablePrimary", false).ToBoolean()) return new LocalNode(process, client);
                }
                catch (TimeoutException) { }
                await Task.Delay(250, deadline.Token);
            }
        }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); process.Dispose(); throw; }
    }

    public async Task StopAsync()
    {
        try { await Client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument { { "shutdown", 1 }, { "timeoutSecs", 10 } }); }
        catch (Exception exception) when (exception is MongoException or IOException) { } // the node closes the connection as it stops
        if (!process.WaitForExit(TimeSpan.FromSeconds(60))) throw new InvalidOperationException("mongod did not stop cleanly; its files are not a valid backup.");
        if (process.ExitCode != 0) throw new InvalidOperationException("mongod stopped with exit code " + process.ExitCode + "; its files are not a valid backup.");
    }

    public void Dispose()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        process.Dispose();
    }
}
