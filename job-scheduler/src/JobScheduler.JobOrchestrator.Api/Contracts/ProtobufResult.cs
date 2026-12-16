using System.Buffers;
using Google.Protobuf;

namespace JobScheduler.JobOrchestrator.Api.Contracts;

internal sealed class ProtobufResult(IMessage message) : IResult
{
    public const string ContentType = "application/x-protobuf";

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = ContentType;

        // Not message.WriteTo(response.BodyWriter): Kestrel's body writer throws "Invalid ordering of calling StartAsync
        // or CompleteAsync and Advance" for Google.Protobuf's writer (TestServer accepts it). A pooled buffer avoids that.
        var size = message.CalculateSize();
        response.ContentLength = size;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            message.WriteTo(buffer.AsSpan(0, size));
            await response.Body.WriteAsync(buffer.AsMemory(0, size), httpContext.RequestAborted);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
