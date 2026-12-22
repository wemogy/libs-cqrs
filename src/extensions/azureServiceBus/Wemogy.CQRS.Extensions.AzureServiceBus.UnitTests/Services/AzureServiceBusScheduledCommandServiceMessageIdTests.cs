using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Wemogy.CQRS.Commands.Abstractions;
using Wemogy.CQRS.Commands.ValueObjects;
using Wemogy.CQRS.Common.ValueObjects;
using Wemogy.CQRS.Extensions.AzureServiceBus.Services;
using Wemogy.CQRS.Extensions.AzureServiceBus.Setup;
using Wemogy.CQRS.Extensions.AzureServiceBus.UnitTests.Testing.Commands.PrintSessionId;
using Xunit;

namespace Wemogy.CQRS.Extensions.AzureServiceBus.UnitTests.Services;

/// <summary>
/// Tests how <see cref="DelayOptions{TCommand}.MessageIdResolver"/> reaches the Service Bus message.
/// The sender is mocked, so no Service Bus connection is needed.
/// </summary>
public class AzureServiceBusScheduledCommandServiceMessageIdTests
{
    private readonly Mock<ServiceBusSender> _sender = new Mock<ServiceBusSender>();
    private readonly AzureServiceBusScheduledCommandService _service;
    private readonly List<ServiceBusMessage> _sent = new List<ServiceBusMessage>();
    private readonly List<(ServiceBusMessage Message, DateTimeOffset EnqueueTime)> _scheduled = new List<(ServiceBusMessage Message, DateTimeOffset EnqueueTime)>();

    public AzureServiceBusScheduledCommandServiceMessageIdTests()
    {
        _sender
            .Setup(x => x.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => _sent.Add(message))
            .Returns(Task.CompletedTask);
        _sender
            .Setup(x => x.ScheduleMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, DateTimeOffset, CancellationToken>((message, time, _) => _scheduled.Add((message, time)))
            .ReturnsAsync(42L);

        var client = new Mock<ServiceBusClient>();
        client.Setup(x => x.CreateSender(It.IsAny<string>())).Returns(_sender.Object);

        var setup = new AzureServiceBusSetupEnvironment(client.Object, new ServiceCollection());
        setup.ConfigureDelayedProcessing<PrintSessionIdCommand>(builder => builder
            .WithQueueName("message-id-tests")
            .WithSessionSupport());

        _service = new AzureServiceBusScheduledCommandService(client.Object, setup);
    }

    [Fact]
    public async Task ImmediateMessage_ShouldUseTheResolvedMessageId()
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-1");
        var options = new DelayOptions<PrintSessionIdCommand>(TimeSpan.Zero, null, x => $"outbox-{x.TestRunId}");

        // Act
        var jobId = await Schedule(command, options);

        // Assert
        _sent.Should().ContainSingle().Which.MessageId.Should().Be("outbox-run-1");
        _scheduled.Should().BeEmpty();
        jobId.Should().Be("IMMEDIATE_MESSAGE");
    }

    [Fact]
    public async Task DelayedMessage_ShouldUseTheResolvedMessageId()
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-2");
        var options = new DelayOptions<PrintSessionIdCommand>(TimeSpan.FromMinutes(5), null, x => $"outbox-{x.TestRunId}");

        // Act
        var jobId = await Schedule(command, options);

        // Assert
        _scheduled.Should().ContainSingle().Which.Message.MessageId.Should().Be("outbox-run-2");
        _sent.Should().BeEmpty();
        jobId.Should().Be("42");
    }

    [Fact]
    public async Task MessageIdAndSessionId_ShouldBothBeSet()
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-3");
        var options = new DelayOptions<PrintSessionIdCommand>(TimeSpan.Zero, x => x.SessionId, x => $"outbox-{x.TestRunId}");

        // Act
        await Schedule(command, options);

        // Assert
        var message = _sent.Should().ContainSingle().Subject;
        message.MessageId.Should().Be("outbox-run-3");
        message.SessionId.Should().Be("tenant-1");
    }

    [Fact]
    public async Task WithoutResolver_ShouldLeaveTheMessageIdUntouched()
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-4");
        var options = new DelayOptions<PrintSessionIdCommand>(TimeSpan.Zero);

        // Act
        await Schedule(command, options);

        // Assert
        _sent.Should().ContainSingle().Which.MessageId.Should().Be(new ServiceBusMessage().MessageId);
    }

    [Fact]
    public async Task ThrottledMessage_ShouldKeepTheThrottlingKeyAsMessageId()
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-6");
        var options = new ThrottleOptions<PrintSessionIdCommand>(
            x => x.TestRunId,
            TimeSpan.FromMinutes(5),
            x => x.SessionId);
        var scheduledCommand = new ScheduledCommand<PrintSessionIdCommand>(new List<CommandQueryDependency>(), command);

        // Act
        var jobId = await _service.ScheduleAsync(
            Mock.Of<IScheduledCommandRunner<PrintSessionIdCommand>>(),
            scheduledCommand,
            new ScheduleOptions<PrintSessionIdCommand>(options));

        // Assert: the throttle slot id stays the message id, and the message is scheduled, not sent
        var message = _scheduled.Should().ContainSingle().Which.Message;
        message.MessageId.Should().MatchRegex("^run-6_[0-9]+$");
        message.SessionId.Should().Be("tenant-1");
        _sent.Should().BeEmpty();
        jobId.Should().Be("42");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ResolverReturningNoId_ShouldFailBeforeSending(string? messageId)
    {
        // Arrange
        var command = new PrintSessionIdCommand("tenant-1", "run-5");
        var options = new DelayOptions<PrintSessionIdCommand>(TimeSpan.Zero, null, _ => messageId!);

        // Act
        var act = () => Schedule(command, options);

        // Assert
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("message id");
        _sent.Should().BeEmpty();
        _scheduled.Should().BeEmpty();
    }

    private Task<string> Schedule(PrintSessionIdCommand command, DelayOptions<PrintSessionIdCommand> options)
    {
        var scheduledCommand = new ScheduledCommand<PrintSessionIdCommand>(new List<CommandQueryDependency>(), command);
        return _service.ScheduleAsync(
            Mock.Of<IScheduledCommandRunner<PrintSessionIdCommand>>(),
            scheduledCommand,
            new ScheduleOptions<PrintSessionIdCommand>(options));
    }
}
