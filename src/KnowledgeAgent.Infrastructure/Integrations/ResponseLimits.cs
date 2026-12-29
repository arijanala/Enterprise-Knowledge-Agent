using System.Text;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>Shared limits for outbound integration HTTP calls.</summary>
public static class IntegrationLimits
{
    /// <summary>
    /// Maximum response body size in bytes read before parsing. The limit is enforced while
    /// streaming the body, not only from <c>Content-Length</c>, so a chunked or dishonest header
    /// cannot bypass it. Oversized responses are treated as unavailable and never parsed.
    /// </summary>
    public const int MaxResponseBytes = 1024 * 1024;
}

/// <summary>Raised when an integration response body exceeds <see cref="IntegrationLimits.MaxResponseBytes"/>.</summary>
public sealed class ResponseTooLargeException(int limit)
    : Exception($"The response body exceeded the {limit}-byte limit.");

/// <summary>Reads an HTTP response body with a hard byte cap enforced on the stream.</summary>
internal static class BoundedResponse
{
    public static async Task<string> ReadStringAsync(
        HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content is null) return string.Empty;

        // Fast fail on an honest Content-Length, but the stream below is still capped.
        var declared = response.Content.Headers.ContentLength;
        if (declared is > int.MaxValue || declared > maxBytes)
            throw new ResponseTooLargeException(maxBytes);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                throw new ResponseTooLargeException(maxBytes);
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
