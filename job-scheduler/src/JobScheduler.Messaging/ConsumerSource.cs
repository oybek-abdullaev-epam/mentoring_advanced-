namespace JobScheduler.Messaging;

public sealed record ConsumerSource
{
    private ConsumerSource(string entity, string? subscription)
    {
        Entity = entity;
        Subscription = subscription;
    }

    // The queue name, or the topic name when Subscription is set.
    public string Entity { get; }

    public string? Subscription { get; }

    public static ConsumerSource Queue(string queue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        return new(queue, null);
    }

    public static ConsumerSource TopicSubscription(string topic, string subscription)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        return new(topic, subscription);
    }
}
