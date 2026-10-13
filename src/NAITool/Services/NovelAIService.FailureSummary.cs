using System.Collections;
using System.Net.Http;
using System.Text.Json;

namespace NAITool.Services;

public partial class NovelAIService
{
    private static readonly object FailureSummaryLock = new();

    private void WriteFailureSummary(string operation, Dictionary<string, object> payload,
        long elapsedMs, HttpResponseMessage? response, Exception? exception)
    {
        if (exception == null && (response == null || response.IsSuccessStatusCode)) return;
        try
        {
            object? Parameter(string name) => payload.TryGetValue("parameters", out var value) &&
                value is IDictionary parameters ? parameters[name] : null;
            var entry = new
            {
                TimeUtc = DateTimeOffset.UtcNow,
                Operation = operation,
                ElapsedMs = elapsedMs,
                HttpStatus = response == null ? (int?)null : (int)response.StatusCode,
                Model = payload.GetValueOrDefault("model"),
                Action = payload.GetValueOrDefault("action"),
                Width = Parameter("width"), Height = Parameter("height"), Steps = Parameter("steps"),
                Strength = Parameter("strength"), Noise = Parameter("noise"),
                MaxEnhance = Parameter("upscaled_enhance"), Stream = Parameter("stream"),
                ProxyEnabledAtLogTime = _settings.Settings.UseProxy,
                ExceptionType = exception?.GetType().FullName,
                InnerExceptionType = exception?.InnerException?.GetType().FullName,
                RootExceptionType = exception?.GetBaseException().GetType().FullName,
                NetworkError = (exception as HttpRequestException)?.HttpRequestError.ToString(),
                ResponseFailure = exception?.Data["ResponseFailure"],
                ContentType = response?.Content.Headers.ContentType?.MediaType ?? exception?.Data["ResponseContentType"],
                ContentLength = response?.Content.Headers.ContentLength ?? exception?.Data["ResponseContentLength"],
                StreamEvents = exception?.Data["StreamEvents"],
                MalformedStreamEvents = exception?.Data["MalformedStreamEvents"],
                Server = response?.Headers.Server.ToString(),
                CloudflareRay = response?.Headers.TryGetValues("CF-Ray", out var rays) == true ? string.Join(",", rays) : null,
            };
            string dir = Path.Combine(AppPathResolver.AppRootDir, "logs");
            lock (FailureSummaryLock)
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "request-failures.jsonl"), JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
        }
        catch { /* Diagnostics must not change request results. */ }
    }
}
