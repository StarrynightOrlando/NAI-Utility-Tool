using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using NAITool.Services;

internal static class ResponseChecks
{
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 0];
    private static int checks;
    private static void Check(bool ok, string description)
    {
        checks++;
        if (!ok) throw new Exception(description);
    }

    private static async Task<(byte[]? ImageBytes, string? Error)> Request(
        Func<HttpContent> response, string kind = "generate", bool tlsFailure = false)
    {
        var settings = new SettingsService();
        settings.SetApiTokens(["synthetic-response-test"]);
        settings.Settings.ApiBaseUrl = "http://127.0.0.1/synthetic";
        settings.Settings.StreamGeneration = true;
        using var client = new HttpClient(new Handler(response, tlsFailure));
        using var service = new NovelAIService(settings);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(NovelAIService).GetField("_httpClient", flags)!.SetValue(service, client);
        typeof(NovelAIService).GetField("_httpClientProxyKey", flags)!.SetValue(service, "");
        return kind switch
        {
            "inpaint" => await service.InpaintAsync("AA==", "AA==", 64, 64, "test", ""),
            "img2img" => await service.ImageToImageAsync("AA==", 64, 64, "test", ""),
            _ => await service.GenerateAsync(64, 64, "test", "")
        };
    }

    public static async Task RunAsync()
    {
        string encoded = Convert.ToBase64String(Png);
        foreach (string kind in new[] { "generate", "inpaint", "img2img" })
        {
            var multi = await Request(() => Sse("event: image\ndata: {\n" +
                "data: \"image\": \"" + encoded + "\"\n" + "data: }\n\ndata: [DONE]\n\n"), kind);
            Check(multi.Error == null && multi.ImageBytes!.SequenceEqual(Png), "Multiline SSE works: " + kind);
            var empty = await Request(() => Sse(": heartbeat\n\ndata: [DONE]\n\n"), kind);
            Check(empty.ImageBytes == null && empty.Error != null && !empty.Error.Contains("zip", StringComparison.OrdinalIgnoreCase),
                "Missing stream image cannot be labeled empty ZIP: " + kind);
            var failed = await Request(() => Sse("data: {\"image\":\"" + encoded + "\"}\n\n" +
                "event: error\ndata: {\"message\":\"synthetic failure\"}\n\n"), kind);
            Check(failed.ImageBytes == null && failed.Error != null, "Stream errors cannot become successful previews: " + kind);
        }
        var binary = await Request(() =>
        {
            var content = new ByteArrayContent(Png);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return content;
        });
        Check(binary.Error == null && binary.ImageBytes!.SequenceEqual(Png), "Image response accepted for a stream request.");
        var zip = await Request(() =>
        {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.CreateEntry("folder/");
                using var entry = archive.CreateEntry("folder/result.png").Open();
                entry.Write(Png);
            }
            var content = new ByteArrayContent(bytes.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            return content;
        });
        Check(zip.Error == null && zip.ImageBytes!.SequenceEqual(Png), "ZIP image selected after directory entries.");
        var invalid = await Request(() => Sse("data: {\"image\":\"broken-base64\"}\n\ndata: [DONE]\n\n"));
        Check(invalid.ImageBytes == null && invalid.Error != null, "Corrupt stream images are reported.");
        var legacy = await Request(() => Sse("data: {\"image\":\"" + encoded + "\"}\ndata: [DONE]\n"));
        Check(legacy.Error == null && legacy.ImageBytes!.SequenceEqual(Png), "Legacy single-line frames still work without blank separators.");
        var terminal = await Request(() => new StreamContent(new EndsBadlyStream(Encoding.UTF8.GetBytes(
            "data: {\"image\":\"" + encoded + "\"}\n\ndata: [DONE]\n\n")))
        { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } });
        Check(terminal.Error == null && terminal.ImageBytes!.SequenceEqual(Png), "DONE ends parsing before a later connection failure.");
        var jsonError = await Request(() => new StringContent("{\"error\":\"synthetic\"}", Encoding.UTF8, "application/json"));
        Check(jsonError.ImageBytes == null && jsonError.Error != null, "HTTP-200 JSON error is not silently discarded.");
        var tls = await Request(() => Sse(""), tlsFailure: true);
        Check(tls.Error?.Contains("synthetic TLS inner cause") == true, "TLS inner cause reaches the error message.");
        Console.WriteLine($"Passed {checks} response/stream parsing checks (no network).");
    }

    private static HttpContent Sse(string value) => new StringContent(value, Encoding.UTF8, "text/event-stream");

    private sealed class Handler(Func<HttpContent> content, bool tlsFailure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "127.0.0.1") throw new Exception("Only synthetic local endpoints allowed");
            if (tlsFailure) throw new HttpRequestException("SSL connection could not be established",
                new AuthenticationException("synthetic TLS inner cause"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
        }
    }

    private sealed class EndsBadlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position >= Length ? throw new IOException("synthetic EOF after DONE") : base.ReadAsync(buffer, ct);
    }
}
