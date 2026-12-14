using System.Collections.Concurrent;
using System.Net;
using MetWorks.Constants;
using MetWorks.EventRelay;
using MetWorks.Ingest.SQLite.Shipping;
using MetWorks.Ingest.Transformer.Tests.Fakes;
using MetWorks.Interfaces;
using MetWorks.Persistence.StreamShipping;
using MetWorks.ServiceFoundation;
using Xunit;

namespace MetWorks.Ingest.Transformer.Tests;

public sealed class StandardStreamShippingOrchestratorTests
{
    [Fact]
    public async Task CurrentMetadataGenerationAppliesAcknowledgement()
    {
        var logger = new RecordingLogger();
        var repository = new ShippingRepository(missingFirstGeneration: false);
        var handler = new AckHandler();
        using var httpClient = new HttpClient(handler);
        await using var orchestrator = new StandardStreamShippingOrchestrator();
        await orchestrator.InitializeAsync(logger, CreateSettings(), new EventRelayBasic(), new Identifier(), new GenericShippingRepository(repository),
            repository, httpClient, CancellationToken.None, new ProvenanceTracker());

        var acknowledgement = await repository.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await repository.NextCycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("generation-1", 7L, 5L), acknowledgement);
        Assert.True(await repository.AcknowledgementResult.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((7L, 5L), repository.AppliedProgress);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(1, repository.AcknowledgementCount);
        Assert.Equal(0, repository.ProgressUpdateCount);
        Assert.Empty(logger.Warnings);
        Assert.Empty(logger.Errors);
    }

