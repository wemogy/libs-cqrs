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
    public class AzureServiceBusCommandProcessor<TCommand> : IAzureServiceBusCommandProcessorHostedService<TCommand>
        where TCommand : ICommandBase
    {
        private readonly ServiceBusProcessor _serviceBusProcessor;
        private readonly ScheduledCommandServiceProviders _serviceProviders;
        private readonly bool _isRawCommandMessageSupported;
        private readonly string _handleMessageActivityName;
        private readonly int _maxDeliveryCount;
        private bool _isStarted;

        /// <summary>
        /// The hosted service is alive, if it is started and the service bus processor is not closed
        /// </summary>
        public bool IsAlive => _isStarted && !_serviceBusProcessor.IsClosed;

        public AzureServiceBusCommandProcessor(
            ServiceBusProcessor serviceBusProcessor,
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

            _serviceBusProcessor = serviceBusProcessor;
            _serviceProviders = new ScheduledCommandServiceProviders(serviceCollection);
            _isRawCommandMessageSupported = isRawCommandMessageSupported;
            _maxDeliveryCount = maxDeliveryCount;
            _serviceBusProcessor.ProcessMessageAsync += HandleMessageAsync;
            _serviceBusProcessor.ProcessErrorAsync += (args) =>
            {
                Console.WriteLine("ProcessErrorAsync: " + args.Exception);
                return Task.CompletedTask;
            };
            _handleMessageActivityName = $"HandleMessageOf{typeof(TCommand).Name}";
        }

        public async Task HandleMessageAsync(ProcessMessageEventArgs arg)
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
            await _serviceBusProcessor.StartProcessingAsync(cancellationToken);
            _isStarted = true;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            using var activity =
                Observability.DefaultActivities.StartActivity($"Stopping {nameof(AzureServiceBusCommandSessionProcessor<TCommand>)}");
            await _serviceBusProcessor.StopProcessingAsync(cancellationToken);
            await _serviceBusProcessor.DisposeAsync();
            await _serviceProviders.DisposeAsync();
            _isStarted = false;
        }
    }
}
