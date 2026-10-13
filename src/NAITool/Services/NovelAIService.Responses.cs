using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace NAITool.Services;

public partial class NovelAIService
{
    private static InvalidDataException ImageResponseFailure(string messageKey, HttpContent content,
        string reason, int events = 0, int malformed = 0)
    {
        var error = new InvalidDataException(L(messageKey));
        error.Data["ResponseFailure"] = reason;
        error.Data["ResponseContentType"] = content.Headers.ContentType?.MediaType;
        error.Data["ResponseContentLength"] = content.Headers.ContentLength;
        error.Data["StreamEvents"] = events;
        error.Data["MalformedStreamEvents"] = malformed;
        return error;
    }

    private async Task<byte[]?> ReadGeneratedImageStreamAsync(HttpContent content,
        IProgress<byte[]>? progress, CancellationToken ct)
    {
        string mediaType = content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/zip", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            // Some responses use a complete image/archive despite requesting a stream.
            var bytes = await ReadGeneratedImageBytesAsync(content, ct, findImageEntry: true);
            return bytes ?? throw ImageResponseFailure("api.error.empty_zip", content, "empty-archive");
        }

        byte[]? latest = null;
        int events = 0, malformed = 0;
        bool Process(string data, string eventName)
        {
            data = data.Trim();
            if (data == "[DONE]") return true;
            if (data.Length == 0)
            {
                if (eventName.Equals("error", StringComparison.OrdinalIgnoreCase))
                    throw ImageResponseFailure("api.error.stream_error", content, "server-stream-error", events, malformed);
                return false;
            }
            events++;
            JsonDocument document;
            try { document = JsonDocument.Parse(data); }
            catch (JsonException)
            {
                malformed++;
                if (eventName.Equals("error", StringComparison.OrdinalIgnoreCase))
                    throw ImageResponseFailure("api.error.stream_error", content, "server-stream-error", events, malformed);
                return false;
            }
            using (document)
            {
                var root = document.RootElement;
                bool hasError = root.ValueKind == JsonValueKind.Object &&
                    TryGetPropertyIgnoreCase(root, "error", out var error) &&
                    error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) &&
                    !(error.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error.GetString()));
                bool errorType = root.ValueKind == JsonValueKind.Object &&
                    TryGetPropertyIgnoreCase(root, "type", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.GetString() == "error";
                if (hasError || errorType || eventName.Equals("error", StringComparison.OrdinalIgnoreCase))
                    throw ImageResponseFailure("api.error.stream_error", content, "server-stream-error", events, malformed);
                if (root.ValueKind != JsonValueKind.Object ||
                    !TryGetPropertyIgnoreCase(root, "image", out var image) || image.ValueKind != JsonValueKind.String)
                    return false;
                string? encoded = image.GetString();
                if (string.IsNullOrWhiteSpace(encoded)) return false;
                if (encoded.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    encoded = encoded[(encoded.IndexOf(',') + 1)..];
                byte[] decoded;
                try { decoded = Convert.FromBase64String(encoded); }
                catch (FormatException)
                { throw ImageResponseFailure("api.error.stream_invalid_image", content, "invalid-stream-image", events, malformed); }
                if (!IsPngOrWebp(decoded))
                    throw ImageResponseFailure("api.error.stream_invalid_image", content, "invalid-stream-image", events, malformed);
                latest = decoded;
                progress?.Report(decoded);
            }
            return false;
        }

        byte[] Result() => latest ?? throw ImageResponseFailure("api.error.stream_no_image", content,
            "stream-no-image", events, malformed);
        if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            Process(await content.ReadAsStringAsync(ct), "message");
            return Result();
        }

        using var stream = await content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new StringBuilder();
        string eventType = "message";
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (line.Length == 0)
            {
                if (Process(buffer.ToString(), eventType)) return Result();
                buffer.Clear();
                eventType = "message";
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                eventType = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line[5..];
                if (value.StartsWith(' ')) value = value[1..];
                // Retain support for legacy one-JSON-per-line streams without blank separators.
                if (buffer.Length > 0 && (value.TrimStart().StartsWith('{') || value.Trim() == "[DONE]"))
                {
                    bool complete;
                    try { using var pending = JsonDocument.Parse(buffer.ToString()); complete = true; }
                    catch (JsonException) { complete = false; }
                    if (complete)
                    {
                        Process(buffer.ToString(), eventType);
                        buffer.Clear();
                        eventType = "message";
                    }
                }
                if (buffer.Length > 0) buffer.Append('\n');
                buffer.Append(value);
            }
        }
        if (buffer.Length > 0 || eventType == "error") Process(buffer.ToString(), eventType);
        return Result();
    }

    private static string NetworkFailureMessage(HttpRequestException error)
    {
        string message = Lf("api.error.network_failed", error.Message);
        var cause = error.GetBaseException();
        if (!ReferenceEquals(cause, error)) message += "\n" + Lf("api.error.inner", cause.Message);
        if (error.Message.Contains("proxy", StringComparison.OrdinalIgnoreCase)) message += L("api.error.proxy_hint");
        return message;
    }
}
