// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Xunit;
using static Aspire.Hosting.DocumentDB.Tests.DocumentDBEndToEndSupport;
using AppHost = Aspire.Hosting.DocumentDB.FeatureMatrixEndToEndApp.Program;

namespace Aspire.Hosting.DocumentDB.Tests;

/// <summary>
/// Container-backed coverage for the parts of the public API that only had model-level tests:
/// data persistence, credential parameters, multi-database topologies, every PostgreSQL backend
/// variant, the observable container-configuration knobs, and the negative TLS and image-floor
/// paths.
/// </summary>
/// <remarks>
/// Model-level tests prove the resource graph is shaped correctly. These prove the container
/// actually honours it — which is a different claim, and the one that breaks when an image
/// changes underneath the package.
/// </remarks>
// Sharded per method: as one shard this class would outlast every other shard.
[Trait("Category", "Integration")]
[Collection(DocumentDBFeatureMatrixAppHostCollection.Name)]
public class DocumentDBFeatureMatrixEndToEndTests
{
    private const string ReleasedVersion = DocumentDBVersions.V1_3_0;
    private const string AuthenticationFailureMessage =
        "Authentication failed: either the user name doesn't exist, the password is invalid or the password expired.";
    private const string QuietWindowControlMarker = "[ASPIRE-TEST] quiet-window-control";
    private static readonly Regex GatewayDebugInsertRegex = new(
        @"DEBUG[^\r\n]*documentdb_api\.insert",
        RegexOptions.CultureInvariant);
    private static readonly Regex GatewaySeverityLineRegex = new(
        @"(?m)^(?:\[GATEWAY(?:-FILE)?\]\s+)?\d{4}-\d{2}-\d{2}T[^\r\n]*\s(?:INFO|WARN|ERROR|DEBUG)\s",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The container path <see cref="DocumentDBBuilderExtensions.WithDataBindMount"/> mounts the
    /// host directory at, and the value it puts in <c>DATA_PATH</c>. PostgreSQL names it when it
    /// rejects the directory's owner.
    /// </summary>
    private const string MountedDataPath = "/data";

    // ------------------------------------------------------------------
    // Credentials, multiple databases, database naming
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Shard", "3")]
    public async Task CustomCredentialParametersAuthenticateAndBothDatabasesWork()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.CustomCredentialsMultiDbScenario));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        // Model-level facts that the container run then has to honour.
        Assert.Equal("docdbuser", server.UserNameParameter?.Name);
        Assert.Equal("docdbpass", server.PasswordParameter?.Name);
        Assert.Equal(2, server.Databases.Count);

        var primary = server.Databases.Single(d => d.Name == "primary");
        var orders = server.Databases.Single(d => d.Name == "orders");
        Assert.Equal("primary", primary.DatabaseName);
        Assert.Equal("orders_db", orders.DatabaseName);   // resource name != database name
        Assert.Same(server, orders.Parent);

        await app.StartAsync(cts.Token);

        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var primaryConnectionString = await app.GetConnectionStringAsync("primary", cts.Token);
        var ordersConnectionString = await app.GetConnectionStringAsync("orders", cts.Token);

        // The custom credentials must be the ones in the connection string AND the ones the
        // container provisioned - a mismatch shows up as an auth failure below.
        Assert.Contains($"{AppHost.CustomUserName}:{AppHost.CustomPassword}@", primaryConnectionString!, StringComparison.Ordinal);
        Assert.Contains("/orders_db", ordersConnectionString!, StringComparison.Ordinal);

        await AssertRoundTripAsync(primaryConnectionString!, "primary", "widgets", "primary-widget", cts.Token);
        await AssertRoundTripAsync(ordersConnectionString!, "orders_db", "orders", "order-1", cts.Token);

        // The two databases must be genuinely distinct on the server.
        var database = await ConnectAsync(primaryConnectionString!, "primary", cts.Token);
        await database.GetCollection<BsonDocument>("marker").InsertOneAsync(
            new BsonDocument { ["_id"] = "only-in-primary" }, cancellationToken: cts.Token);

        var ordersDatabase = await ConnectAsync(ordersConnectionString!, "orders_db", cts.Token);
        var strayCount = await ordersDatabase.GetCollection<BsonDocument>("marker")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", "only-in-primary"), cancellationToken: cts.Token);
        Assert.Equal(0, strayCount);
    }

    // ------------------------------------------------------------------
    // Data persistence
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Shard", "3")]
    public async Task DataVolumeSurvivesTheContainerBeingReplaced()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var volumeName = $"aspire-documentdb-e2e-{Guid.NewGuid():N}";

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.DataVolumeScenario),
            (AppHost.VolumeNameEnvironmentVariable, volumeName));

        try
        {
            // First run: write a document, then tear the whole application down.
            await using (var app = await BuildAndStartAsync(cts.Token))
            {
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);

                await database.GetCollection<BsonDocument>("persisted").InsertOneAsync(
                    new BsonDocument { ["_id"] = "survivor", ["run"] = 1 },
                    cancellationToken: cts.Token);

                // The 1.3.0 image must restore the configured password on the next boot.
                // Prove the client-side change took effect before replacing the container.
                const string changedPassword = "ChangedByClient123";
                await database.Client.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                    new BsonDocument { ["updateUser"] = AppHost.CustomUserName, ["pwd"] = changedPassword },
                    cancellationToken: cts.Token);
                var changedLogin = new MongoUrlBuilder(connectionString) { Password = changedPassword };
                await PingOnceAsync(changedLogin.ToString(), "appdb", cts.Token);

                await app.StopAsync(cts.Token);
            }

            // Second run: a brand new container, same named volume.
            await using (var app = await BuildAndStartAsync(cts.Token))
            {
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);

                var survivor = await database.GetCollection<BsonDocument>("persisted")
                    .Find(Builders<BsonDocument>.Filter.Eq("_id", "survivor"))
                    .SingleOrDefaultAsync(cts.Token);

                Assert.NotNull(survivor);
                Assert.Equal(1, survivor!["run"].AsInt32);

                await app.StopAsync(cts.Token);
            }
        }
        finally
        {
            await RemoveVolumeAsync(volumeName);
        }
    }

    [Theory]
    [Trait("Shard", "3")]
    [InlineData(DocumentDBVersions.V1_2_0, DocumentDBVersions.V1_2_0, false)]
    [InlineData(DocumentDBVersions.V1_2_0, ReleasedVersion, true)]
    [InlineData(ReleasedVersion, ReleasedVersion, true)]
    public async Task DataVolumePasswordAfterChangingTheAppHostParameter(
        string firstVersion, string restartVersion, bool usesNewPassword)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var volumeName = $"aspire-documentdb-password-{Guid.NewGuid():N}";
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.DataVolumeScenario),
            (AppHost.VolumeNameEnvironmentVariable, volumeName));

        try
        {
            using (var firstImage = new EnvironmentScope((AppHost.ImageTagEnvironmentVariable, $"pg17-{firstVersion}")))
            {
                await using var first = await BuildAndStartAsync(cts.Token);
                var original = await first.GetConnectionStringAsync("appdb", cts.Token);
                Assert.Equal(AppHost.CustomPassword, new MongoUrl(original!).Password);
                var database = await ConnectAsync(original!, "appdb", cts.Token);
                await database.GetCollection<BsonDocument>("beforeRestart").InsertOneAsync(
                    new BsonDocument("_id", "marker"), cancellationToken: cts.Token);
                await first.StopAsync(cts.Token);
            }

            const string newPassword = "ChangedByAppHost456";
            using var restartImage = new EnvironmentScope((AppHost.ImageTagEnvironmentVariable, $"pg17-{restartVersion}"));
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            appHost.Configuration["Parameters:docdbpass"] = newPassword;
            await using var restarted = await appHost.BuildAsync(cts.Token);
            await restarted.StartAsync(cts.Token);

            // Both logins must target the replacement container. Its generated connection
            // string uses the new parameter even when the 1.2.0 role keeps its old password.
            var newLogin = await restarted.GetConnectionStringAsync("appdb", cts.Token);
            Assert.Equal(newPassword, new MongoUrl(newLogin!).Password);
            var oldLogin = new MongoUrlBuilder(newLogin) { Password = AppHost.CustomPassword }.ToString();
            var connected = await ConnectAsync(usesNewPassword ? newLogin! : oldLogin, "appdb", cts.Token);
            await connected.GetCollection<BsonDocument>("beforeRestart")
                .Find(new BsonDocument("_id", "marker")).SingleAsync(cts.Token);

            var failure = await Assert.ThrowsAsync<MongoAuthenticationException>(
                () => PingOnceAsync(usesNewPassword ? oldLogin : newLogin!, "appdb", cts.Token));
            Assert.Contains(usesNewPassword ? AuthenticationFailureMessage : "Invalid key",
                failure.GetBaseException().Message, StringComparison.Ordinal);
            await restarted.StopAsync(cts.Token);
        }
        finally
        {
            await RemoveVolumeAsync(volumeName);
        }
    }

    [Fact]
    [Trait("Shard", "2")]
    public async Task DataBindMountWritesToTheHostPathAndSurvivesARestartExceptOnDockerDesktop()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var bindMountPath = Path.Combine(Path.GetTempPath(), "aspire-documentdb-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bindMountPath);

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.DataBindMountScenario),
            (AppHost.BindMountPathEnvironmentVariable, bindMountPath));

        // Asked of the daemon, not of the host OS: only Docker Desktop is allowed to fail the
        // restart below, and a Linux host can be either.
        var runtime = await DocumentDBContainerRuntime.DescribeAsync();

        try
        {
            await using (var app = await BuildAndStartAsync(cts.Token))
            {
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);

                await database.GetCollection<BsonDocument>("persisted").InsertOneAsync(
                    new BsonDocument { ["_id"] = "bind-survivor" },
                    cancellationToken: cts.Token);

                await app.StopAsync(cts.Token);
            }

            // The PostgreSQL data directory must be visible on the host side of the mount. It is
            // read back through a container because initdb leaves the directory 0700 owned by the
            // container's uid, which locks this process out of the host path on Linux. Named
            // members rather than a count: a mount that received a stray file would satisfy
            // "not empty" while proving nothing about where DocumentDB put its data.
            AssertIsPostgresDataDirectory(await ListBindMountEntriesAsync(bindMountPath), bindMountPath);

            await using (var app = await BuildAndStartAsync(cts.Token))
            {
                var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
                var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
                var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
                var containerStartedAt = await GetContainerStartedAtAsync(containerId, cts.Token);
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);

                var (outcome, containerLog) = await WaitForRestartOutcomeAsync(
                    connectionString!, containerId, containerStartedAt, cts.Token);

                // Reachable is required everywhere; the refusal is tolerated only on the runtime
                // that provably cannot avoid it. Anywhere else this throws with the diagnosis and
                // the container's own log.
                DocumentDBBindMountRestart.AssertOutcomeIsAllowed(outcome, runtime, containerLog);

                if (outcome == BindMountRestartOutcome.Reachable)
                {
                    var database = await ConnectAsync(connectionString!, "appdb", cts.Token);

                    var survivor = await database.GetCollection<BsonDocument>("persisted")
                        .Find(Builders<BsonDocument>.Filter.Eq("_id", "bind-survivor"))
                        .SingleOrDefaultAsync(cts.Token);

                    Assert.NotNull(survivor);
                }
                else
                {
                    // The data is still on the host and intact; it is the handover that failed.
                    // Asserting that separates "this runtime cannot re-attach the directory" from
                    // "the restart destroyed the data", which would be a different bug entirely.
                    AssertIsPostgresDataDirectory(await ListBindMountEntriesAsync(bindMountPath), bindMountPath);
                }

                await app.StopAsync(cts.Token);
            }
        }
        finally
        {
            await TryRelaxBindMountPermissionsAsync(bindMountPath);
            TryDeleteDirectory(bindMountPath);
        }
    }

    /// <summary>
    /// The restart policy above only relaxes for Docker Desktop, so the identification must come
    /// from the daemon whenever there is one. If this ever fell back to the host OS on a machine
    /// with a working Docker, a Linux developer box running Docker Desktop would be held to the
    /// strict rule and a macOS host running a native-semantics runtime would not.
    /// </summary>
    [Fact]
    [Trait("Shard", "3")]
    public async Task TheContainerRuntimeIdentifiesItselfToTheRestartPolicy()
    {
        RequireDocker();

        var runtime = await DocumentDBContainerRuntime.DescribeAsync();

        Assert.True(
            runtime.DaemonAnswered,
            $"Docker is available, so the runtime must be identified from 'docker info' rather than " +
            $"from the host OS, but the description fell back: {runtime}.");
        Assert.False(string.IsNullOrWhiteSpace(runtime.OperatingSystem));
        Assert.Equal(DocumentDBContainerRuntime.IsDockerDesktop(runtime.OperatingSystem), runtime.IsDockerDesktop);
    }

    /// <summary>
    /// Watches a restarted DocumentDB container until it either serves the bind-mounted data
    /// directory or shows this run refusing it over its ownership.
    /// </summary>
    /// <remarks>
    /// The outcome is observed rather than predicted. Probing the runtime's <c>chown</c>
    /// visibility ahead of time and branching on the answer was tried first and is not reliable:
    /// the same probe reported the ownership change eagerly on some runs and lazily on others, so
    /// which assertions ran became a coin toss. Both signals are polled here and the first to
    /// arrive decides; the caller then holds the outcome to the standard its runtime is held to.
    /// A container that neither serves the data nor names that failure fails the test with its own
    /// log attached, instead of the three-minute Mongo connect timeout naming neither the data
    /// directory nor the ownership check that this suite used to report.
    /// </remarks>
    private static async Task<(BindMountRestartOutcome Outcome, string ContainerLog)> WaitForRestartOutcomeAsync(
        string connectionString,
        string containerId,
        DateTimeOffset containerStartedAt,
        CancellationToken cancellationToken)
    {
        // Short timeouts: this polls two signals in turn, so a slow-starting server must not
        // starve the log check.
        var database = GetDatabase(connectionString, "appdb", TimeSpan.FromSeconds(2));
        var logs = string.Empty;

        for (var attempt = 0; attempt < 60; attempt++)
        {
            logs = await GetContainerLogsAsync(containerId);

            if (DocumentDBBindMountRestart.IndicatesStaleOwnershipRefusal(logs, MountedDataPath, containerStartedAt))
            {
                return (BindMountRestartOutcome.RefusedForStaleOwnership, logs);
            }

            try
            {
                await database.RunCommandAsync(
                    (Command<BsonDocument>)"{ ping: 1 }",
                    cancellationToken: cancellationToken);
                return (BindMountRestartOutcome.Reachable, logs);
            }
            catch (TimeoutException)
            {
            }
            catch (MongoException)
            {
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException(
            "The restarted DocumentDB container neither served the bind-mounted data directory nor " +
            $"reported that it could not take it over. Container log:{Environment.NewLine}{logs}");
    }

    private static void AssertIsPostgresDataDirectory(string[] entries, string hostPath)
    {
        foreach (var expected in new[] { "PG_VERSION", "postgresql.conf", "base" })
        {
            Assert.True(
                entries.Contains(expected, StringComparer.Ordinal),
                $"Expected the DocumentDB data directory materialised under '{hostPath}' to contain " +
                $"'{expected}', but it held: {string.Join(", ", entries)}");
        }
    }

    private const string UpgradeIndexName = "version_unique";

    [Theory]
    [Trait("Shard", "2")]
    // 0.116.0, 1.0.0 and 1.2.0 defaulted to lz4 for large values.
    [InlineData("0.114.0", "pglz")]
    [InlineData("0.116.0", "lz4")]
    [InlineData("0.117.0", "pglz")]
    [InlineData("1.0.0", "lz4")]
    [InlineData("1.2.0", "lz4")]
    public async Task PersistedPg17DataUpgradesToTheReleasedVersion(string sourceVersion, string sourceCompression)
    {
        RequireDocker();

        // Large and compressible, so PostgreSQL stores it compressed rather than inline.
        var payload = string.Concat(Enumerable.Repeat("documentdb-", 20_000));

        using var cts = CreateEndToEndTimeoutSource();
        var volumeName = $"aspire-documentdb-upgrade-{Guid.NewGuid():N}";

        try
        {
            using (var scenario = new EnvironmentScope(
                       (AppHost.ScenarioEnvironmentVariable, AppHost.DataVolumeScenario),
                       (AppHost.VolumeNameEnvironmentVariable, volumeName),
                       (AppHost.ImageTagEnvironmentVariable, $"pg17-{sourceVersion}")))
            {
                await using var app = await BuildAndStartAsync(cts.Token);
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);

                var collection = database.GetCollection<BsonDocument>("upgrade");
                await collection.Indexes.CreateOneAsync(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys.Ascending("version"),
                        new CreateIndexOptions { Name = UpgradeIndexName, Unique = true }),
                    cancellationToken: cts.Token);
                await collection.InsertOneAsync(
                    new BsonDocument { ["_id"] = "pre-upgrade", ["version"] = sourceVersion, ["payload"] = payload },
                    cancellationToken: cts.Token);

                var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
                var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
                var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
                var collectionId = await QueryBundledPostgresAsync(
                    containerId,
                    "SELECT collection_id FROM documentdb_api_catalog.collections " +
                    "WHERE database_name = 'appdb' AND collection_name = 'upgrade'");
                Assert.Equal(
                    sourceCompression,
                    await QueryBundledPostgresAsync(
                        containerId,
                        $"SELECT pg_column_compression(document) FROM documentdb_data.documents_{int.Parse(collectionId)}"));

                await app.StopAsync(cts.Token);
            }

            // Up to 0.114.0 the image never stops PostgreSQL, and from 1.0.0 the image refuses the
            // postmaster.pid it leaves until the documented override removes it.
            using (var scenario = new EnvironmentScope(
                       (AppHost.ScenarioEnvironmentVariable, AppHost.DataVolumeScenario),
                       (AppHost.VolumeNameEnvironmentVariable, volumeName),
                       (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)),
                       (AppHost.ForceRemoveStalePostmasterPidEnvironmentVariable,
                           Version.Parse(sourceVersion) < new Version(0, 116, 0) ? "true" : "false")))
            {
                await using var app = await BuildAndStartAsync(cts.Token);
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);
                var collection = database.GetCollection<BsonDocument>("upgrade");

                await AssertPayloadAsync(collection, payload, cts.Token);

                await collection.InsertOneAsync(
                    new BsonDocument { ["_id"] = "post-upgrade", ["version"] = ReleasedVersion },
                    cancellationToken: cts.Token);

                // From 1.2.0 the image updates the extensions of an existing cluster before the
                // gateway starts, so nobody has to run ALTER EXTENSION ... UPDATE any more.
                var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
                var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
                var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
                var logs = await WaitForContainerLogAsync(containerId, "DocumentDB extensions updated.", cts.Token);
                Assert.Contains(
                    $"documentdb {ToCatalogVersion(sourceVersion)} -> {ToCatalogVersion(ReleasedVersion)}",
                    logs,
                    StringComparison.Ordinal);
                Assert.Equal(
                    ToCatalogVersion(ReleasedVersion),
                    await QueryBundledPostgresAsync(containerId, "SELECT extversion FROM pg_extension WHERE extname = 'documentdb'"));
                Assert.Equal(
                    "0",
                    await QueryBundledPostgresAsync(
                        containerId,
                        "SELECT count(*) FROM pg_extension e JOIN pg_available_extensions a ON a.name = e.extname " +
                        "WHERE e.extname LIKE 'documentdb%' AND e.extversion <> a.default_version"));

                await AssertPayloadAsync(collection, payload, cts.Token);
                Assert.Equal(
                    2,
                    await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: cts.Token));

                // The secondary index made before the upgrade survives it and is still enforced.
                using var indexes = await collection.Indexes.ListAsync(cts.Token);
                Assert.Contains(
                    await indexes.ToListAsync(cts.Token),
                    index => index["name"].AsString == UpgradeIndexName && index["unique"].ToBoolean());
                var duplicate = await Assert.ThrowsAsync<MongoWriteException>(() => collection.InsertOneAsync(
                    new BsonDocument { ["_id"] = "duplicate", ["version"] = sourceVersion },
                    cancellationToken: cts.Token));
                Assert.Equal(ServerErrorCategory.DuplicateKey, duplicate.WriteError.Category);

                await app.StopAsync(cts.Token);
            }
        }
        finally
        {
            await RemoveVolumeAsync(volumeName);
        }

        static async Task AssertPayloadAsync(IMongoCollection<BsonDocument> collection, string expected, CancellationToken cancellationToken)
        {
            var document = await collection
                .Find(Builders<BsonDocument>.Filter.Eq("_id", "pre-upgrade"))
                .SingleOrDefaultAsync(cancellationToken);
            Assert.NotNull(document);
            Assert.True(document["payload"].AsString == expected, "The persisted payload changed across the upgrade.");
        }
    }

    // "0.117.0" is catalog version "0.117-0", "1.0.0" is "1.0-0".
    private static string ToCatalogVersion(string version)
    {
        var parsed = Version.Parse(version);
        return $"{parsed.Major}.{parsed.Minor}-{parsed.Build}";
    }

    /// <summary>
    /// Runs SQL against the container's own PostgreSQL as the bundled owner role and returns the
    /// last output line, so a caller does not need a published PostgreSQL endpoint.
    /// </summary>
    private static async Task<string> QueryBundledPostgresAsync(string containerId, string sql)
    {
        var (exitCode, output) = await RunDockerAsync(
            "exec", containerId,
            "psql", "-X", "-v", "ON_ERROR_STOP=1", "-p", "9712", "-h", "localhost", "-U", "documentdb",
            "-d", "postgres", "-tA", "-c", sql);
        Assert.True(exitCode == 0, $"psql failed with exit code {exitCode}: {output}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
    }

    [Theory]
    [Trait("Shard", "2")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomInitializationSkipsAPopulatedReleasedVolume(bool seedOnFirstStart)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var volumeName = $"aspire-documentdb-init-{Guid.NewGuid():N}";
        var initDataPath = Path.Combine(Path.GetTempPath(), "aspire-documentdb-init", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(initDataPath);
        var scriptPath = Path.Combine(initDataPath, "01-seed.js");

        try
        {
            await File.WriteAllTextAsync(scriptPath, """
                db = db.getSiblingDB("appdb");
                db.seed.insertOne({ _id: "first-run" });
                """, cts.Token);

            using (var scenario = new EnvironmentScope(
                       (AppHost.ScenarioEnvironmentVariable, seedOnFirstStart ? AppHost.InitDataVolumeScenario : AppHost.DataVolumeScenario),
                       (AppHost.VolumeNameEnvironmentVariable, volumeName),
                       (AppHost.InitDataPathEnvironmentVariable, initDataPath),
                       (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17))))
            {
                await using var app = await BuildAndStartAsync(cts.Token);
                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);
                if (seedOnFirstStart)
                {
                    await WaitForDocumentAsync(database, "seed", "first-run", cts.Token);
                }
                else
                {
                    // A populated volume can predate the scripts and have no initialization marker.
                    await database.GetCollection<BsonDocument>("seed").InsertOneAsync(
                        new BsonDocument { ["_id"] = "first-run" }, cancellationToken: cts.Token);
                }

                var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
                var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
                var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
                var logs = await WaitForContainerLogAsync(
                    containerId,
                    "=== DocumentDB is ready ===",
                    cts.Token);
                if (seedOnFirstStart)
                {
                    Assert.Contains("Custom data initialization completed.", logs, StringComparison.Ordinal);
                }

                Assert.Contains("=== DocumentDB is ready ===", logs, StringComparison.Ordinal);

                await app.StopAsync(cts.Token);
            }

            await File.WriteAllTextAsync(scriptPath, """
                db = db.getSiblingDB("appdb");
                db.seed.insertOne({ _id: "second-run" });
                """, cts.Token);

            using (var scenario = new EnvironmentScope(
                       (AppHost.ScenarioEnvironmentVariable, AppHost.InitDataVolumeScenario),
                       (AppHost.VolumeNameEnvironmentVariable, volumeName),
                       (AppHost.InitDataPathEnvironmentVariable, initDataPath),
                       (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17))))
            {
                await using var app = await BuildAndStartAsync(cts.Token);
                var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
                var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
                var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
                var logs = await WaitForContainerLogAsync(
                    containerId,
                    "=== DocumentDB is ready ===",
                    cts.Token);
                Assert.Contains(
                    seedOnFirstStart ? "Custom data already initialized" : "this data volume already holds collections",
                    logs,
                    StringComparison.Ordinal);

                var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
                var database = await ConnectAsync(connectionString!, "appdb", cts.Token);
                var collection = database.GetCollection<BsonDocument>("seed");

                Assert.NotNull(await collection
                    .Find(Builders<BsonDocument>.Filter.Eq("_id", "first-run"))
                    .SingleOrDefaultAsync(cts.Token));
                Assert.Null(await collection
                    .Find(Builders<BsonDocument>.Filter.Eq("_id", "second-run"))
                    .SingleOrDefaultAsync(cts.Token));

                await app.StopAsync(cts.Token);
            }
        }
        finally
        {
            await RemoveVolumeAsync(volumeName);
            TryDeleteDirectory(initDataPath);
        }
    }

    // ------------------------------------------------------------------
    // PostgreSQL backend variants
    // ------------------------------------------------------------------

    [Theory]
    [Trait("Shard", "2")]
    [InlineData(AppHost.Pg15Scenario, "pg15-0.114.0")]
    [InlineData(AppHost.Pg16Scenario, "pg16-0.114.0")]
    public async Task Pg15AndPg16On0114RemainRunnableAsLegacyControls(
        string scenarioName,
        string expectedTag)
    {
        // The released-version theory below covers the PG15-PG18 matrix. These explicit 0.114
        // pins keep proving that older PG15/PG16 images still exist and serve traffic.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, scenarioName),
            (AppHost.ImageTagEnvironmentVariable, expectedTag));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var image = Assert.Single(Snapshot<ContainerImageAnnotation>(server.Annotations));
        Assert.Equal(expectedTag, image.Tag);

        await app.StartAsync(cts.Token);

        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "widgets", $"{scenarioName}-widget", cts.Token);
    }

    [Theory]
    [Trait("Shard", "2")]
    [InlineData(AppHost.Pg15Scenario, 15)]
    [InlineData(AppHost.Pg16Scenario, 16)]
    [InlineData(AppHost.Pg17Scenario, 17)]
    [InlineData(AppHost.Pg18Scenario, 18)]
    public async Task EveryReleasedPostgresVariantResolvesToARealImageAndServesTraffic(string scenarioName, int postgresVersion)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var releasedTag = ReleasedTag(postgresVersion);
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, scenarioName),
            (AppHost.ImageTagEnvironmentVariable, releasedTag));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var image = Assert.Single(Snapshot<ContainerImageAnnotation>(server.Annotations));
        Assert.Equal(releasedTag, image.Tag);

        await app.StartAsync(cts.Token);

        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "widgets", $"{scenarioName}-widget", cts.Token);
    }

    [Fact]
    [Trait("Shard", "3")]
    public async Task AnOlderCuratedDocumentDBVersionStillRuns()
    {
        // WithDocumentDBVersion is only meaningful if the older curated members still resolve to
        // images that work; the curated list is append-only and claims support for all of them.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope((AppHost.ScenarioEnvironmentVariable, AppHost.OlderVersionScenario));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var image = Assert.Single(Snapshot<ContainerImageAnnotation>(server.Annotations));
        Assert.Equal("pg17-0.112.0", image.Tag);

        await app.StartAsync(cts.Token);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);

        // 0.112.0 predates the TLS_MODE fix, so it rejects plain connections - the connection
        // string keeps TLS on by default, which is exactly why that default exists.
        await AssertRoundTripAsync(connectionString!, "appdb", "widgets", "legacy-widget", cts.Token);
    }

    // ------------------------------------------------------------------
    // Container configuration knobs, asserted against the container
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Shard", "1")]
    public async Task LogLevelOwnerAndOpenTelemetryMetricsReachThe0114ControlContainer()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var otelEndpoint = "http://localhost:4317";

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.ObservableConfigScenario),
            (AppHost.OtelEndpointEnvironmentVariable, otelEndpoint),
            (AppHost.ImageTagEnvironmentVariable, "pg17-0.114.0"));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var environment = await GetContainerEnvironmentAsync(containerId);

        Assert.Equal("true", environment["OTEL_METRICS_ENABLED"]);
        Assert.Equal(otelEndpoint, environment["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"]);
        Assert.Equal("15000", environment["OTEL_METRIC_EXPORT_INTERVAL"]);
        Assert.Equal("7000", environment["OTEL_EXPORTER_OTLP_METRICS_TIMEOUT"]);
        Assert.Equal("aspire-documentdb-e2e", environment["OTEL_SERVICE_NAME"]);
        Assert.Equal("1.2.3", environment["OTEL_SERVICE_VERSION"]);
        Assert.Equal("debug", environment["DOCUMENTDB_LOG_LEVEL"], ignoreCase: true);
        Assert.Equal("debug", environment["LOG_LEVEL"], ignoreCase: true);
        Assert.Equal("aspireowner", environment["OWNER"]);

        var logs = await WaitForContainerLogAsync(containerId, "Using owner: aspireowner", cts.Token);
        Assert.Contains("Using owner: aspireowner", logs, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Shard", "3")]
    [InlineData("pg17-0.114.0", "pg17-0.114.0")]
    [InlineData("pg17-1.2.0", "pg17-1.2.0")]
    [InlineData(null, "pg17-1.3.0")]
    public async Task DebugLogLevelEmitsGatewayOutput(string? imageTag, string expectedImageTag)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var variables = new List<(string Name, string Value)>
        {
            (AppHost.ScenarioEnvironmentVariable, AppHost.DebugLogLevelScenario),
        };
        if (imageTag is not null)
        {
            variables.Add((AppHost.ImageTagEnvironmentVariable, imageTag));
        }

        using var scenario = new EnvironmentScope([.. variables]);

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var image = Assert.Single(Snapshot<ContainerImageAnnotation>(server.Annotations));
        Assert.Equal(expectedImageTag, image.Tag);

        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var environment = await GetContainerEnvironmentAsync(containerId);

        Assert.Equal("debug", environment["DOCUMENTDB_LOG_LEVEL"], ignoreCase: true);
        Assert.Equal("debug", environment["LOG_LEVEL"], ignoreCase: true);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "log-level", "debug-source", cts.Token);

        // Match the gateway's Mongo insert translation, tying DEBUG output to the operation above
        // instead of to a dependency's startup or telemetry-internal event.
        var logs = await WaitForContainerLogAsync(
            containerId,
            GatewayDebugInsertRegex,
            cts.Token);
        // The quiet test must recognize the same gateway line when debug logging is on.
        var insertLine = logs.Split('\n').First(line => GatewayDebugInsertRegex.IsMatch(line));
        Assert.Matches(GatewaySeverityLineRegex, insertLine);
    }

    [Theory]
    [Trait("Shard", "3")]
    [InlineData(DocumentDBVersions.V1_2_0)]
    [InlineData(ReleasedVersion)]
    public async Task QuietLogLevelSuppressesReleasedGatewayOutput(string version)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.QuietLogLevelScenario),
            (AppHost.ImageTagEnvironmentVariable, $"pg17-{version}"));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var environment = await GetContainerEnvironmentAsync(containerId);

        Assert.Equal("quiet", environment["DOCUMENTDB_LOG_LEVEL"], ignoreCase: true);
        Assert.Equal("quiet", environment["LOG_LEVEL"], ignoreCase: true);

        var windowStart = DateTimeOffset.UtcNow;
        var (markerExitCode, _) = await RunDockerAsync(
            "exec",
            containerId,
            "/bin/sh",
            "-c",
            $"printf '%s\\n' '{QuietWindowControlMarker}' > /proc/1/fd/1");
        Assert.Equal(0, markerExitCode);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "log-level", "quiet-source", cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        var operationWindowLogs = NormalizeContainerLogs(
            await GetContainerLogsSinceAsync(containerId, windowStart));

        // Scope the absence check to tracing-formatted gateway lines. Entrypoint and PostgreSQL
        // messages use different prefixes/formats and remain visible even when the gateway is quiet.
        Assert.False(string.IsNullOrWhiteSpace(operationWindowLogs));
        Assert.Contains(QuietWindowControlMarker, operationWindowLogs, StringComparison.Ordinal);
        Assert.DoesNotMatch(GatewaySeverityLineRegex, operationWindowLogs);
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task OpenTelemetryMetricsAreExportedFromTheReleasedImage()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var otelOutputPath = Path.Combine(Path.GetTempPath(), "aspire-documentdb-otel", Guid.NewGuid().ToString("N"));

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.ObservableConfigScenario),
            (AppHost.OtelOutputPathEnvironmentVariable, otelOutputPath),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        try
        {
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            await using var app = await appHost.BuildAsync(cts.Token);

            await app.StartAsync(cts.Token);

            var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
            var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
            var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
            await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

            var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
            await AssertRoundTripAsync(connectionString!, "appdb", "otel", "metric-source", cts.Token);

            var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
            var environment = await GetContainerEnvironmentAsync(containerId);

            Assert.Equal("true", environment["OTEL_METRICS_ENABLED"]);
            Assert.Equal("http://otel-collector:4317", environment["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"]);
            Assert.Equal("1000", environment["OTEL_METRIC_EXPORT_INTERVAL"]);
            Assert.Equal("7000", environment["OTEL_EXPORTER_OTLP_METRICS_TIMEOUT"]);
            Assert.Equal("aspire-documentdb-e2e", environment["OTEL_SERVICE_NAME"]);
            Assert.Equal("1.2.3", environment["OTEL_SERVICE_VERSION"]);
            Assert.False(environment.ContainsKey("CONFIG_DIR"));
            Assert.Equal("debug", environment["DOCUMENTDB_LOG_LEVEL"], ignoreCase: true);
            Assert.Equal("debug", environment["LOG_LEVEL"], ignoreCase: true);

            // The AppHost applies WithImageTag after WithOpenTelemetryMetrics, so this also proves
            // the compatibility wrapper is resolved against the resource's final image.
            Assert.Equal(["/bin/bash"], await GetContainerConfigListAsync(containerId, "Entrypoint"));
            var command = await GetContainerConfigListAsync(containerId, "Cmd");
            Assert.Equal(3, command.Length);
            Assert.Equal("-c", command[0]);
            Assert.Equal("--", command[2]);
            Assert.Contains("del(.TelemetryOptions.Metrics", command[1], StringComparison.Ordinal);
            Assert.DoesNotContain(".TelemetryOptions.Metrics.", command[1], StringComparison.Ordinal);

            var gatewayLogs = await WaitForContainerLogAsync(
                containerId,
                "Starting server with configuration",
                cts.Token);
            // From 1.3.0 the stock JSON omits Metrics. The wrapper must still remove the shipped
            // service name so the explicit serviceName and serviceVersion take effect.
            var telemetry = GatewayTelemetryConfigurationLog.Parse(gatewayLogs);
            Assert.False(telemetry.HasMetricsSection, telemetry.ToString());
            Assert.Null(telemetry.ServiceName);
            Assert.Null(telemetry.ServiceVersion);

            // The round trip above is what produces the per-operation metrics, and they have to
            // arrive under the configured service identity, not merely somewhere in the file.
            // 1.2.0 renamed the db.client.* metrics to docdb.gateway.*.
            var metrics = await WaitForFileContainingAsync(
                Path.Combine(otelOutputPath, "metrics.json"),
                "docdb.gateway.documents.inserted",
                cts.Token);
            var exported = ReadExportedMetrics(metrics, "aspire-documentdb-e2e", "1.2.3");
            Assert.Equal("sum", exported.GetValueOrDefault("gateway.starts"));
            Assert.Equal("sum", exported.GetValueOrDefault("docdb.gateway.operations"));
            Assert.Equal("sum", exported.GetValueOrDefault("docdb.gateway.documents.inserted"));
            Assert.Equal("sum", exported.GetValueOrDefault("docdb.gateway.documents.deleted"));
            Assert.Equal("histogram", exported.GetValueOrDefault("docdb.gateway.operation.duration"));
            Assert.Equal("gauge", exported.GetValueOrDefault("docdb.backend.connection_pool.usage"));
            Assert.Equal("gauge", exported.GetValueOrDefault("docdb.backend.connection_pool.limit"));
            Assert.Equal("gauge", exported.GetValueOrDefault("docdb.backend.connection_pool.wait.active"));
            Assert.Equal("sum", exported.GetValueOrDefault("docdb.backend.connection.create.count"));
        }
        finally
        {
            TryDeleteDirectory(otelOutputPath);
        }
    }

    /// <summary>
    /// The wrapper has to be the first thing <c>/bin/bash</c> reads. A caller callback registered
    /// after <c>WithOpenTelemetryMetrics()</c> that inserts at the front used to run afterwards and
    /// push the whole wrapper behind its own value, leaving a container that exited immediately.
    /// This starts the real thing and requires it to become healthy.
    /// </summary>
    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperStaysFirstWhenALaterCallbackPrepends()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryWrapperArgumentOrderScenario),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();

        // The container only reaches this state if bash ran the wrapper script rather than being
        // handed '--disable-extended-rum' as its own first argument.
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "argument-order", "wrapper-first", cts.Token);

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);

        Assert.Equal(["/bin/bash"], await GetContainerConfigListAsync(containerId, "Entrypoint"));

        var command = await GetContainerConfigListAsync(containerId, "Cmd");
        Assert.Equal(4, command.Length);
        Assert.Equal("-c", command[0]);
        Assert.Equal("--", command[2]);
        Assert.Equal("--disable-extended-rum", command[3]);
        Assert.Contains("del(.TelemetryOptions.Metrics", command[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// One host directory bind-mounted twice, as the data directory and at <c>/tmp</c>. The two
    /// container paths do not contain one another, so a wrapper that compared only container paths
    /// created its scratch copy through the second window - straight into the fresh data directory,
    /// which DocumentDB <c>0.116.0</c> then refused to initialise. The container reaching a healthy
    /// state at all is the assertion.
    /// </summary>
    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperAvoidsATemporaryRootBoundToTheDataDirectory()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var bindMountPath = Path.Combine(Path.GetTempPath(), "aspire-documentdb-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bindMountPath);
        MakeWritableAsTemporaryRoot(bindMountPath);

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryAliasedTemporaryRootScenario),
            (AppHost.BindMountPathEnvironmentVariable, bindMountPath),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        try
        {
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            await using var app = await appHost.BuildAsync(cts.Token);

            await app.StartAsync(cts.Token);

            var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
            var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
            var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
            await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

            var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
            await AssertRoundTripAsync(connectionString!, "appdb", "aliased-tmp", "safe", cts.Token);

            var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);

            // The wrapper was told, at model-build time, that '/tmp' is the data directory's own
            // storage, so it fell through to the next candidate.
            var command = await GetContainerConfigListAsync(containerId, "Cmd");
            Assert.Contains("\"/tmp|/data\"", command[1], StringComparison.Ordinal);

            var (exitCode, output) = await RunDockerAsync(
                "exec", containerId, "/bin/bash", "-c",
                "find /data -maxdepth 1 -type d -name 'aspire-documentdb-otel.*' -print");
            Assert.True(exitCode == 0, $"Could not inspect DATA_PATH: {output}");
            Assert.True(string.IsNullOrWhiteSpace(output), $"Telemetry wrapper contaminated DATA_PATH: {output}");

            await app.StopAsync(cts.Token);
        }
        finally
        {
            await TryRelaxBindMountPermissionsAsync(bindMountPath);
            TryDeleteDirectory(bindMountPath);
        }
    }

    /// <summary>
    /// From <c>1.0.0</c> the image writes its health-state file to <c>/tmp</c> as the
    /// <c>documentdb</c> user before it takes ownership of <c>/data</c>, so a host directory mounted
    /// at both has to be writable by that user from the start, as a real <c>/tmp</c> is.
    /// </summary>
    private static void MakeWritableAsTemporaryRoot(string hostPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hostPath, (UnixFileMode)0b1_111_111_111);
        }
    }

    /// <summary>
    /// Exact reproduction of the physical-alias hole: the two bind source strings differ, but the
    /// second is a symbolic link to the first. Docker resolves that link on the publish host or
    /// daemon, so both container mount points expose one directory.
    /// </summary>
    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperAvoidsASymlinkAliasOfTheDataDirectory()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "telemetry-symlink-alias",
            Guid.NewGuid().ToString("N"));
        var dataPath = Path.Combine(root, "data");
        var scratchAlias = Path.Combine(root, "scratch-alias");
        Directory.CreateDirectory(dataPath);
        MakeWritableAsTemporaryRoot(dataPath);
        Directory.CreateSymbolicLink(scratchAlias, dataPath);

        var resolvedAlias = Directory.ResolveLinkTarget(scratchAlias, returnFinalTarget: true);
        Assert.NotNull(resolvedAlias);
        Assert.Equal(Path.GetFullPath(dataPath), resolvedAlias!.FullName);

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetrySymlinkAliasedTemporaryRootScenario),
            (AppHost.BindMountPathEnvironmentVariable, dataPath),
            (AppHost.ScratchBindMountPathEnvironmentVariable, scratchAlias),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        try
        {
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            await using var app = await appHost.BuildAsync(cts.Token);

            await app.StartAsync(cts.Token);

            var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
            var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
            var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
            await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

            var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
            await AssertRoundTripAsync(connectionString!, "appdb", "symlink-alias", "safe", cts.Token);

            var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
            var command = await GetContainerConfigListAsync(containerId, "Cmd");
            Assert.Contains("\"/tmp|/data\"", command[1], StringComparison.Ordinal);

            var (exitCode, output) = await RunDockerAsync(
                "exec", containerId, "/bin/bash", "-c",
                "find /data -maxdepth 1 -type d -name 'aspire-documentdb-otel.*' -print");
            Assert.True(exitCode == 0, $"Could not inspect DATA_PATH: {output}");
            Assert.True(string.IsNullOrWhiteSpace(output), $"Telemetry wrapper contaminated DATA_PATH: {output}");

            await app.StopAsync(cts.Token);
        }
        finally
        {
            await TryRelaxBindMountPermissionsAsync(dataPath);

            if (Directory.Exists(scratchAlias))
            {
                Directory.Delete(scratchAlias);
            }

            TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// A raw runtime mount bypasses ContainerMountAnnotation entirely. The guard must reject it
    /// before DCP creates a container, rather than letting the named DATA_PATH volume reappear at
    /// <c>/tmp</c>.
    /// </summary>
    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperRejectsARawRuntimeMountOfTheDataVolume()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var volumeName = $"aspire-documentdb-runtime-secret-{Guid.NewGuid():N}";

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryRawRuntimeVolumeScenario),
            (AppHost.VolumeNameEnvironmentVariable, volumeName),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        try
        {
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            var hostLog = new LogSink();
            appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

            await using var app = await appHost.BuildAsync(cts.Token);
            var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
            var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

            try
            {
                await app.StartAsync(cts.Token);
            }
            catch (Exception ex)
            {
                hostLog.Append(ex.ToString());
            }

            await WaitForResourceFailureAsync(app, server.Name, cts.Token);

            var diagnostics = hostLog.ToString();
            Assert.Contains("storage-changing container runtime option '--mount'", diagnostics, StringComparison.Ordinal);
            Assert.DoesNotContain(volumeName, diagnostics, StringComparison.Ordinal);

            var (exitCode, containers) = await RunDockerAsync(
                "ps", "--all", "--quiet", "--filter", $"volume={volumeName}");
            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(containers), "The rejected runtime mount still created a container.");
        }
        finally
        {
            await RemoveVolumeAsync(volumeName);
        }
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryRuntimeDiagnosticDoesNotExposeASecretParameterOperand()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var secret = $"DcpOperandSecret{Guid.NewGuid():N}";

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetrySecretRuntimeOperandScenario),
            (AppHost.RuntimeOperandValueEnvironmentVariable, secret),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        var hostLog = new LogSink();
        appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

        await using var app = await appHost.BuildAsync(cts.Token);
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        try
        {
            await app.StartAsync(cts.Token);
        }
        catch (Exception ex)
        {
            hostLog.Append(ex.ToString());
        }

        await WaitForResourceFailureAsync(app, server.Name, cts.Token);

        var diagnostics = hostLog.ToString();
        Assert.Contains("positional container runtime operand", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("DcpOperandSecret", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryRuntimeDiagnosticDoesNotExposeACredentialReferenceOperand()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var password = $"DcpCredentialSecret{Guid.NewGuid():N}";

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryCredentialRuntimeOperandScenario),
            (AppHost.RuntimeOperandValueEnvironmentVariable, password),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        var hostLog = new LogSink();
        appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

        await using var app = await appHost.BuildAsync(cts.Token);
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        try
        {
            await app.StartAsync(cts.Token);
        }
        catch (Exception ex)
        {
            hostLog.Append(ex.ToString());
        }

        await WaitForResourceFailureAsync(app, server.Name, cts.Token);

        var diagnostics = hostLog.ToString();
        Assert.Contains("positional container runtime operand", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(password, diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("DcpCredentialSecret", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("mongodb://", diagnostics, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperFailsClearlyWhenEveryBindCandidateIsUnprovable()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "telemetry-unprovable-roots",
            Guid.NewGuid().ToString("N"));
        var dataPath = Path.Combine(root, "data");
        var scratchRoot = Path.Combine(root, "scratch");
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(Path.Combine(scratchRoot, "tmp"));
        Directory.CreateDirectory(Path.Combine(scratchRoot, "var-tmp"));
        Directory.CreateDirectory(Path.Combine(scratchRoot, "dev-shm"));

        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryUnprovableTemporaryRootsScenario),
            (AppHost.BindMountPathEnvironmentVariable, dataPath),
            (AppHost.ScratchBindMountPathEnvironmentVariable, scratchRoot),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        try
        {
            var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
            await using var app = await appHost.BuildAsync(cts.Token);

            await app.StartAsync(cts.Token);

            var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
            var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
            var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
            var logs = await WaitForContainerLogAsync(
                containerId,
                "every temporary directory aliases DATA_PATH storage or cannot be proven independent",
                cts.Token);

            Assert.Contains(
                "telemetry configuration cannot be kept out of it",
                logs,
                StringComparison.Ordinal);
            await WaitForResourceFailureAsync(app, server.Name, cts.Token);
        }
        finally
        {
            await TryRelaxBindMountPermissionsAsync(dataPath);
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [Trait("Shard", "1")]
    [InlineData("null")]
    [InlineData("false")]
    public async Task TelemetryWrapperRunsWithNullOrFalseShellExecution(string shellExecution)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryShellExecutionScenario),
            (AppHost.ShellExecutionEnvironmentVariable, shellExecution),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        Assert.Equal(["/bin/bash"], await GetContainerConfigListAsync(containerId, "Entrypoint"));

        var command = await GetContainerConfigListAsync(containerId, "Cmd");
        Assert.Equal("-c", command[0]);
        Assert.Equal("--", command[2]);
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperRejectsShellExecutionBeforeContainerCreation()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryShellExecutionScenario),
            (AppHost.ShellExecutionEnvironmentVariable, "true"),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        var hostLog = new LogSink();
        appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

        await using var app = await appHost.BuildAsync(cts.Token);
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        try
        {
            await app.StartAsync(cts.Token);
        }
        catch (Exception ex)
        {
            hostLog.Append(ex.ToString());
        }

        await WaitForResourceFailureAsync(app, server.Name, cts.Token);

        var diagnostics = hostLog.ToString();
        Assert.Contains("ShellExecution", diagnostics, StringComparison.Ordinal);
        Assert.Contains("Set ShellExecution to false or null", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("-c set -e", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task TelemetryWrapperRejectsShellExecutionEnabledAfterCommandCaching()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryShellExecutionMutationScenario),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        var hostLog = new LogSink();
        appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

        await using var app = await appHost.BuildAsync(cts.Token);
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        try
        {
            await app.StartAsync(cts.Token);
        }
        catch (Exception ex)
        {
            hostLog.Append(ex.ToString());
        }

        await WaitForResourceFailureAsync(app, server.Name, cts.Token);

        var diagnostics = hostLog.ToString();
        Assert.Contains("ShellExecution", diagnostics, StringComparison.Ordinal);
        Assert.Contains("rewrites the already verified wrapper arguments", diagnostics, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Shard", "1")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TelemetryWrapperDoesNotContaminateTmpDataPath(bool enabled)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.TelemetryTemporaryDataPathScenario),
            (AppHost.OtelEnabledEnvironmentVariable, enabled.ToString()),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        await AssertRoundTripAsync(connectionString!, "appdb", "tmp-data", enabled.ToString(), cts.Token);

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var environment = await GetContainerEnvironmentAsync(containerId);
        Assert.Equal("/tmp", environment["DATA_PATH"]);
        Assert.Equal(enabled.ToString().ToLowerInvariant(), environment["OTEL_METRICS_ENABLED"]);

        var command = await GetContainerConfigListAsync(containerId, "Cmd");
        Assert.Contains("mktemp -d \"$r/aspire-documentdb-otel.XXXXXX\"", command[1], StringComparison.Ordinal);

        var (exitCode, output) = await RunDockerAsync(
            "exec", containerId, "/bin/bash", "-c",
            "find /tmp -maxdepth 1 -type d -name 'aspire-documentdb-otel.*' -print");
        Assert.True(exitCode == 0, $"Could not inspect DATA_PATH: {output}");
        Assert.True(string.IsNullOrWhiteSpace(output), $"Telemetry wrapper contaminated DATA_PATH: {output}");
    }

    [Theory]
    [Trait("Shard", "1")]
    // No serviceName override: the shipped TelemetryOptions.ServiceName must survive.
    [InlineData(null, "documentdb_gateway")]
    // Explicit serviceName override: the shared JSON identity is removed so the variable wins.
    [InlineData("aspire-documentdb-publish", "aspire-documentdb-publish")]
    public async Task ThePublishedManifestForOpenTelemetryMetricsExportsMetricsFromTheCandidateImage(
        string? serviceName,
        string expectedServiceName)
    {
        // The manifest is what azd deploys. Running exactly what it names - image, entrypoint,
        // args and environment - against a real collector is the only assertion that proves the
        // published artifact is deployable and that metrics leave the gateway under the requested
        // service name.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();

        var suffix = Guid.NewGuid().ToString("N");
        var networkName = $"aspire-documentdb-otel-{suffix}";
        var collectorName = $"otel-collector-{suffix}";
        var containerName = $"aspire-documentdb-publish-{suffix}";
        var outputPath = Path.Combine(AppContext.BaseDirectory, "published-otel", suffix);
        var metricsPath = Path.Combine(outputPath, "metrics.json");
        var password = "Aspire-Publish-Pass1";

        // The collector is addressed by container name on a user-defined network, so the endpoint
        // baked into the manifest is the one the deployed container actually resolves.
        var collectorEndpoint = $"http://{collectorName}:4317";

        var manifest = await ManifestUtils.PublishManifestAsync(appBuilder =>
        {
            var documentDB = appBuilder.AddDocumentDB("documentdb").WithoutUsageTelemetry();

            if (serviceName is null)
            {
                // No typed endpoint either: this half also proves the generic
                // OTEL_EXPORTER_OTLP_ENDPOINT fallback reaches the gateway.
                documentDB
                    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", collectorEndpoint)
                    .WithEnvironment("OTEL_METRIC_EXPORT_INTERVAL", "1000")
                    .WithOpenTelemetryMetrics();
            }
            else
            {
                documentDB.WithOpenTelemetryMetrics(
                    endpoint: collectorEndpoint,
                    exportInterval: TimeSpan.FromSeconds(1),
                    serviceName: serviceName);
            }

            documentDB.WithImageTag(ReleasedTag(17));
        });

        var resource = manifest["resources"]?["documentdb"];
        Assert.NotNull(resource);

        var image = resource!["image"]?.GetValue<string>();
        Assert.Equal($"ghcr.io/documentdb/documentdb/documentdb-local:{ReleasedTag(17)}", image);

        var entrypoint = resource["entrypoint"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(entrypoint));

        var environment = Assert.IsType<JsonObject>(resource["env"]);
        Assert.Equal("true", environment["OTEL_METRICS_ENABLED"]?.GetValue<string>());
        Assert.Equal(
            collectorEndpoint,
            environment[serviceName is null ? "OTEL_EXPORTER_OTLP_ENDPOINT" : "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"]
                ?.GetValue<string>());

        var dockerArguments = new List<string>
        {
            "run", "--detach", "--name", containerName, "--network", networkName,
            "--entrypoint", entrypoint!,
        };

        foreach (var (name, value) in environment)
        {
            var text = value?.GetValue<string>() ?? string.Empty;

            if (string.Equals(name, "PASSWORD", StringComparison.Ordinal))
            {
                text = password;
            }

            Assert.DoesNotContain('{', text);
            dockerArguments.Add("--env");
            dockerArguments.Add($"{name}={text}");
        }

        dockerArguments.Add(image!);

        foreach (var argument in Assert.IsType<JsonArray>(resource["args"]))
        {
            dockerArguments.Add(argument!.GetValue<string>());
        }

        var collectorConfigPath = CreateOtelCollectorConfigurationFile(outputPath);

        // Pull explicitly: 'docker run' would pull implicitly, but these images are large and the
        // default per-command budget is sized for fast control-plane calls.
        await PullImageAsync(image!);
        await PullImageAsync(OtelCollectorImage);

        var (networkExitCode, networkOutput) = await RunDockerAsync("network", "create", networkName);
        Assert.True(networkExitCode == 0, $"docker network create failed: {networkOutput}");

        string[] documentDBVolumes = [];
        var removed = false;

        try
        {
            var (collectorExitCode, collectorOutput) = await RunDockerAsync(
                "run", "--detach", "--name", collectorName, "--network", networkName,
                "--user", "0:0",
                "--volume", $"{collectorConfigPath}:/etc/otelcol-contrib/config.yaml:ro",
                "--volume", $"{outputPath}:/var/lib/otel",
                OtelCollectorImage,
                "--config=/etc/otelcol-contrib/config.yaml");
            Assert.True(collectorExitCode == 0, $"docker run (collector) failed: {collectorOutput}");

            var (exitCode, output) = await RunDockerAsync([.. dockerArguments]);
            Assert.True(exitCode == 0, $"docker run failed with exit code {exitCode}: {output}");

            documentDBVolumes = await GetContainerVolumeNamesAsync(containerName);

            var logs = await WaitForContainerLogAsync(containerName, "Starting server with configuration", cts.Token);

            // The stock 1.3.0 file leaves both signals to the environment.
            var telemetry = GatewayTelemetryConfigurationLog.Parse(logs);
            Assert.False(telemetry.HasMetricsSection, telemetry.ToString());
            Assert.Null(telemetry.TracingEnabled);

            // Identity is only taken from the caller when the caller asked for it; otherwise the
            // configuration file keeps the value it shipped with.
            Assert.Equal(serviceName is null ? "documentdb_gateway" : null, telemetry.ServiceName);

            // gateway.starts is emitted once the gateway is ready, so it needs no database
            // traffic and cannot be produced by anything other than a live metrics pipeline.
            var metrics = await WaitForFileContainingAsync(metricsPath, "gateway.starts", cts.Token);
            Assert.Contains(expectedServiceName, metrics, StringComparison.Ordinal);

            if (serviceName is null)
            {
                Assert.DoesNotContain("aspire-documentdb-publish", metrics, StringComparison.Ordinal);
            }

            // Teardown is asserted on the success path only: an assertion inside finally would
            // replace whatever the test was actually diagnosing.
            await RemoveDockerResourcesAsync(networkName, containerName, collectorName);
            removed = true;
            await AssertVolumesRemovedAsync(documentDBVolumes);
        }
        finally
        {
            try
            {
                if (!removed)
                {
                    await RemoveDockerResourcesAsync(networkName, containerName, collectorName);
                }
            }
            finally
            {
                TryDeleteDirectory(outputPath);
            }
        }
    }

    [Fact]
    [Trait("Shard", "1")]
    public async Task DisabledOpenTelemetryMetricsBeatAConfigurationFileThatEnablesThem()
    {
        // The gateway resolves telemetry as JSON > environment, so a configuration file the caller
        // points CONFIG_DIR at can switch metrics on and OTEL_METRICS_ENABLED=false alone would
        // lose. The wrapper therefore has to be installed for the disabled case too.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();

        var suffix = Guid.NewGuid().ToString("N");
        var networkName = $"aspire-documentdb-otel-{suffix}";
        var collectorName = $"otel-collector-{suffix}";
        var containerName = $"aspire-documentdb-disabled-{suffix}";
        var outputPath = Path.Combine(AppContext.BaseDirectory, "published-otel", suffix);
        var configPath = Path.Combine(outputPath, "config");
        var metricsPath = Path.Combine(outputPath, "metrics.json");

        var manifest = await ManifestUtils.PublishManifestAsync(appBuilder =>
            appBuilder.AddDocumentDB("documentdb")
                .WithoutUsageTelemetry()
                .WithEnvironment("CONFIG_DIR", "/custom-config")
                .WithOpenTelemetryMetrics(enabled: false)
                .WithImageTag(ReleasedTag(17)));

        var resource = manifest["resources"]?["documentdb"];
        Assert.NotNull(resource);

        var image = resource!["image"]?.GetValue<string>();
        var entrypoint = resource["entrypoint"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(entrypoint));

        var environment = Assert.IsType<JsonObject>(resource["env"]);
        Assert.Equal("false", environment["OTEL_METRICS_ENABLED"]?.GetValue<string>());
        Assert.Equal("/custom-config", environment["CONFIG_DIR"]?.GetValue<string>());

        var collectorConfigPath = CreateOtelCollectorConfigurationFile(outputPath);
        Directory.CreateDirectory(configPath);
        await File.WriteAllTextAsync(
            Path.Combine(configPath, "SetupConfiguration.json"),
            $$"""
            {
              "NodeHostName": "localhost",
              "BlockedRolePrefixes": ["documentdb", "citus", "pg", "internal_role"],
              "PostgresPort": 9712,
              "GatewayListenPort": 10260,
              "HostConfigurationWatchIntervalMs": 1000,
              "CertificateOptions": { "CertType": "PemAutoGenerated" },
              "UseLocalHost": false,
              "TelemetryOptions": {
                "ServiceName": "aspire-custom-config",
                "Metrics": {
                  "Enabled": true,
                  "OtlpEndpoint": "http://{{collectorName}}:4317",
                  "ExportIntervalMs": 1000
                },
                "Tracing": {
                  "Enabled": false,
                  "OtlpEndpoint": "http://localhost:4317",
                  "SamplerRatio": 1.0,
                  "ExportTimeoutMs": 10000
                }
              }
            }
            """,
            cts.Token);

        var dockerArguments = new List<string>
        {
            "run", "--detach", "--name", containerName, "--network", networkName,
            "--volume", $"{configPath}:/custom-config:ro",
            "--publish", "127.0.0.1::10260",
            "--entrypoint", entrypoint!,
        };

        foreach (var (name, value) in environment)
        {
            var text = value?.GetValue<string>() ?? string.Empty;

            if (string.Equals(name, "PASSWORD", StringComparison.Ordinal))
            {
                text = "Aspire-Disabled-Pass1";
            }

            Assert.DoesNotContain('{', text);
            dockerArguments.Add("--env");
            dockerArguments.Add($"{name}={text}");
        }

        dockerArguments.Add(image!);

        foreach (var argument in Assert.IsType<JsonArray>(resource["args"]))
        {
            dockerArguments.Add(argument!.GetValue<string>());
        }

        await PullImageAsync(image!);
        await PullImageAsync(OtelCollectorImage);

        var (networkExitCode, networkOutput) = await RunDockerAsync("network", "create", networkName);
        Assert.True(networkExitCode == 0, $"docker network create failed: {networkOutput}");

        string[] documentDBVolumes = [];
        var removed = false;

        try
        {
            var (collectorExitCode, collectorOutput) = await RunDockerAsync(
                "run", "--detach", "--name", collectorName, "--network", networkName,
                "--user", "0:0",
                "--volume", $"{collectorConfigPath}:/etc/otelcol-contrib/config.yaml:ro",
                "--volume", $"{outputPath}:/var/lib/otel",
                OtelCollectorImage,
                "--config=/etc/otelcol-contrib/config.yaml");
            Assert.True(collectorExitCode == 0, $"docker run (collector) failed: {collectorOutput}");

            var (exitCode, output) = await RunDockerAsync([.. dockerArguments]);
            Assert.True(exitCode == 0, $"docker run failed with exit code {exitCode}: {output}");

            documentDBVolumes = await GetContainerVolumeNamesAsync(containerName);

            var logs = await WaitForContainerLogAsync(containerName, "Starting server with configuration", cts.Token);

            // The caller's file really is the source the wrapper derived from: its service name
            // survives because no serviceName override was supplied.
            var telemetry = GatewayTelemetryConfigurationLog.Parse(logs);
            Assert.Equal("aspire-custom-config", telemetry.ServiceName);
            Assert.False(telemetry.TracingEnabled, telemetry.ToString());

            // ...and the Metrics object that declared Enabled: true is gone, so the environment
            // decides.
            Assert.False(telemetry.HasMetricsSection, telemetry.ToString());

            await WaitForContainerLogAsync(containerName, "Gateway is ready", cts.Token);

            // Traffic, so the per-operation metrics would exist if metrics were on.
            var (portExitCode, hostPort) = await RunDockerAsync("port", containerName, "10260/tcp");
            Assert.Equal(0, portExitCode);
            var userName = environment["USERNAME"]!.GetValue<string>();
            await AssertRoundTripAsync(
                $"mongodb://{userName}:Aspire-Disabled-Pass1@{hostPort.Split('\n')[0].Trim()}/?tls=true&tlsInsecure=true&directConnection=true",
                "appdb",
                "otel",
                "metric-source",
                cts.Token);

            // Well past the 1s export interval the file exporter has still written nothing:
            // metrics really are off.
            await Task.Delay(TimeSpan.FromSeconds(20), cts.Token);
            var exported = File.Exists(metricsPath) ? await File.ReadAllTextAsync(metricsPath, cts.Token) : string.Empty;
            Assert.False(
                exported.Contains("gateway.starts", StringComparison.Ordinal) ||
                exported.Contains("docdb.gateway.operations", StringComparison.Ordinal),
                "Metrics were exported even though WithOpenTelemetryMetrics(enabled: false) was configured.");

            // An absent file only means "off" if the collector was there to receive: the same
            // collector configuration receives metrics in the enabled tests.
            var (collectorStateExitCode, collectorRunning) = await RunDockerAsync(
                "inspect", collectorName, "--format", "{{.State.Running}}");
            Assert.Equal(0, collectorStateExitCode);
            Assert.Equal("true", collectorRunning.Trim());

            // Teardown is asserted on the success path only: an assertion inside finally would
            // replace whatever the test was actually diagnosing.
            await RemoveDockerResourcesAsync(networkName, containerName, collectorName);
            removed = true;
            await AssertVolumesRemovedAsync(documentDBVolumes);
        }
        finally
        {
            try
            {
                if (!removed)
                {
                    await RemoveDockerResourcesAsync(networkName, containerName, collectorName);
                }
            }
            finally
            {
                TryDeleteDirectory(outputPath);
            }
        }
    }

    [Fact]
    [Trait("Shard", "3")]
    public async Task WithoutUserCreationKeepsFreshCandidateContainerRunningWhenInitializationIsDisabled()
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.WithoutUserCreationScenario),
            (AppHost.ImageTagEnvironmentVariable, ReleasedTag(17)));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var environment = await GetContainerEnvironmentAsync(containerId);
        Assert.Equal("false", environment["CREATE_USER"]);
        Assert.Equal("false", environment["INIT_DATA"]);
        Assert.Equal("true", environment["SKIP_INIT_DATA"]);

        var logs = await WaitForContainerLogAsync(containerId, "No initialization data loaded.", cts.Token);
        Assert.Contains("Gateway is ready on localhost:", logs, StringComparison.Ordinal);
        Assert.Contains("Skipping user creation and starting the gateway...", logs, StringComparison.Ordinal);

        var (inspectExitCode, running) = await RunDockerAsync(
            "inspect", containerId, "--format", "{{.State.Running}}");
        Assert.Equal(0, inspectExitCode);
        Assert.Equal("true", running.Trim(), ignoreCase: true);

        var connectionString = await app.GetConnectionStringAsync("appdb", cts.Token);

        var failure = await Record.ExceptionAsync(
            () => PingOnceAsync(connectionString!, "appdb", CancellationToken.None));

        // The user is missing, not the server: anything but an authentication failure (a refused
        // or dropped connection, a timeout with no server at all) would pass a looser check.
        var authFailure = Assert.IsType<MongoAuthenticationException>(failure);
        Assert.Contains(AuthenticationFailureMessage, authFailure.GetBaseException().Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // TLS certificate validation
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Shard", "3")]
    public async Task AllowInsecureTlsFalseRejectsTheContainersSelfSignedCertificate()
    {
        // AllowInsecureTls defaults to true for a reason: the container serves a self-signed
        // certificate. Withdrawing the escape hatch must therefore fail closed, and the same
        // endpoint must still work once validation is relaxed - proving it is the certificate
        // being rejected and not a container that never came up.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope((AppHost.ScenarioEnvironmentVariable, AppHost.StrictTlsScenario));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        await app.StartAsync(cts.Token);

        var strictConnectionString = await app.GetConnectionStringAsync("appdb", cts.Token);
        Assert.Contains("tls=true", strictConnectionString!, StringComparison.Ordinal);
        Assert.DoesNotContain("tlsInsecure", strictConnectionString!, StringComparison.Ordinal);

        // Control first: relax validation on the very same endpoint.
        var relaxed = strictConnectionString!.Replace("tls=true", "tls=true&tlsInsecure=true", StringComparison.Ordinal);
        var database = await ConnectAsync(relaxed, "appdb", cts.Token);
        await database.RunCommandAsync((Command<BsonDocument>)"{ ping: 1 }", cancellationToken: cts.Token);

        var failure = await Record.ExceptionAsync(
            () => PingOnceAsync(strictConnectionString!, "appdb", CancellationToken.None));

        // Server selection wraps the handshake failure, so the reason is only in its description.
        Assert.IsType<TimeoutException>(failure);
        Assert.Contains("The remote certificate is invalid", failure.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // PostgreSQL endpoint: explicit port, extended_rum, and the version floor
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Shard", "3")]
    public async Task PostgresEndpointOn0114HonoursAnExplicitPortAndWithoutExtendedRumDisablesTheAccessMethod()
    {
        await AssertPostgresExtrasAsync("pg17-0.114.0");
    }

    [Theory]
    [Trait("Shard", "3")]
    // 0.116.0 defaulted TOAST compression to lz4; 0.117.0 was cut without that change, and
    // 1.0.0 restores it.
    [InlineData("pg17-0.116.0", "lz4")]
    [InlineData("pg17-0.117.0", "pglz")]
    [InlineData("pg17-1.0.0", "lz4")]
    [InlineData("pg17-1.2.0", "lz4")]
    [InlineData("pg17-1.3.0", "lz4")]
    public async Task PostgresEndpointReportsTheImageToastCompressionDefault(string imageTag, string expected)
    {
        await AssertPostgresExtrasAsync(imageTag, expected);
    }

    private static async Task AssertPostgresExtrasAsync(string? imageTag, string? expectedToastCompression = null)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        var postgresPort = GetAvailableTcpPort();

        using var scenario = imageTag is null
            ? new EnvironmentScope(
                (AppHost.ScenarioEnvironmentVariable, AppHost.PostgresExtrasScenario),
                (AppHost.PostgresPortEnvironmentVariable, postgresPort.ToString()))
            : new EnvironmentScope(
                (AppHost.ScenarioEnvironmentVariable, AppHost.PostgresExtrasScenario),
                (AppHost.PostgresPortEnvironmentVariable, postgresPort.ToString()),
                (AppHost.ImageTagEnvironmentVariable, imageTag));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var postgresEndpoint = Assert.Single(
            Snapshot<EndpointAnnotation>(server.Annotations).Where(e => e.Name == "postgres"));
        Assert.Equal(postgresPort, postgresEndpoint.Port);

        await app.StartAsync(cts.Token);

        var healthCheckService = app.Services.GetRequiredService<HealthCheckService>();
        await WaitForHealthCheckAsync(healthCheckService, "documentdb_check", cts.Token);

        // The URI must point at whatever host port the endpoint actually resolved to. Note this
        // is NOT asserted to equal the requested port: DistributedApplicationTestingBuilder
        // reassigns fixed host ports so suites can run in parallel, so only the annotation above
        // reflects the request. A normal `dotnet run` does honour it (verified separately).
        var postgresConnectionString = await server.PostgresConnectionStringExpression.GetValueAsync(cts.Token);
        var allocatedPostgresPort = postgresEndpoint.AllocatedEndpoint!.Port;
        Assert.True(
            postgresConnectionString!.Contains($":{allocatedPostgresPort}/", StringComparison.Ordinal),
            $"Expected the PostgreSQL URI to use the allocated port {allocatedPostgresPort}, but it was '{postgresConnectionString}'.");

        // WithoutExtendedRum: asserting through PostgreSQL is the only way to see the effect of
        // DISABLE_EXTENDED_RUM. It keeps the access method out through 0.114.0; from 0.116.0 the
        // image installs it regardless.
        var version = Version.Parse(imageTag?.Split('-', 2)[1] ?? DocumentDBVersions.Latest);
        var accessMethods = await QueryPostgresAsync(
            postgresConnectionString!,
            "SELECT count(*) FROM pg_am WHERE amname = 'documentdb_extended_rum'",
            cts.Token);
        Assert.Equal(version >= new Version(0, 116, 0) ? 1L : 0L, Convert.ToInt64(accessMethods));

        if (expectedToastCompression is not null)
        {
            var toastCompression = await QueryPostgresAsync(
                postgresConnectionString!,
                "SHOW default_toast_compression",
                cts.Token);
            Assert.Equal(expectedToastCompression, Convert.ToString(toastCompression));
        }
    }

    [Theory]
    [Trait("Shard", "3")]
    [InlineData(ReleasedVersion, AppHost.ReservedUserName, "username 'pgadmin' uses reserved prefix 'pg'")]
    [InlineData(ReleasedVersion, "root", "username 'root' is reserved by PostgreSQL or DocumentDB")]
    [InlineData(DocumentDBVersions.V1_2_0, "root", "Username is reserved, use a different username.")]
    public async Task ReservedUserNameFailsAtStartup(string version, string userName, string expected)
    {
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.ReservedUserNameScenario),
            (AppHost.ImageTagEnvironmentVariable, $"pg17-{version}"));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);
        appHost.Configuration["Parameters:docdbuser"] = userName;
        await using var app = await appHost.BuildAsync(cts.Token);
        await app.StartAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));
        var containerId = await GetContainerIdAsync(app, server.Name, cts.Token);
        var logs = await WaitForContainerLogAsync(containerId, expected, cts.Token);
        Assert.Contains(expected, logs, StringComparison.Ordinal);
        await WaitForResourceFailureAsync(app, server.Name, cts.Token);
    }

    [Fact]
    [Trait("Shard", "3")]
    public async Task PostgresEndpointOnAnImageBelowTheFloorFailsAtStartup()
    {
        // The 0.112.0 floor for WithPostgresEndpoint, exercised through a real orchestrator run
        // rather than by publishing the event by hand. Nothing is pulled: the guard runs first.
        RequireDocker();

        using var cts = CreateEndToEndTimeoutSource();
        using var scenario = new EnvironmentScope(
            (AppHost.ScenarioEnvironmentVariable, AppHost.PostgresEndpointFloorScenario));

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cts.Token);

        var hostLog = new LogSink();
        appHost.Services.AddLogging(logging => logging.AddProvider(new LogSinkProvider(hostLog)));

        await using var app = await appHost.BuildAsync(cts.Token);

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var server = Assert.Single(Snapshot<DocumentDBServerResource>(appModel.Resources));

        try
        {
            await app.StartAsync(cts.Token);
        }
        catch (Exception ex)
        {
            hostLog.Append(ex.ToString());
        }

        await WaitForResourceFailureAsync(app, server.Name, cts.Token);

        var diagnostics = hostLog.ToString();
        Assert.Contains("pg17-0.111.0", diagnostics, StringComparison.Ordinal);
        Assert.Contains("0.112.0", diagnostics, StringComparison.Ordinal);
        Assert.Contains("WithPostgresEndpoint", diagnostics, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private const string OtelCollectorImage = "otel/opentelemetry-collector-contrib:0.130.1";

    /// <summary>
    /// Removes the containers and the user-defined network a collector-backed scenario created.
    /// <c>--volumes</c> matters: the DocumentDB image declares <c>/data</c> as a <c>VOLUME</c>, so
    /// a plain <c>rm</c> strands one anonymous volume per run.
    /// </summary>
    private static async Task RemoveDockerResourcesAsync(string networkName, params string[] containerNames)
    {
        foreach (var containerName in containerNames)
        {
            await RunDockerAsync("rm", "--force", "--volumes", containerName);
        }

        await RunDockerAsync("network", "rm", networkName);
    }

    private static async Task AssertVolumesRemovedAsync(string[] volumes)
    {
        foreach (var volume in volumes)
        {
            var (exitCode, _) = await RunDockerAsync("volume", "inspect", volume);
            Assert.True(
                exitCode != 0,
                $"Anonymous volume '{volume}' outlived the container it was created for.");
        }
    }

    private static async Task PullImageAsync(string image)
    {
        var (exitCode, output) = await RunDockerAsync(TimeSpan.FromMinutes(10), "pull", image);
        Assert.True(exitCode == 0, $"docker pull {image} failed with exit code {exitCode}: {output}");
    }

    /// <summary>
    /// Names of the volumes Docker created for a container, which for this image is the anonymous
    /// volume backing the declared <c>/data</c> mount point.
    /// </summary>
    private static async Task<string[]> GetContainerVolumeNamesAsync(string containerId)
    {
        var (exitCode, output) = await RunDockerAsync(
            "inspect", containerId, "--format", "{{range .Mounts}}{{println .Name}}{{end}}");

        Assert.Equal(0, exitCode);

        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private static string CreateOtelCollectorConfigurationFile(string outputPath)
    {
        Directory.CreateDirectory(outputPath);

        var configPath = Path.Combine(outputPath, "otel-collector.yaml");
        File.WriteAllText(configPath, """
            receivers:
              otlp:
                protocols:
                  grpc:
                    endpoint: 0.0.0.0:4317
            exporters:
              file:
                path: /var/lib/otel/metrics.json
            service:
              pipelines:
                metrics:
                  receivers: [otlp]
                  exporters: [file]
            """);

        return configPath;
    }

    private static async Task<string[]> GetContainerConfigListAsync(string containerId, string field)
    {
        var (exitCode, output) = await RunDockerAsync(
            "inspect", containerId, "--format", $"{{{{json .Config.{field}}}}}");

        Assert.Equal(0, exitCode);

        var parsed = JsonNode.Parse(output.Trim());

        return parsed is JsonArray array
            ? [.. array.Select(item => item!.GetValue<string>())]
            : [];
    }

    private static async Task<string> WaitForContainerLogAsync(
        string containerId,
        string expectedSubstring,
        CancellationToken cancellationToken) =>
        await WaitForContainerLogAsync(
            containerId,
            logs => logs.Contains(expectedSubstring, StringComparison.Ordinal),
            $"'{expectedSubstring}'",
            cancellationToken);

    private static async Task<string> WaitForContainerLogAsync(
        string containerId,
        Regex expectedPattern,
        CancellationToken cancellationToken) =>
        await WaitForContainerLogAsync(
            containerId,
            expectedPattern.IsMatch,
            $"pattern '{expectedPattern}'",
            cancellationToken);

    private static async Task<string> WaitForContainerLogAsync(
        string containerId,
        Func<string, bool> predicate,
        string expectation,
        CancellationToken cancellationToken)
    {
        var logs = string.Empty;

        for (var attempt = 0; attempt < 60; attempt++)
        {
            logs = NormalizeContainerLogs(await GetContainerLogsAsync(containerId));

            if (predicate(logs))
            {
                return logs;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException(
            $"Container '{containerId}' did not log {expectation} before the timeout. " +
            $"Last logs:{Environment.NewLine}{logs}");
    }

    internal static async Task<DistributedApplication> BuildAndStartAsync(CancellationToken cancellationToken)
    {
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<AppHost>(cancellationToken);
        var app = await appHost.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);
        return app;
    }

    private static string ReleasedTag(int postgresVersion) => $"pg{postgresVersion}-{ReleasedVersion}";

    internal static async Task WaitForDocumentAsync(
        IMongoDatabase database,
        string collectionName,
        string id,
        CancellationToken cancellationToken)
    {
        var collection = database.GetCollection<BsonDocument>(collectionName);

        for (var attempt = 0; attempt < 60; attempt++)
        {
            var document = await collection
                .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
                .SingleOrDefaultAsync(cancellationToken);
            if (document is not null)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException(
            $"Document '{id}' was not created in collection '{collectionName}' before the timeout.");
    }

    /// <summary>
    /// Reads the collector's file-exporter output (one OTLP JSON batch per line) and returns each
    /// metric exported under the given service identity, mapped to its OTLP data type.
    /// </summary>
    private static Dictionary<string, string> ReadExportedMetrics(string exportedLines, string serviceName, string serviceVersion)
    {
        var metrics = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var line in exportedLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var resourceMetrics in JsonNode.Parse(line)!["resourceMetrics"]!.AsArray())
            {
                var attributes = resourceMetrics!["resource"]?["attributes"]?.AsArray() ?? [];
                string? Attribute(string key) => attributes
                    .FirstOrDefault(attribute => attribute!["key"]!.GetValue<string>() == key)?["value"]?["stringValue"]?.GetValue<string>();

                if (Attribute("service.name") != serviceName || Attribute("service.version") != serviceVersion)
                {
                    continue;
                }

                foreach (var scopeMetrics in resourceMetrics["scopeMetrics"]!.AsArray())
                {
                    foreach (var metric in scopeMetrics!["metrics"]!.AsArray())
                    {
                        metrics[metric!["name"]!.GetValue<string>()] = metric.AsObject()
                            .Select(property => property.Key)
                            .First(key => key is "sum" or "gauge" or "histogram" or "exponentialHistogram" or "summary");
                    }
                }
            }
        }

        return metrics;
    }

    internal static async Task<string> WaitForFileContainingAsync(
        string path,
        string expectedSubstring,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (File.Exists(path))
            {
                var content = await File.ReadAllTextAsync(path, cancellationToken);
                if (content.Contains(expectedSubstring, StringComparison.Ordinal))
                {
                    return content;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException(
            $"File '{path}' did not contain '{expectedSubstring}' before the timeout.");
    }

    private static async Task WaitForResourceFailureAsync(
        DistributedApplication app,
        string resourceName,
        CancellationToken cancellationToken)
    {
        var notifications = app.Services.GetRequiredService<ResourceNotificationService>();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));

        try
        {
            await foreach (var resourceEvent in notifications.WatchAsync(timeout.Token))
            {
                if (!string.Equals(resourceEvent.Resource.Name, resourceName, StringComparison.Ordinal))
                {
                    continue;
                }

                var stateText = resourceEvent.Snapshot.State?.Text;
                if (string.Equals(stateText, KnownResourceStates.FailedToStart, StringComparison.Ordinal) ||
                    ((string.Equals(stateText, KnownResourceStates.Exited, StringComparison.Ordinal) ||
                      string.Equals(stateText, KnownResourceStates.Finished, StringComparison.Ordinal)) &&
                     resourceEvent.Snapshot.ExitCode is { } exitCode &&
                     exitCode != 0))
                {
                    return;
                }
            }

            throw new InvalidOperationException(
                $"Resource '{resourceName}' stopped reporting state before a failure was observed.");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Resource '{resourceName}' never reported a failed state.");
        }
    }

    internal static async Task<object?> QueryPostgresAsync(string postgresqlUri, string sql, CancellationToken cancellationToken)
    {
        // Npgsql does not parse postgresql:// URIs; convert to key/value form.
        var uri = new Uri(postgresqlUri);
        var userInfo = uri.UserInfo.Split(':', 2);
        var database = uri.AbsolutePath.TrimStart('/');

        var keyValue = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port,
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
            Database = string.IsNullOrEmpty(database) ? "postgres" : database,
            Timeout = 5,
            CommandTimeout = 5,
        }.ConnectionString;

        Exception? lastException = null;

        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                await using var connection = new NpgsqlConnection(keyValue);
                await connection.OpenAsync(cancellationToken);

                await using var command = new NpgsqlCommand(sql, connection);
                return await command.ExecuteScalarAsync(cancellationToken);
            }
            catch (NpgsqlException ex)
            {
                lastException = ex;
            }
            catch (SocketException ex)
            {
                lastException = ex;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException("PostgreSQL did not become reachable in time.", lastException);
    }

    private static int GetAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // The container may still hold handles on Windows; a temp directory is acceptable leakage.
        }
        catch (UnauthorizedAccessException)
        {
            // Files written by the container as root.
        }
    }
}
