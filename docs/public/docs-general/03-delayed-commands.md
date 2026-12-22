# Delayed commands

## Idea

```csharp

class MyDelayedCommand : IDelayedCommand
{
  // properties...
}

// Startup:
services
    .AddAzureServiceBus(...) // Returns AzureServiceBusSetupEnvironment
    .WithAutomaticSubscription(enabled: handlingEnabled) // Returns AzureServiceBusSetupEnvironment
    .AddSender<MyServiceBusSenderService>("my-queue-name") // Returns AzureServiceBusSetupEnvironment
    .AddHandler<MyDelayedCommand, MyDelayedCommandHandler>("my-queue-name").When(handlingEnabled) // Returns AzureServiceBusSetupEnvironment

```

## Message formats

The Azure Service Bus processors accept two body formats.

**The scheduled command envelope** is what this library sends. It wraps the command together
with the resolved command query dependencies and is marked with the
`wemogy-cqrs-message-format` application property:

```json
{
  "dependencies": [],
  "commandType": "MyNamespace.MyDelayedCommand, MyAssembly",
  "command": { }
}
```

The `commandType` is diagnostic information, since the receiver already knows the type it
expects, so an envelope without it is still accepted. If it is present it has to be resolvable
in the receiving process, otherwise the message is rejected.

**A raw command body** is the command payload without any envelope around it. This allows a
handler to consume messages from a foreign sender, for example an Event Grid subscription which
forwards Blob Created events into the queue. It has to be enabled per command, because a body
which is neither format would otherwise be deserialized into a command with default values and
executed instead of being rejected:

```csharp
services
    .AddAzureServiceBus(...)
    .ConfigureDelayedProcessing<BlobCreatedCommand>(builder => builder
        .WithQueueName("blob-created")
        .WithRawCommandMessageSupport())
    .AddDelayedProcessor<BlobCreatedCommand>();
```

Raw messages carry no command query dependencies, so neither the command nor its pre- and
post-processors may rely on ambient context such as a tenant or a user resolved from them.

## Metrics

The Azure Service Bus processors record every message they handle on the histogram
`messaging.process.duration` (seconds) of the `Wemogy.CQRS` meter. Name and tags follow the
OpenTelemetry semantic conventions for messaging:

| Tag                          | Value                                                      |
| ---------------------------- | ---------------------------------------------------------- |
| `messaging.system`           | `servicebus`                                               |
| `messaging.operation.name`   | `process`                                                  |
| `messaging.operation.type`   | `process`                                                  |
| `messaging.destination.name` | the queue the message came from                            |
| `server.address`             | the fully qualified Service Bus namespace                  |
| `wemogy.cqrs.command`        | the name of the command type                               |
| `error.type`                 | only on failures: the full name of the exception type      |

The histogram's count is the number of handled messages, so it also answers how many messages
of which queue a process handled and how many of them failed. A failure is recorded whether it
happened while deserializing the message or while running the command. Which process, pod or
cluster handled a message comes from the OpenTelemetry resource of the host, not from a tag.

The meter is only exported if the host's OpenTelemetry setup listens to it, either through
`MonitoringEnvironment.WithCQRS()` or with `.AddMeter("Wemogy.CQRS")` on the meter provider. In
Prometheus or Mimir (OTLP translation) the series is `messaging_process_duration_seconds_count`
when the backend appends unit suffixes, and `messaging_process_duration_count` when it does not
(Mimir's default). Handled messages per queue over the last five minutes:

```promql
sum by (messaging_destination_name) (increase(messaging_process_duration_count[5m]))
```
