using System.Text.Json;
using MetWorks.Data.Sqlite;
using MetWorks.EventRelay;
using MetWorks.Ingest.SQLite;
using MetWorks.Ingest.Transformer.Tests.Fakes;
using MetWorks.Interfaces;
using MetWorks.Persistence.StationMetadata;
using MetWorks.Persistence.StreamShipping;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MetWorks.Ingest.Transformer.Tests;

public sealed class StationMetadataSchemaRecoveryTests
{
    const string InstallationId = "a1234567-1234-4234-8234-123456789abc";
    static readonly CancellationToken Token = CancellationToken.None;

    static StationMetadataShippingAcknowledgment Acknowledgement(
        StationMetadataShippingPreparation preparation, long shipped, long acked) =>
        new(preparation.Generation, shipped, acked);

    [Fact]
    public async Task DatabaseOpensSessionWithoutExplicitProviderInitialization()
    {
        var options = new SqliteDatabaseOptions();
        await options.InitializeAsync("Data Source=:memory:", null, null, Token);
        var database = new SqliteDatabase();
        await database.InitializeAsync(new RecordingLogger(), options, Token);

        await using var session = await database.OpenSessionAsync(Token);
        Assert.Equal(1L, await session.ScalarAsync<long>("SELECT 1;", null, Token));
    }

    [Fact]
    public async Task ReadinessMaintainsSingletonAcrossMigrationAndRecreation()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.EnsureMetadataReadyAsync();
        var fresh = await fixture.GetGenerationAsync();
        Assert.True(Guid.TryParse(fresh.Generation, out _));
        Assert.Equal(0, fresh.Legacy);

        await fixture.EnsureMetadataReadyAsync();
        Assert.Equal(fresh, await fixture.GetGenerationAsync());

        await fixture.ExecuteAsync("DROP TABLE station_metadata_generation;");
        await fixture.EnsureMetadataReadyAsync();
        var migrated = await fixture.GetGenerationAsync();
        Assert.True(Guid.TryParse(migrated.Generation, out _));
        Assert.NotEqual(fresh.Generation, migrated.Generation);
        Assert.Equal(1, migrated.Legacy);

        await fixture.EnsureMetadataReadyAsync();
        Assert.Equal(migrated, await fixture.GetGenerationAsync());

