using Amazon.S3.Model;

namespace Mehrak.Infrastructure.Shared.Storage;

internal static class S3DownloadBuffer
{
    // Limit speculative allocation. Unknown and larger objects can still grow as they arrive.
    private const int MaxInitialCapacity = 8 * 1024 * 1024;

    public static async Task<MemoryStream> ReadAsync(GetObjectResponse response, CancellationToken cancellationToken)
    {
        var length = response.ContentLength;
        var stream = new MemoryStream(length is > 0 and <= MaxInitialCapacity ? (int)length : 0);
        try
        {
            await response.ResponseStream.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
