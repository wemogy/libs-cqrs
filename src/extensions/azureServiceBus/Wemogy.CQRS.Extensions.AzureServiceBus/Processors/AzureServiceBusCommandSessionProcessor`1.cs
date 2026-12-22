using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wemogy.CQRS.Commands.Abstractions;
using Wemogy.CQRS.Extensions.AzureServiceBus.Abstractions;
using Wemogy.CQRS.Extensions.AzureServiceBus.Serialization;

namespace Wemogy.CQRS.Extensions.AzureServiceBus.Processors
{
    public class AzureServiceBusCommandSessionProcessor<TCommand> : IAzureServiceBusCommandProcessorHostedService<TCommand>
        where TCommand : ICommandBase
    {
        private readonly ServiceBusSessionProcessor _serviceBusSessionProcessor;
        private readonly ScheduledCommandServiceProviders _serviceProviders;
        private readonly bool _isRawCommandMessageSupported;
        private readonly int _maxDeliveryCount;
        private bool _isStarted;

        /// <summary>
        /// The hosted service is alive, if it is started and the service bus session processor is not closed
        /// </summary>
        public bool IsAlive => _isStarted && !_serviceBusSessionProcessor.IsClosed;

        private readonly string _handleMessageActivityName;

        public AzureServiceBusCommandSessionProcessor(
            ServiceBusSessionProcessor serviceBusSessionProcessor,
            IServiceCollection serviceCollection,
            bool isRawCommandMessageSupported = false,
            int maxDeliveryCount = 10)
        {
            if (maxDeliveryCount <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDeliveryCount),
                    maxDeliveryCount,
                    "maxDeliveryCount must be greater than 0.");
            }

            _serviceBusSessionProcessor = serviceBusSessionProcessor;
            _serviceProviders = new ScheduledCommandServiceProviders(serviceCollection);
            _isRawCommandMessageSupported = isRawCommandMessageSupported;
            _maxDeliveryCount = maxDeliveryCount;
            _serviceBusSessionProcessor.ProcessMessageAsync += HandleMessageAsync;
            _serviceBusSessionProcessor.ProcessErrorAsync += (args) =>
            {
                Console.WriteLine(args.Exception);
                return Task.CompletedTask;
            };
            _handleMessageActivityName = $"HandleMessageOf{typeof(TCommand).Name}";
        }

        public async Task HandleMessageAsync(ProcessSessionMessageEventArgs arg)
        {
            using var activity = Observability.DefaultActivities.StartActivity(_handleMessageActivityName);
            var startTimestamp = Stopwatch.GetTimestamp();
            Exception? failure = null;

            try
            {
                var scheduledCommand = ScheduledCommandDeserializer.Deserialize<TCommand>(
                    arg.Message.Body,
                    _isRawCommandMessageSupported,
                    arg.Message.GetMessageFormat());

                using var scope = _serviceProviders.CreateScope(scheduledCommand.Dependencies);

                var scheduledCommandRunner = scope.ServiceProvider.GetRequiredService<IScheduledCommandRunner<TCommand>>();

                await scheduledCommandRunner.RunAsync(scheduledCommand);
            }
            catch (Exception e)
            {
                failure = e;
                activity?.AddException(e);

                if (arg.Message.DeliveryCount >= _maxDeliveryCount)
                {
                    await arg.DeadLetterMessageAsync(
                        arg.Message,
                        deadLetterReason: e.GetType().Name,
                        deadLetterErrorDescription: e.Message,
                        cancellationToken: arg.CancellationToken);
                    return;
                }

                throw;
            }
            finally
            {
                CommandMessageMetrics.RecordProcessed(
                    arg.FullyQualifiedNamespace,
                    arg.EntityPath,
                    typeof(TCommand),
                    startTimestamp,
                    failure);
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            using var activity =
                Observability.DefaultActivities.StartActivity($"Starting {nameof(AzureServiceBusCommandSessionProcessor<TCommand>)}");
            await _serviceBusSessionProcessor.StartProcessingAsync(cancellationToken);
            _isStarted = true;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            using var activity =
                Observability.DefaultActivities.StartActivity($"Stopping {nameof(AzureServiceBusCommandSessionProcessor<TCommand>)}");
            await _serviceBusSessionProcessor.StopProcessingAsync(cancellationToken);
            await _serviceProviders.DisposeAsync();
            _isStarted = false;
        }
    }
}
