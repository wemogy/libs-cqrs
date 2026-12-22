using System;
using Wemogy.CQRS.Commands.Abstractions;

namespace Wemogy.CQRS.Commands.ValueObjects;

public class DelayOptions<TCommand>
    where TCommand : ICommandBase
{
    public TimeSpan Delay { get; }
    public Func<TCommand, string>? SessionIdResolver { get; }

    /// <summary>
    /// Returns the message id of the scheduled message. When set, a message with an id that the queue already
    /// holds is dropped by the broker's duplicate detection (if the queue enables it), which makes re-sending the
    /// same logical message safe. When not set, the broker assigns an id.
    /// </summary>
    public Func<TCommand, string>? MessageIdResolver { get; }

    public DelayOptions(
        TimeSpan delay,
        Func<TCommand, string>? sessionIdResolver = null)
    {
        Delay = delay;
        SessionIdResolver = sessionIdResolver;
    }

    public DelayOptions(
        TimeSpan delay,
        Func<TCommand, string>? sessionIdResolver,
        Func<TCommand, string>? messageIdResolver)
        : this(delay, sessionIdResolver)
    {
        MessageIdResolver = messageIdResolver;
    }
}
