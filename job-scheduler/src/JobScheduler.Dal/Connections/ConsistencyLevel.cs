namespace JobScheduler.Dal.Connections;

public enum ConsistencyLevel
{
    Strong,
    Eventual,
    ReadAfterWrite,
}
