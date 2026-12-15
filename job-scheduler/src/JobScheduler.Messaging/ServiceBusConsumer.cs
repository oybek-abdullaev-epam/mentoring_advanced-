using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobScheduler.Messaging;

public sealed class ServiceBusConsumer<THandler>(
    ServiceBusClient client,
    THandler handler,
    ConsumerSource source,
    int maxConcurrentCalls,
    ILogger<ServiceBusConsumer<THandler>> logger) : BackgroundService
    where THandler : class, IMessageHandler
{
    private readonly MessageDispatcher _dispatcher = new(DisplayName(source), handler, logger);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = maxConcurrentCalls,
        };

        var processor = source.Subscription is null
            ? client.CreateProcessor(source.Entity, options)
            : client.CreateProcessor(source.Entity, source.Subscription, options);

        await using (processor.ConfigureAwait(false))
        {
            processor.ProcessMessageAsync += args =>
                _dispatcher.DispatchAsync(args.Message, new ProcessMessageActions(args), args.CancellationToken);
            processor.ProcessErrorAsync += args =>
            {
                MessagingLog.HandlerFailed(logger, args.Exception, DisplayName(source), "-", "-", 0);
                return Task.CompletedTask;
            };

            await processor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await processor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string DisplayName(ConsumerSource source) =>
        source.Subscription is null ? source.Entity : $"{source.Entity}/{source.Subscription}";
}
