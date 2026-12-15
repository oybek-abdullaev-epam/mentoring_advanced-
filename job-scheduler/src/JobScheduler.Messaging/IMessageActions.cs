using Azure.Messaging.ServiceBus;

namespace JobScheduler.Messaging;

internal interface IMessageActions
{
    Task CompleteAsync(CancellationToken ct);

    Task AbandonAsync(CancellationToken ct);
}

internal sealed class ProcessMessageActions(ProcessMessageEventArgs args) : IMessageActions
{
    public Task CompleteAsync(CancellationToken ct) => args.CompleteMessageAsync(args.Message, ct);

    public Task AbandonAsync(CancellationToken ct) => args.AbandonMessageAsync(args.Message, cancellationToken: ct);
}
