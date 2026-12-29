using System.Text.Json;
using System.Text.Json.Nodes;

namespace Watcher.Uploader;

internal static class CapturePolicyCache
{
    // Один писатель на станцию. Проверка ревизии и замена файла образуют одну операцию.
    private static readonly object Gate = new();

    internal static void Store(string path, JsonElement config, string? hash, CapturePolicy? policy)
    {
        lock (Gate)
        {
            string? previous = File.Exists(path) ? File.ReadAllText(path) : null;
            long last = 0;
            if (previous is not null)
            {
                using var doc = JsonDocument.Parse(previous);
                if (doc.RootElement.TryGetProperty("capturePolicy", out _))
                    last = CapturePolicy.Read(previous).Revision;
            }
            if (policy is not null && policy.Revision < last) return;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string stop = path + ".blocked";
            // Запоздалое повторение последней видео-политики не снимает остановку.
            long blockedAt = 0;
            if (File.Exists(stop) && !long.TryParse(File.ReadAllText(stop), out blockedAt))
                throw new InvalidDataException("invalid capture policy stop marker");
            if (policy is { Mode: not ("video" or "activity") } ||
                (config.ValueKind == JsonValueKind.Object && config.TryGetProperty("captureMode", out var value)
                 && (value.ValueKind != JsonValueKind.String || value.GetString() is not ("video" or "activity"))))
            {
                long floor = Math.Max(blockedAt, Math.Max(last, policy?.Revision ?? 0));
                File.WriteAllText(stop + ".tmp", floor.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(stop + ".tmp", stop, overwrite: true);
                throw new InvalidDataException("unsupported captureMode: capture stopped");
            }
            if (policy is null || config.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(hash))
                throw new InvalidDataException("missing capture policy or config hash");
            if (policy.Revision <= blockedAt) return;
            if (CapturePolicy.Create(policy.Revision, config) != policy)
                throw new InvalidDataException("incomplete capture policy");
            if (last == policy.Revision && CapturePolicy.Read(previous!) != policy)
                throw new InvalidDataException("conflicting capture policy revision");
            var obj = JsonObject.Create(config)!;
            obj["configHash"] = hash;
            obj["capturePolicy"] = JsonSerializer.SerializeToNode(policy);
            string json = obj.ToJsonString();
            if (json != previous)
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            File.Delete(stop);
        }
    }
}
