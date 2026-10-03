using System.Text.Json;

namespace NAITool.Services;

internal static class InpaintModelRouting
{
    internal const string V5Curated = "nai-diffusion-5-curated";
    internal const string V45CuratedInpaint = "nai-diffusion-4-5-curated-inpainting";

    internal static string Resolve(string model) => model == V5Curated ? V45CuratedInpaint : model;

    internal static NAIParameters ResolveParameters(NAIParameters source)
    {
        if (source.Model != V5Curated) return source;
        var copy = JsonSerializer.Deserialize<NAIParameters>(JsonSerializer.Serialize(source))!;
        copy.Model = V45CuratedInpaint;
        return copy;
    }
}