        await fixture.ExecuteAsync("DROP TABLE station_metadata;");
        await fixture.EnsureMetadataReadyAsync();
        var recreated = await fixture.GetGenerationAsync();
        Assert.NotEqual(migrated.Generation, recreated.Generation);
        Assert.Equal(0, recreated.Legacy);
        await fixture.EnsureMetadataReadyAsync();
        Assert.Equal(recreated, await fixture.GetGenerationAsync());
    }

    [Fact]
    public async Task FirstShippingPreparationCapturesFreshGenerationAndResetsExistingWatermarks()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        await fixture.Shipper.UpsertShippingProgressAsync("station_metadata", 100, 80, Token);
        await fixture.Shipper.UpsertShippingProgressAsync("observations", 200, 150, Token);
        var tableGeneration = await fixture.GetGenerationAsync();
        Assert.Equal(0, tableGeneration.Legacy);
        Assert.Null(await fixture.GetRecordedGenerationAsync());

        var preparation = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);

        Assert.NotNull(preparation);
        Assert.Equal(tableGeneration.Generation, preparation.Generation);
        Assert.Equal(preparation.Generation, await fixture.GetRecordedGenerationAsync());
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(0, state.LastShippedRowId);
        Assert.Equal(0, state.LastAckedRowId);
        var otherState = await fixture.Shipper.TryGetStateAsync("observations", Token);
        Assert.NotNull(otherState);
        Assert.Equal(200, otherState.LastShippedRowId);
        Assert.Equal(150, otherState.LastAckedRowId);

        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(preparation, 10, 8), Token));
        Assert.Equal(preparation, await fixture.Shipper.PrepareStationMetadataShippingAsync(Token));
        state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(10, state.LastShippedRowId);
        Assert.Equal(8, state.LastAckedRowId);
    }

    [Fact]
    public async Task ShippingRepairsMissingSingletonAndPreservesLegacyWatermark()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        await fixture.ExecuteAsync("DELETE FROM station_metadata_generation WHERE id = 1;");
        await fixture.Shipper.UpsertShippingProgressAsync("station_metadata", 100, 100, Token);

        var generation = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        var row = await fixture.GetGenerationAsync();
        Assert.NotNull(generation);
        Assert.True(Guid.TryParse(generation.Generation, out _));
        Assert.Equal(generation.Generation, row.Generation);
        Assert.Equal(1, row.Legacy);
        Assert.Equal(100, (await fixture.Shipper.TryGetStateAsync("station_metadata", Token))!.LastAckedRowId);
        Assert.Equal(generation, await fixture.Shipper.PrepareStationMetadataShippingAsync(Token));
    }

    [Fact]
    public async Task MissingSingletonAfterPriorShippingResetsWatermarkAndRejectsOldAcknowledgements()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        var previous = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(previous);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(previous, 100, 80), Token));
        Assert.Equal(previous.Generation, await fixture.GetRecordedGenerationAsync());
        await fixture.ExecuteAsync("DELETE FROM station_metadata_generation WHERE id = 1;");

        var current = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(current);
        Assert.NotEqual(previous, current);
        Assert.Equal(1, (await fixture.GetGenerationAsync()).Legacy);
        Assert.Equal(current.Generation, await fixture.GetRecordedGenerationAsync());
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(0, state.LastShippedRowId);
        Assert.Equal(0, state.LastAckedRowId);
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(previous, 101, 101), Token));
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(current, 1, 1), Token));
    }

    [Fact]
    public async Task MissingTableReadFailsAndCreatesSchemaForNextRead()
    {
        await using var fixture = await Fixture.CreateAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));

        Assert.Contains("no such table", exception.InnerException!.Message);
        Assert.Contains(fixture.Logger.InformationMessages, message => message.Contains("schema creation succeeded"));
        Assert.Empty(await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));

        await fixture.Metadata.InsertAsync(NewRow("one"), Token);
        var rows = await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token);
        Assert.Equal("one", Assert.Single(rows).Id);
    }

    [Fact]
    public async Task DroppedTableReadFailsAndRecreatesSchemaAfterPriorSuccess()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        Assert.Single(await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));
        await fixture.ExecuteAsync("DROP TABLE station_metadata;");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));
        Assert.Contains("no such table", exception.InnerException!.Message);
        Assert.Contains(fixture.Logger.InformationMessages, message => message.Contains("schema creation succeeded"));
        Assert.Empty(await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));
    }

    [Fact]
    public async Task RecreatedTableResetsWatermarkAndRejectsOldAcknowledgements()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        var oldGeneration = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(oldGeneration);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(oldGeneration, 100, 100), Token));
        await fixture.ExecuteAsync("DROP TABLE station_metadata;");
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(oldGeneration, 101, 101), Token));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 100, 10, Token));
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(oldGeneration, 101, 101), Token));
        var newGeneration = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(newGeneration);
        Assert.NotEqual(oldGeneration, newGeneration);
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.Equal(0, state!.LastAckedRowId);
        Assert.Contains(fixture.Logger.WarningMessages, message => message.Contains("shipping progress was reset"));
        await fixture.Metadata.InsertAsync(NewRow("after"), Token);
        var rows = await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, state.LastAckedRowId ?? 0, 10, Token);
        Assert.Equal("after", Assert.Single(rows).Id);
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(oldGeneration, 101, 101), Token));
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(newGeneration, rows[0].RowId, rows[0].RowId), Token));
        Assert.Equal(rows[0].RowId, (await fixture.Shipper.TryGetStateAsync("station_metadata", Token))!.LastAckedRowId);
    }

    [Fact]
    public async Task ExistingTableMigrationPreservesShippingWatermark()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        await fixture.ExecuteAsync("DROP TABLE station_metadata_generation;");
        await fixture.Shipper.UpsertShippingProgressAsync("station_metadata", 100, 80, Token);
        Assert.Null(await fixture.GetRecordedGenerationAsync());

        var generation = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(generation);
        var tableGeneration = await fixture.GetGenerationAsync();
        Assert.Equal(1, tableGeneration.Legacy);
        Assert.Equal(tableGeneration.Generation, generation.Generation);
        Assert.Equal(generation.Generation, await fixture.GetRecordedGenerationAsync());
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(100, state.LastShippedRowId);
        Assert.Equal(80, state.LastAckedRowId);
        Assert.Equal(generation, await fixture.Shipper.PrepareStationMetadataShippingAsync(Token));
        state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(100, state.LastShippedRowId);
        Assert.Equal(80, state.LastAckedRowId);
    }

    [Fact]
    public async Task AcknowledgementsRequireBothCurrentAndRecordedGenerationsToMatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        var previous = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(previous);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(previous, 100, 80), Token));

        const string replacementGeneration = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        await fixture.ExecuteAsync($"UPDATE [station_metadata_generation] SET [generation] = '{replacementGeneration}' WHERE [id] = 1;");
        var replacement = new StationMetadataShippingPreparation(replacementGeneration);
        Assert.Equal(previous.Generation, await fixture.GetRecordedGenerationAsync());
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(previous, 101, 81), Token));
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(replacement, 102, 82), Token));
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(100, state.LastShippedRowId);
        Assert.Equal(80, state.LastAckedRowId);

        Assert.Equal(replacement, await fixture.Shipper.PrepareStationMetadataShippingAsync(Token));
        Assert.Equal(replacementGeneration, await fixture.GetRecordedGenerationAsync());
        Assert.False(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(previous, 103, 83), Token));
        state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(0, state.LastShippedRowId);
        Assert.Equal(0, state.LastAckedRowId);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(replacement, 3, 2), Token));
        state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(3, state.LastShippedRowId);
        Assert.Equal(2, state.LastAckedRowId);
    }

    [Fact]
    public async Task AcknowledgementsCannotAdvanceBeyondBatchOrMoveProgressBackwards()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        var generation = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(generation);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(generation, 10, 10), Token));
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(generation, 5, 5), Token));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Acknowledgement(generation, shipped: 10, acked: 11));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(null!, Token));
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.NotNull(state);
        Assert.Equal(10, state.LastShippedRowId);
        Assert.Equal(10, state.LastAckedRowId);
    }

    [Theory]
    [InlineData(0, 1, "lastShippedRowId")]
    [InlineData(-1, 1, "lastShippedRowId")]
    [InlineData(1, 0, "lastAckedRowId")]
    [InlineData(1, -1, "lastAckedRowId")]
    [InlineData(1, 2, "lastAckedRowId")]
    public void InvalidAcknowledgementRowIdsThrow(long shipped, long acked, string parameterName)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new StationMetadataShippingAcknowledgment("generation", shipped, acked));
        Assert.Equal(parameterName, exception.ParamName);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public void ValidAcknowledgementPreservesValues(long shipped, long acked)
    {
        var acknowledgement = new StationMetadataShippingAcknowledgment("generation", shipped, acked);

        Assert.Equal("generation", acknowledgement.Generation);
        Assert.Equal(shipped, acknowledgement.LastShippedRowId);
        Assert.Equal(acked, acknowledgement.LastAckedRowId);
        Assert.Equal(acknowledgement, acknowledgement with { });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void InvalidAcknowledgementGenerationThrows(string? generation)
    {
        if (generation is null)
            Assert.Throws<ArgumentNullException>(
                () => new StationMetadataShippingAcknowledgment(generation!, 1, 1));
        else
            Assert.Throws<ArgumentException>(
                () => new StationMetadataShippingAcknowledgment(generation, 1, 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\t\r\n")]
    public void InvalidPreparationGenerationThrowsOnConstructionAndCopy(string? generation)
    {
        var preparation = new StationMetadataShippingPreparation("generation");

        if (generation is null)
        {
            Assert.Throws<ArgumentNullException>(() => new StationMetadataShippingPreparation(generation!));
            Assert.Throws<ArgumentNullException>(() => preparation with { Generation = generation! });
        }
        else
        {
            Assert.Throws<ArgumentException>(() => new StationMetadataShippingPreparation(generation));
            Assert.Throws<ArgumentException>(() => preparation with { Generation = generation });
        }
    }

    [Fact]
    public void ValidPreparationPreservesPositionalRecordBehavior()
    {
        var preparation = new StationMetadataShippingPreparation(Generation: "generation");
        preparation.Deconstruct(out var generation);
        var updated = preparation with { Generation = "next" };

        Assert.Equal("generation", generation);
        Assert.Equal(preparation, preparation with { });
        Assert.Equal(new StationMetadataShippingPreparation("next"), updated);
        Assert.Equal("generation", preparation.Generation);
    }

    [Fact]
    public async Task FirstInsertAfterRestartRecreatesTableAndResetsWatermarkBeforeShipping()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        var oldGeneration = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotNull(oldGeneration);
        Assert.True(await fixture.Shipper.TryAcknowledgeStationMetadataShippingAsync(Acknowledgement(oldGeneration, 100, 100), Token));
        await fixture.ExecuteAsync("DROP TABLE station_metadata;");

        await fixture.InsertAfterRestartAsync(NewRow("after"));
        var generation = await fixture.Shipper.PrepareStationMetadataShippingAsync(Token);
        Assert.NotEqual(oldGeneration, generation);
        var state = await fixture.Shipper.TryGetStateAsync("station_metadata", Token);
        Assert.Equal(0, state!.LastAckedRowId);
        Assert.Contains(fixture.Logger.WarningMessages, message => message.Contains("shipping progress was reset"));
        var rows = await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, state.LastAckedRowId ?? 0, 10, Token);
        Assert.Equal("after", Assert.Single(rows).Id);
    }

    [Fact]
    public async Task DroppedTableInsertFailsAndRecreatesSchemaForNextInsert()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Metadata.InsertAsync(NewRow("before"), Token);
        await fixture.ExecuteAsync("DROP TABLE station_metadata;");

        await Assert.ThrowsAsync<SqliteException>(() => fixture.Metadata.InsertAsync(NewRow("failed"), Token));
        Assert.Contains(fixture.Logger.InformationMessages, message => message.Contains("schema creation succeeded"));
        await fixture.Metadata.InsertAsync(NewRow("after"), Token);
        var rows = await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token);
        Assert.Equal("after", Assert.Single(rows).Id);
    }

    [Fact]
    public async Task IngestorLogsFailedSnapshotAndPersistsNextSnapshotAfterRecovery()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ingestor = new StationMetadataIngestor();
        await ingestor.InitializeAsync(fixture.Logger, new InMemorySettingRepository(), new EventRelayBasic(),
            new Identifier(), fixture.Metadata, Token);
        try
        {
            var snapshot = new StationMetadata(1, "station", null, null, null, null, null, DateTimeOffset.UtcNow);
            await ingestor.PersistAsync(snapshot, Token);
            await fixture.ExecuteAsync("DROP TABLE station_metadata;");

            await ingestor.PersistAsync(snapshot with { StationName = "failed" }, Token);
            Assert.Contains(fixture.Logger.Errors, error =>
                error.Message.Contains("Error persisting station metadata") && error.Exception is SqliteException);
            Assert.Contains(fixture.Logger.InformationMessages, message => message.Contains("schema creation succeeded"));

            await ingestor.PersistAsync(snapshot with { StationName = "after" }, Token);
            var rows = await fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token);
            using var json = JsonDocument.Parse(Assert.Single(rows).JsonDocumentOriginal);
            Assert.Equal("after", json.RootElement.GetProperty("StationName").GetString());
        }
        finally
        {
            await ingestor.DisposeAsync();
        }
    }

    [Fact]
    public async Task RecoveryFailureIsLoggedWithoutReplacingOriginalReadFailure()
    {
        await using var fixture = await Fixture.CreateAsync(failRecovery: true);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));

        Assert.Contains("no such table", exception.InnerException!.Message);
        Assert.Contains(fixture.Logger.Errors, error => error.Exception?.Message == "recovery failed");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));
        Assert.Equal(2, fixture.Logger.Errors.Count(error => error.Exception?.Message == "recovery failed"));
    }

    [Fact]
    public async Task ExistingTableReadErrorDoesNotAttemptSchemaCreation()
    {
        await using var fixture = await Fixture.CreateAsync(failRecovery: true);
        await fixture.ExecuteAsync("CREATE TABLE station_metadata (id TEXT);");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Shipper.ReadStandardReadingsBatchAsync("station_metadata", InstallationId, 0, 10, Token));
        Assert.Contains("no such column", exception.InnerException!.Message);
        Assert.DoesNotContain(fixture.Logger.Errors, error => error.Exception?.Message == "recovery failed");
    }

    static StationMetadataInsertRow NewRow(string id) =>
        new(id, DateTime.UtcNow, 1, null, null, null, null, null, "{}", InstallationId);

    sealed class Fixture : IAsyncDisposable
    {
        readonly SqliteConnection _anchor;
        readonly SqliteDatabase _database;

        Fixture(SqliteConnection anchor, SqliteDatabase database, RecordingLogger logger,
            StreamShippingRepository shipper, StationMetadataRepository metadata)
        {
            _anchor = anchor;
            _database = database;
            Logger = logger;
            Shipper = shipper;
            Metadata = metadata;
        }

        public RecordingLogger Logger { get; }
        public StreamShippingRepository Shipper { get; }
        public StationMetadataRepository Metadata { get; }

        public static async Task<Fixture> CreateAsync(bool failRecovery = false)
        {
            var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync(Token);
            var logger = new RecordingLogger();
            var options = new SqliteDatabaseOptions();
            await options.InitializeAsync(connectionString, null, null, Token);
            var database = new SqliteDatabase();
            await database.InitializeAsync(logger, options, Token);
            var metadataReadiness = new StationMetadataDatabaseReadiness();
            await metadataReadiness.InitializeAsync(database, Token);
            var shipReadiness = new StreamShippingDatabaseReadiness();
            await shipReadiness.InitializeAsync(database, Token);
            var shipper = new StreamShippingRepository();
            await shipper.InitializeAsync(logger, database, new Identifier(), shipReadiness,
                failRecovery ? new FailingReadiness() : metadataReadiness, Token);
            var metadata = new StationMetadataRepository();
            await metadata.InitializeAsync(database, metadataReadiness, logger, Token);
            return new Fixture(anchor, database, logger, shipper, metadata);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var session = await _database.OpenSessionAsync(Token);
            await session.ExecuteAsync(sql, null, Token);
        }

        public async Task EnsureMetadataReadyAsync()
        {
            var readiness = new StationMetadataDatabaseReadiness();
            await readiness.InitializeAsync(_database, Token);
            await readiness.EnsureReadyAsync(Token);
        }

        public async Task<(string Generation, long Legacy)> GetGenerationAsync()
        {
            await using var session = await _database.OpenSessionAsync(Token);
            var rows = await session.QueryAsync(
                "SELECT [generation], [legacy] FROM [station_metadata_generation] WHERE [id] = 1;",
                null,
                row =>
                {
                    Assert.True(row.TryGetString("generation", out var generation));
                    Assert.True(row.TryGetInt64("legacy", out var legacy));
                    return (Generation: generation!, Legacy: legacy);
                }, Token);
            return Assert.Single(rows);
        }

        public async Task<string?> GetRecordedGenerationAsync()
        {
            await using var session = await _database.OpenSessionAsync(Token);
            return await session.ScalarAsync<string>(
                "SELECT [generation] FROM [station_metadata_shipper_generation] WHERE [installation_id] = $installation_id;",
                [new DbParam("$installation_id", InstallationId)], Token);
        }

        public async Task InsertAfterRestartAsync(StationMetadataInsertRow row)
        {
            var readiness = new StationMetadataDatabaseReadiness();
            await readiness.InitializeAsync(_database, Token);
            var repository = new StationMetadataRepository();
            await repository.InitializeAsync(_database, readiness, Logger, Token);
            await repository.InsertAsync(row, Token);
        }

        public ValueTask DisposeAsync() => _anchor.DisposeAsync();
    }

    sealed class FailingReadiness : IStationMetadataDatabaseReadiness
    {
        public Task EnsureReadyAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("recovery failed"));
    }

    sealed class Identifier : IInstanceIdentifier
    {
        public string InstallationId => StationMetadataSchemaRecoveryTests.InstallationId;
        public string GetOrCreateInstallationId() => InstallationId;
        public string CreateNewInstallationId() => InstallationId;
        public bool SetInstallationId(string installationId) => false;
        public bool ResetInstallationId() => false;
    }

    sealed class RecordingLogger : ILogger
    {
        public List<string> InformationMessages { get; } = [];
        public List<string> WarningMessages { get; } = [];
        public List<(string Message, Exception? Exception)> Errors { get; } = [];
        public void Information(string message) => InformationMessages.Add(message);
        public void Warning(string message) => WarningMessages.Add(message);
        public void Warning(string message, Exception exception) => WarningMessages.Add(message);
        public void Error(string message, Exception exception) => Errors.Add((message, exception));
        public void Error(string message) => Errors.Add((message, null));
        public void Debug(string message) { }
        public void Trace(string message) { }
        public Exception LogExceptionAndReturn(Exception exception) => exception;
        public Exception LogExceptionAndReturn(Exception exception, string message) => exception;
        public ILogger ForContext(string contextName, object? value) => this;
        public ILogger ForContext(Type sourceType) => this;
    }
}
