using System.Text.Json;

namespace ColpakICloudDesk;

public sealed class Device
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Status { get; set; } = "";
    public string Lost { get; set; } = "Неизвестно";
    public string Battery { get; set; } = "—";
    public string Location { get; set; } = "Нет данных";
    public DateTimeOffset Seen { get; set; }
    public bool New { get; set; }
    public bool InLastResponse { get; set; }
}

public sealed class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "Аккаунт";
    public bool Baseline { get; set; }
    public List<Device> Devices { get; set; } = [];
}

public sealed class Settings
{
    public int Interval { get; set; } = 60;
    public List<Account> Accounts { get; set; } = [];
    public List<string> DetachedProfiles { get; set; } = [];
}

public static class DeviceReader
{
    private static string Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    public static bool IsDeviceResponse(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        bool host = u.Host == "icloud.com" || u.Host.EndsWith(".icloud.com", StringComparison.OrdinalIgnoreCase)
            || u.Host == "icloud.com.cn" || u.Host.EndsWith(".icloud.com.cn", StringComparison.OrdinalIgnoreCase);
        return host && (u.AbsolutePath.EndsWith("/fmipservice/client/web/refreshClient", StringComparison.Ordinal)
            || u.AbsolutePath.EndsWith("/fmipservice/client/web/initClient", StringComparison.Ordinal));
    }

    public static List<Device>? Parse(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("statusCode", out var status) && status.ToString() != "200") return null;
        if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return null;
        var result = new List<Device>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            string id = Text(item, "id");
            if (string.IsNullOrWhiteSpace(id)) return null;
            string lost = "Неизвестно";
            if (item.TryGetProperty("lostModeEnabled", out var lm))
                lost = lm.ValueKind == JsonValueKind.True ? "Включён" : lm.ValueKind == JsonValueKind.False ? "Выключен" : "Неизвестно";
            if (item.TryGetProperty("lostModePending", out var pending) && pending.ValueKind == JsonValueKind.True)
                lost = "Ожидает включения";
            string battery = "—";
            if (item.TryGetProperty("batteryLevel", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetDouble(out double n) && n >= 0 && n <= 1)
                battery = $"{Math.Round(n * 100)}%";
            string location = "Нет данных";
            if (item.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object
                && loc.TryGetProperty("timeStamp", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out long stamp)
                && stamp > 0 && stamp < 253402300800000)
                location = DateTimeOffset.FromUnixTimeMilliseconds(stamp).ToLocalTime().ToString("dd.MM HH:mm:ss");
            string code = item.TryGetProperty("deviceStatus", out var ds) ? ds.ToString() : "";
            result.Add(new Device {
                Id = id, Name = Text(item, "name"), Model = Text(item, "deviceDisplayName"),
                Status = code == "200" ? "Доступно" : string.IsNullOrEmpty(code) ? "Неизвестно" : $"Код Apple: {code}",
                Lost = lost, Battery = battery, Location = location, Seen = now, InLastResponse = true
            });
        }
        // A malformed or partial list must not replace known information silently.
        return result.GroupBy(d => d.Id).Select(g => g.Last()).ToList();
    }

    public static List<Device> Merge(Account account, List<Device> received)
    {
        var newDevices = new List<Device>();
        var existing = account.Devices.ToDictionary(d => d.Id);
        foreach (var d in account.Devices) d.InLastResponse = false;
        foreach (var d in received)
        {
            if (existing.TryGetValue(d.Id, out var old)) d.New = old.New;
            else if (account.Baseline) { d.New = true; newDevices.Add(d); }
            existing[d.Id] = d;
        }
        account.Devices = existing.Values.ToList();
        account.Baseline = true;
        return newDevices;
    }
}
