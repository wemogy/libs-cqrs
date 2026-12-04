using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Wemogy.Core.Json;
using Wemogy.CQRS.Common.ValueObjects;
using Wemogy.CQRS.Extensions.AzureServiceBus.Processors;
using Wemogy.CQRS.Extensions.AzureServiceBus.UnitTests.Testing.Commands.PrintContext;
using Wemogy.CQRS.UnitTests.TestApplication;
using Xunit;

namespace Wemogy.CQRS.Extensions.AzureServiceBus.UnitTests.Processors;

/// <summary>
/// The processors record every message they handle on <c>messaging.process.duration</c>. The tests call
/// <c>HandleMessageAsync</c> directly with a receiver that only names its namespace and queue, so they need no
/// Service Bus: creating a client and a processor does not connect until processing starts.
/// </summary>
public sealed class CommandMessageMetricsTests : IAsyncDisposable
{
    private const string Namespace = "metrics-test.servicebus.windows.net";

    private readonly ServiceBusClient _client = new (
        $"Endpoint=sb://{Namespace}/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA==");

    private readonly IServiceCollection _services = new ServiceCollection();

    public CommandMessageMetricsTests()
    {
        _services.AddTestApplication();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
    }

    [Fact]
    public async Task HandleMessageAsync_ShouldRecordAProcessedMessageWithItsQueueAndCommand()
    {
        // Arrange
        var queueName = UniqueQueueName();
        var processor = new AzureServiceBusCommandProcessor<PrintContextCommand>(
            _client.CreateProcessor(queueName),
            _services);
        using var recorder = new ProcessDurationRecorder(queueName);

        // Act
        await processor.HandleMessageAsync(new ProcessMessageEventArgs(
            Message(Envelope(new PrintContextCommand())),
            new FakeReceiver(queueName),
            CancellationToken.None));

        // Assert
        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Value.Should().BeGreaterThanOrEqualTo(0);
        measurement.Tags.Should().Contain(new Dictionary<string, object?>
        {
            ["messaging.system"] = "servicebus",
            ["messaging.operation.name"] = "process",
            ["messaging.operation.type"] = "process",
            ["messaging.destination.name"] = queueName,
            ["server.address"] = Namespace,
            ["wemogy.cqrs.command"] = nameof(PrintContextCommand)
        });
        measurement.Tags.Should().NotContainKey("error.type");
    }

    [Fact]
    public async Task HandleMessageAsync_ShouldRecordAFailedMessageWithItsErrorType()
    {
        // Arrange
        var queueName = UniqueQueueName();
        var processor = new AzureServiceBusCommandProcessor<PrintContextCommand>(
            _client.CreateProcessor(queueName),
            _services);
        using var recorder = new ProcessDurationRecorder(queueName);

        // Act
        var exception = await Record.ExceptionAsync(() => processor.HandleMessageAsync(new ProcessMessageEventArgs(
            Message(BinaryData.FromString("not a command")),
            new FakeReceiver(queueName),
            CancellationToken.None)));

        // Assert
        exception.Should().NotBeNull();
        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Tags.Should().Contain("error.type", exception!.GetType().FullName);
    }

    [Fact]
    public async Task HandleMessageAsync_ShouldRecordAProcessedSessionMessage()
    {
        // Arrange
        var queueName = UniqueQueueName();
        await using var serviceBusSessionProcessor = _client.CreateSessionProcessor(queueName);
        var processor = new AzureServiceBusCommandSessionProcessor<PrintContextCommand>(
            serviceBusSessionProcessor,
            _services);
        using var recorder = new ProcessDurationRecorder(queueName);

        // Act
        await processor.HandleMessageAsync(new ProcessSessionMessageEventArgs(
            Message(Envelope(new PrintContextCommand())),
            new FakeSessionReceiver(queueName),
            CancellationToken.None));

        // Assert
        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Tags.Should().Contain("messaging.destination.name", queueName);
        measurement.Tags.Should().NotContainKey("error.type");
    }

    private static string UniqueQueueName() => $"metrics-{Guid.NewGuid():N}";

    private static BinaryData Envelope(PrintContextCommand command)
    {
        var scheduledCommand = new ScheduledCommand<PrintContextCommand>(new List<CommandQueryDependency>(), command);
        return BinaryData.FromString(JsonSerializer.Serialize(scheduledCommand, WemogyJson.Options));
    }

    private static ServiceBusReceivedMessage Message(BinaryData body) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(body: body);

    private sealed class Measurement
    {
        public Measurement(double value, IReadOnlyDictionary<string, object?> tags)
        {
            Value = value;
            Tags = tags;
        }

        public double Value { get; }

        public IReadOnlyDictionary<string, object?> Tags { get; }
    }

    /// <summary>
    /// Collects the <c>messaging.process.duration</c> measurements of one queue. The meter is static and shared by
    /// tests that run in parallel, so every test filters on a queue name of its own.
    /// </summary>
    private sealed class ProcessDurationRecorder : IDisposable
    {
        private readonly MeterListener _listener = new ();
        private readonly ConcurrentQueue<Measurement> _measurements = new ();

        public ProcessDurationRecorder(string queueName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == Observability.Meter.Name &&
                    instrument.Name == CommandMessageMetrics.ProcessDurationName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                var tagDictionary = new Dictionary<string, object?>();
                foreach (var tag in tags)
                {
                    tagDictionary[tag.Key] = tag.Value;
                }

                if (Equals(tagDictionary.GetValueOrDefault("messaging.destination.name"), queueName))
                {
                    _measurements.Enqueue(new Measurement(value, tagDictionary));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<Measurement> Measurements => _measurements.ToList();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FakeReceiver : ServiceBusReceiver
    {
        private readonly string _entityPath;

        public FakeReceiver(string entityPath)
        {
            _entityPath = entityPath;
        }

        public override string EntityPath => _entityPath;

        public override string FullyQualifiedNamespace => Namespace;
    }

    private sealed class FakeSessionReceiver : ServiceBusSessionReceiver
    {
        private readonly string _entityPath;

        public FakeSessionReceiver(string entityPath)
        {
            _entityPath = entityPath;
        }

        public override string EntityPath => _entityPath;

        public override string FullyQualifiedNamespace => Namespace;
    }
}