    [Fact]
    public async Task MetadataGenerationChangedDuringUploadRejectsAcknowledgementAndPreservesProgress()
    {
        var logger = new RecordingLogger();
        var repository = new ShippingRepository(missingFirstGeneration: false);
        var handler = new AckHandler(() => repository.ChangeGeneration("generation-2"));
        using var httpClient = new HttpClient(handler);
        await using var orchestrator = new StandardStreamShippingOrchestrator();
        await orchestrator.InitializeAsync(logger, CreateSettings(), new EventRelayBasic(), new Identifier(), new GenericShippingRepository(repository),
            repository, httpClient, CancellationToken.None, new ProvenanceTracker());

        await logger.WarningReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await repository.NextCycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("generation-1", 7L, 5L), await repository.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(await repository.AcknowledgementResult.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((3L, 2L), repository.AppliedProgress);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(1, repository.AcknowledgementCount);
        Assert.Equal(0, repository.ProgressUpdateCount);
        Assert.Contains(logger.Warnings, message => message.Contains("changed while a batch was in flight") && message.Contains("acknowledgement was not applied"));
        Assert.Empty(logger.Errors);
    }

    [Fact]
    public async Task MissingMetadataGenerationWarnsWithoutShippingAndRetriesNextCycle()
    {
        var logger = new RecordingLogger();
        var repository = new ShippingRepository();
        var handler = new AckHandler();
        using var httpClient = new HttpClient(handler);
        await using var orchestrator = new StandardStreamShippingOrchestrator();
        await orchestrator.InitializeAsync(logger, CreateSettings(), new EventRelayBasic(), new Identifier(), new GenericShippingRepository(repository),
            repository, httpClient, CancellationToken.None, new ProvenanceTracker());

        await logger.WarningReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(logger.Warnings, message => message.Contains("generation was unavailable") && message.Contains("retrying on the next cycle"));
        Assert.Empty(logger.Errors);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(0, repository.AcknowledgementCount);
        Assert.Equal(0, repository.ProgressUpdateCount);

        repository.AllowRetry.TrySetResult();
        var acknowledgement = await repository.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await repository.NextCycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("generation-1", 7L, 5L), acknowledgement);
        Assert.True(await repository.AcknowledgementResult.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((7L, 5L), repository.AppliedProgress);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(1, repository.AcknowledgementCount);
        Assert.Equal(0, repository.ProgressUpdateCount);
    }

    static InMemorySettingRepository CreateSettings() => new(new Dictionary<string, string>
    {
        [LookupDictionaries.StreamShippingGroupSettingsDefinition.BuildPath(SettingConstants.StreamShipping_enabled)] = "true",
        [LookupDictionaries.StreamShippingGroupSettingsDefinition.BuildPath(SettingConstants.StreamShipping_endpointUrl)] = "https://example.test/ingest",
        [LookupDictionaries.StreamShippingGroupSettingsDefinition.BuildPath(SettingConstants.StreamShipping_shipIntervalSeconds)] = "1"
    });

    sealed class GenericShippingRepository(ShippingRepository repository) : IStreamShippingRepository
    {
        public Task<ShipperStateSnapshot?> TryGetStateAsync(string table, CancellationToken cancellationToken) =>
            repository.TryGetStateAsync(table, cancellationToken);

        public Task<IReadOnlyList<StandardReadingRow>> ReadStandardReadingsBatchAsync(
            string table, string installationId, long lastAckedRowId, int maxRows, CancellationToken cancellationToken) =>
            repository.ReadStandardReadingsBatchAsync(table, installationId, lastAckedRowId, maxRows, cancellationToken);

        public Task UpsertShippingProgressAsync(string table, long? lastShippedRowId, long? lastAckedRowId,
            CancellationToken cancellationToken) =>
            repository.UpsertShippingProgressAsync(table, lastShippedRowId, lastAckedRowId, cancellationToken);
    }

    sealed class ShippingRepository(bool missingFirstGeneration = true) : IStationMetadataShippingRepository
    {
        int _preparations;
        int _acknowledgements;
        int _progressUpdates;
        long _shipped = 3;
        long _acked = 2;
        string _generation = "generation-1";
        readonly TaskCompletionSource _holdNextCycle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextCycleStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(string Generation, long Shipped, long Acked)> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AcknowledgementResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AcknowledgementCount => Volatile.Read(ref _acknowledgements);
        public int ProgressUpdateCount => Volatile.Read(ref _progressUpdates);
        public (long Shipped, long Acked) AppliedProgress => (Interlocked.Read(ref _shipped), Interlocked.Read(ref _acked));

        public void ChangeGeneration(string generation) => Volatile.Write(ref _generation, generation);

        public async Task<StationMetadataShippingPreparation?> PrepareStationMetadataShippingAsync(CancellationToken cancellationToken)
        {
            var preparation = Interlocked.Increment(ref _preparations);
            if (preparation > (missingFirstGeneration ? 2 : 1))
            {
                NextCycleStarted.TrySetResult();
                await _holdNextCycle.Task.WaitAsync(cancellationToken);
            }

            if (missingFirstGeneration)
            {
                if (preparation == 1)
                    return null;

                await AllowRetry.Task.WaitAsync(cancellationToken);
            }

            return new StationMetadataShippingPreparation(Volatile.Read(ref _generation));
        }

        public Task<ShipperStateSnapshot?> TryGetStateAsync(string table, CancellationToken cancellationToken) =>
            Task.FromResult<ShipperStateSnapshot?>(table == "station_metadata"
                ? new ShipperStateSnapshot("test-installation", table, Interlocked.Read(ref _shipped), Interlocked.Read(ref _acked), null, 0, null)
                : null);

        public Task<IReadOnlyList<StandardReadingRow>> ReadStandardReadingsBatchAsync(
            string table, string installationId, long lastAckedRowId, int maxRows, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StandardReadingRow>>(table == "station_metadata"
                ? [new StandardReadingRow(7, "row-1", 123, "{}")]
                : []);

        public Task<bool> TryAcknowledgeStationMetadataShippingAsync(
            StationMetadataShippingAcknowledgment acknowledgement, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(acknowledgement);
            ArgumentException.ThrowIfNullOrWhiteSpace(acknowledgement.Generation);
            if (acknowledgement.LastShippedRowId <= 0)
                throw new ArgumentOutOfRangeException(nameof(acknowledgement.LastShippedRowId));
            if (acknowledgement.LastAckedRowId <= 0 || acknowledgement.LastAckedRowId > acknowledgement.LastShippedRowId)
                throw new ArgumentOutOfRangeException(nameof(acknowledgement.LastAckedRowId));

            Interlocked.Increment(ref _acknowledgements);
            var applied = acknowledgement.Generation == Volatile.Read(ref _generation);
            if (applied)
            {
                Interlocked.Exchange(ref _shipped, acknowledgement.LastShippedRowId);
                Interlocked.Exchange(ref _acked, acknowledgement.LastAckedRowId);
            }
            Acknowledged.TrySetResult((acknowledgement.Generation, acknowledgement.LastShippedRowId, acknowledgement.LastAckedRowId));
            AcknowledgementResult.TrySetResult(applied);
            return Task.FromResult(applied);
        }

        public Task UpsertShippingProgressAsync(string table, long? lastShippedRowId, long? lastAckedRowId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _progressUpdates);
            if (lastShippedRowId is long shipped)
                Interlocked.Exchange(ref _shipped, shipped);
            if (lastAckedRowId is long acked)
                Interlocked.Exchange(ref _acked, acked);
            return Task.CompletedTask;
        }
    }

    sealed class AckHandler(Action? onSend = null) : HttpMessageHandler
    {
        int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            onSend?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ackedUpToRowId\":5}")
            });
        }
    }

    sealed class Identifier : IInstanceIdentifier
    {
        public string InstallationId => "test-installation";
        public string GetOrCreateInstallationId() => InstallationId;
        public string CreateNewInstallationId() => InstallationId;
        public bool SetInstallationId(string installationId) => false;
        public bool ResetInstallationId() => false;
    }

    sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ConcurrentQueue<string> Errors { get; } = new();
        public TaskCompletionSource WarningReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Information(string message) { }
        public void Warning(string message)
        {
            Warnings.Enqueue(message);
            WarningReceived.TrySetResult();
        }
        public void Warning(string message, Exception exception) => Warning(message);
        public void Error(string message, Exception exception) => Errors.Enqueue(message);
        public void Error(string message) => Errors.Enqueue(message);
        public void Debug(string message) { }
        public void Trace(string message) { }
        public Exception LogExceptionAndReturn(Exception exception) => exception;
        public Exception LogExceptionAndReturn(Exception exception, string message) => exception;
        public ILogger ForContext(string contextName, object? value) => this;
        public ILogger ForContext(Type sourceType) => this;
    }
}
