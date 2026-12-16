using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Contracts;
using JobScheduler.JobOrchestrator.Api.Contracts.Protobuf;

namespace JobScheduler.Benchmarks;

internal static class Formats
{
    public const string JsonName = "JSON";
    public const string ProtobufName = "Protobuf";
    public const string JsonContentType = "application/json";

    // The API configures these inline in Program.cs (ConfigureHttpJsonOptions), so they cannot be reused:
    // web defaults plus JsonStringEnumConverter. Keep in sync with Program.cs.
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static byte[] JsonSerialize(Guid jobId, IReadOnlyList<JobRunView> runs, int take) =>
        JsonSerializer.SerializeToUtf8Bytes(RunHistoryMapper.ToJson(jobId, runs, take), JsonOptions);

    public static byte[] ProtobufSerialize(Guid jobId, IReadOnlyList<JobRunView> runs, int take) =>
        RunHistoryMapper.ToProtobuf(jobId, runs, take).ToByteArray();

    public static RunHistoryPageResponse? JsonDeserialize(byte[] bytes) =>
        JsonSerializer.Deserialize<RunHistoryPageResponse>(bytes, JsonOptions);

    public static RunHistoryPage ProtobufDeserialize(byte[] bytes) => RunHistoryPage.Parser.ParseFrom(bytes);

    public static string ContentTypeOf(string format) => format == JsonName ? JsonContentType : ProtobufResult.ContentType;
}
