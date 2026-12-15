namespace JobScheduler.Messaging;

public enum MessageDisposition
{
    Complete,
    Abandon,
    AlreadySettled,
}
