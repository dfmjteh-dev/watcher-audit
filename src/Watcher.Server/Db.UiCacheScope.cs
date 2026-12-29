using System.Security.Cryptography;
using System.Text.Json;

namespace Watcher.Server;

public sealed partial class Db
{
    // В браузер уходит только хэш текущей области прав, без имён чужих хостов.
    public string UiCacheScope(User user)
    {
        var hosts = new List<object?[]>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,group_id,activity_epoch FROM hosts ORDER BY id";
        using (var r = cmd.ExecuteReader())
            while (r.Read()) hosts.Add([r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3)]);
        object?[] scope = [user.Id, user.Username, user.Role, user.CanExport, user.CanManagePhones, UserGroupIds(user.Id).Order().ToArray(), hosts];
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope)));
    }
}
