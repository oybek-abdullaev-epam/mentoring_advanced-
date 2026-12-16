using System.Buffers;
using System.Net.Http.Headers;

namespace JobScheduler.Benchmarks;

internal sealed record DownloadResult(int Status, string? ContentType, long? ContentLength, long BytesRead);

internal static class Downloader
{
    // Reads the whole body into a pooled buffer and only counts the bytes, so the client adds as little noise as possible.
    public static async Task<DownloadResult> GetAsync(HttpClient client, Uri uri, string format, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(Formats.ContentTypeOf(format)));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
            }

            return new DownloadResult(
                (int)response.StatusCode,
                response.Content.Headers.ContentType?.MediaType,
                response.Content.Headers.ContentLength,
                total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
