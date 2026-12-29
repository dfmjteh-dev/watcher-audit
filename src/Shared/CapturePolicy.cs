using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Watcher;

// Протокол доставки политики и поддержка записи интервалов — разные возможности.
internal sealed record CapturePolicy(long Revision, string Mode, string Digest)
{
    internal static CapturePolicy Create(long revision, JsonElement config)
    {
        if (revision <= 0 || config.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("missing capture policy");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in config.EnumerateObject())
            if (!names.Add(p.Name) || p.Name.Equals("captureMode", StringComparison.OrdinalIgnoreCase) && p.Name != "captureMode")
                throw new InvalidDataException("ambiguous capture policy");
        string mode = !config.TryGetProperty("captureMode", out var value) ? "video"
            : value.ValueKind == JsonValueKind.String ? value.GetString()! : "invalid";
        if (mode is not ("video" or "activity")) throw new InvalidDataException("unsupported captureMode");
        string canonical = JsonSerializer.Serialize(config);
        return new(revision, mode, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
    }

    internal static CapturePolicy Read(string json)
    {
        var obj = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("invalid policy cache");
        var policy = obj["capturePolicy"]?.Deserialize<CapturePolicy>() ?? throw new InvalidDataException("missing capture policy");
        obj.Remove("capturePolicy");
        obj.Remove("configHash");
        if (Create(policy.Revision, JsonSerializer.SerializeToElement(obj)) != policy)
            throw new InvalidDataException("incomplete capture policy");
        return policy;
    }
}
