namespace JobScheduler.JobOrchestrator;

public sealed class OrchestratorValidationException(IReadOnlyDictionary<string, string[]> errors)
    : Exception("The request is not valid: " + string.Join(", ", errors.Keys))
{
    public OrchestratorValidationException(string field, string message)
        : this(new Dictionary<string, string[]> { [field] = [message] })
    {
    }

    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
}

public sealed class ShardNotFoundException(int shardId) : Exception($"Unknown shard id {shardId}.")
{
    public int ShardId { get; } = shardId;
}
