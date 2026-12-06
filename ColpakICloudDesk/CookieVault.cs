using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace ColpakICloudDesk;

sealed record SavedCookie(string Name, string Value, string Domain, string Path, DateTime Expires,
    bool IsSession, bool Secure, bool HttpOnly, int SameSite);

static class CookieVault
{
    static byte[] Entropy(string id) => Encoding.UTF8.GetBytes("ColpakICloudDesk.Session.v1:" + id);
    public static void Save(string path, string id, List<CoreWebView2Cookie> cookies)
    {
        var records = cookies.Select(c => new SavedCookie(c.Name, c.Value, c.Domain, c.Path, c.Expires,
            c.IsSession, c.IsSecure, c.IsHttpOnly, (int)c.SameSite)).ToList();
        var clear = JsonSerializer.SerializeToUtf8Bytes(records);
        var encrypted = ProtectedData.Protect(clear, Entropy(id), DataProtectionScope.CurrentUser);
        CryptographicOperations.ZeroMemory(clear);
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
            stream.Write(encrypted); stream.Flush(true);
        }
        File.Move(path + ".tmp", path, true);
    }

    public static async Task Restore(CoreWebView2CookieManager manager, string path, string id)
    {
        if (!File.Exists(path)) return;
        byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy(id), DataProtectionScope.CurrentUser);
        List<SavedCookie> records;
        try { records = JsonSerializer.Deserialize<List<SavedCookie>>(clear) ?? []; }
        finally { CryptographicOperations.ZeroMemory(clear); }
        var existing = await manager.GetCookiesAsync(null);
        var keys = existing.Select(c => (c.Name, c.Domain, c.Path)).ToHashSet();
        foreach (var saved in records) {
            if (keys.Contains((saved.Name, saved.Domain, saved.Path))) continue;
            if (!saved.IsSession && saved.Expires.ToUniversalTime() <= DateTime.UtcNow) continue;
            // Only cookies from Apple's authentication and iCloud services are restored.
            string host = saved.Domain.TrimStart('.');
            if (!AppleHost(host)) continue;
            try {
                var cookie = manager.CreateCookie(saved.Name, saved.Value, saved.Domain, saved.Path);
                cookie.IsSecure = saved.Secure; cookie.IsHttpOnly = saved.HttpOnly;
                if (!saved.IsSession) cookie.Expires = saved.Expires;
                if (Enum.IsDefined(typeof(CoreWebView2CookieSameSiteKind), saved.SameSite)) cookie.SameSite = (CoreWebView2CookieSameSiteKind)saved.SameSite;
                manager.AddOrUpdateCookie(cookie);
            } catch (ArgumentException) { Diagnostics.Write("session.cookie.skipped"); }
        }
    }

    static bool AppleHost(string host) => new[] { "apple.com", "icloud.com", "icloud.com.cn" }
        .Any(suffix => host.Equals(suffix, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase));
}
