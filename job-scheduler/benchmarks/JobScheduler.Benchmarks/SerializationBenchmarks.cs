using BenchmarkDotNet.Attributes;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.Benchmarks;

[MemoryDiagnoser]
public class SerializationBenchmarks
{
    private static readonly Guid JobId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private IReadOnlyList<JobRunView> _runs = [];
    private byte[] _jsonPayload = [];
    private byte[] _protobufPayload = [];

    [Params(100, 500, 1000)]
    public int Records { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _runs = HistoryDataGenerator.Generate(JobId, Records);
        _jsonPayload = Formats.JsonSerialize(JobId, _runs, Records);
        _protobufPayload = Formats.ProtobufSerialize(JobId, _runs, Records);
    }

    [Benchmark]
    public byte[] JsonSerialize() => Formats.JsonSerialize(JobId, _runs, Records);

    [Benchmark]
    public byte[] ProtobufSerialize() => Formats.ProtobufSerialize(JobId, _runs, Records);

    [Benchmark]
    public object? JsonDeserialize() => Formats.JsonDeserialize(_jsonPayload);

    [Benchmark]
    public object ProtobufDeserialize() => Formats.ProtobufDeserialize(_protobufPayload);
}
