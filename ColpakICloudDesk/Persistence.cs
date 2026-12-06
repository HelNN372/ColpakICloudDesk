using System.Text;
using System.Text.Json;

namespace ColpakICloudDesk;

public static class Diagnostics
{
    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColpakICloudDesk");
    static readonly object Gate = new();
    public static void Write(string operation, Exception? error = null)
    {
        // Never log HTTP bodies, cookie values, URLs with queries or account names.
        try {
            lock (Gate) {
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, "diagnostics.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Move(path, path + ".previous", true);
                string detail = error == null ? "" : $" {error.GetType().FullName} HRESULT=0x{error.HResult:X8}\n{error.StackTrace}";
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} v0.2 {operation}{detail}\n", Encoding.UTF8);
            }
        } catch { /* Logging must never cause another application failure. */ }
    }
}

public sealed class SettingsStore(string folder)
{
    readonly object gate = new();
    string? lastSnapshot;
    readonly JsonSerializerOptions options = new() { WriteIndented = true };
    public string Notice { get; private set; } = "";
    string FilePath => Path.Combine(folder, "devices.json");
    public Settings Load()
    {
        Directory.CreateDirectory(folder);
        Settings? settings = null;
        bool badPrimary = false;
        string temporary = FilePath + ".tmp";
        bool newerTemporary = File.Exists(temporary) && (!File.Exists(FilePath) || File.GetLastWriteTimeUtc(temporary) >= File.GetLastWriteTimeUtc(FilePath));
        var candidates = newerTemporary ? new[] { temporary, FilePath, FilePath + ".bak" } : new[] { FilePath, temporary, FilePath + ".bak" };
        foreach (string path in candidates) {
            if (!File.Exists(path)) continue;
            try {
                settings = Validate(JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)));
                if (path != FilePath) Notice = "Данные восстановлены из резервной копии.";
                break;
            } catch (Exception ex) { Diagnostics.Write("settings.read.failed", ex); if (path == FilePath) badPrimary = true; }
        }
        if (badPrimary) {
            // Preserve a damaged primary file before writing a recovered snapshot.
            File.Move(FilePath, FilePath + $".damaged-{DateTime.UtcNow:yyyyMMddHHmmssfff}", true);
        }
        settings ??= new Settings();
        var known = settings.Accounts.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignored = settings.DetachedProfiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Settings? previous = null;
        try { if (File.Exists(FilePath + ".bak")) previous = Validate(JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath + ".bak"))); }
        catch (Exception ex) { Diagnostics.Write("settings.backup.unavailable", ex); }
        string profiles = Path.Combine(folder, "Profiles");
        int recovered = 0;
        if (Directory.Exists(profiles)) foreach (string dir in Directory.GetDirectories(profiles)) {
            string id = Path.GetFileName(dir);
            if (!ValidId(id) || known.Contains(id) || ignored.Contains(id)) continue;
            // v0.1 could lose the account index while retaining a valid browser profile.
            recovered++;
            var old = previous?.Accounts.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            settings.Accounts.Add(old ?? new Account { Id = id, Label = $"Восстановленный {recovered}" });
            known.Add(id);
        }
        if (recovered > 0) Notice += $" Восстановлены локальные профили: {recovered}. Их можно переименовать через ⋮.";
        lastSnapshot = JsonSerializer.Serialize(settings, options);
        return settings;
    }

    static bool ValidId(string? id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);
    public static Settings Validate(Settings? s)
    {
        if (s == null || s.Accounts == null || s.DetachedProfiles == null) throw new InvalidDataException("Invalid settings");
        if (s.Accounts.Any(a => a == null || !ValidId(a.Id) || a.Label == null || a.Devices == null)
            || s.Accounts.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != s.Accounts.Count)
            throw new InvalidDataException("Invalid account index");
        foreach (var a in s.Accounts) {
            if (a.Devices.Any(d => d == null || string.IsNullOrEmpty(d.Id))) throw new InvalidDataException("Invalid device cache");
            a.Devices = a.Devices.GroupBy(d => d.Id).Select(g => g.Last()).ToList();
        }
        s.Interval = Math.Clamp(s.Interval, 15, 3600);
        s.DetachedProfiles = s.DetachedProfiles.Where(ValidId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return s;
    }

    public void Save(Settings s)
    {
        // The persisted model is authoritative. UI tabs are never used as an account index.
        string json = JsonSerializer.Serialize(s, options);
        lock (gate) { lastSnapshot = json; Commit(json); }
    }

    public void EmergencySave()
    {
        lock (gate) { if (lastSnapshot != null) Commit(lastSnapshot); }
    }

    void Commit(string json)
    {
        Directory.CreateDirectory(folder);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        using (var stream = new FileStream(FilePath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
            stream.Write(bytes); stream.Flush(flushToDisk: true);
        }
        if (File.Exists(FilePath)) File.Replace(FilePath + ".tmp", FilePath, FilePath + ".bak");
        else File.Move(FilePath + ".tmp", FilePath);
    }
}
