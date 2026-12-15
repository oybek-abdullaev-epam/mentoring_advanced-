namespace JobScheduler.Messaging;

public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    public const int MaxAllowedConcurrentCalls = 64;

    public bool Enabled { get; set; }

    public string? FullyQualifiedNamespace { get; set; }

    public int MaxConcurrentCalls { get; set; } = 8;

    public EntityNames Entities { get; set; } = new();

    public sealed class EntityNames
    {
        public string JobEvents { get; set; } = MessagingNames.JobEvents;

        public string JobEventsSubscription { get; set; } = MessagingNames.JobEventsSubscription;

        public string JobExecution { get; set; } = MessagingNames.JobExecution;

        public string JobStatus { get; set; } = MessagingNames.JobStatus;

        public string JobRunEvents { get; set; } = MessagingNames.JobRunEvents;
    }
}
