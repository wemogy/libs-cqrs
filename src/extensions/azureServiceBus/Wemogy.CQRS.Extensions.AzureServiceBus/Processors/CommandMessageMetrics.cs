using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Wemogy.CQRS.Extensions.AzureServiceBus.Processors
{
    /// <summary>
    /// Metrics of the delayed command processors, on the <see cref="Observability.Meter"/> of the library.
    /// <para>
    /// One histogram, <c>messaging.process.duration</c>, named and tagged after the OpenTelemetry semantic
    /// conventions for messaging. Its count is the number of processed messages, so a single instrument
    /// answers "how many messages of which queue did this process handle, how many failed and how long did
    /// they take". Which process handled them (pod, node, cluster) comes from the resource of the exporting
    /// process, not from a tag here.
    /// </para>
    /// </summary>
    internal static class CommandMessageMetrics
    {
        internal const string ProcessDurationName = "messaging.process.duration";

        /// <summary>
        /// A delayed command runs anything from milliseconds to minutes (imports, media processing), so the
        /// buckets reach further than the default of the conventions, which ends at 10 seconds.
        /// </summary>
        private static readonly double[] BucketBoundaries =
        [
            0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600
        ];

        private static readonly Histogram<double> ProcessDuration = Observability.Meter.CreateHistogram(
            ProcessDurationName,
            unit: "s",
            description: "Duration of processing a Service Bus message of a delayed command, by queue, command and outcome.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = BucketBoundaries });

        /// <summary>
        /// Records one processed message.
        /// </summary>
        /// <param name="fullyQualifiedNamespace">The Service Bus namespace the message came from.</param>
        /// <param name="queueName">The queue the message came from.</param>
        /// <param name="commandType">The command the message carries.</param>
        /// <param name="startTimestamp">The <see cref="Stopwatch.GetTimestamp"/> taken when processing began.</param>
        /// <param name="exception">The exception processing failed with, or null when it succeeded.</param>
        internal static void RecordProcessed(
            string fullyQualifiedNamespace,
            string queueName,
            Type commandType,
            long startTimestamp,
            Exception? exception)
        {
            var tags = new TagList
            {
                { "messaging.system", "servicebus" },
                { "messaging.operation.name", "process" },
                { "messaging.operation.type", "process" },
                { "messaging.destination.name", queueName },
                { "server.address", fullyQualifiedNamespace },
                { "wemogy.cqrs.command", commandType.Name }
            };

            if (exception != null)
            {
                // The conventions' failure marker: present only on failures, its value the exception type.
                tags.Add("error.type", exception.GetType().FullName);
            }

            ProcessDuration.Record(GetElapsedSeconds(startTimestamp), tags);
        }

        private static double GetElapsedSeconds(long startTimestamp)
        {
            return (Stopwatch.GetTimestamp() - startTimestamp) / (double)Stopwatch.Frequency;
        }
    }
}
