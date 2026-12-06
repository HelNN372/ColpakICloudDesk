using ColpakICloudDesk;

int checks = 0;
void Check(bool ok, string description) { if (!ok) throw new Exception(description); checks++; }
var now = DateTimeOffset.UtcNow;
var account = new Account();
var first = DeviceReader.Parse("""{"statusCode":"200","content":[{"id":"one","name":"iPhone","deviceStatus":"200","lostModeEnabled":true,"batteryLevel":0.75,"location":{"timeStamp":1796558800000}}]}""", now)!;
Check(first.Count == 1 && first[0].Lost == "Включён" && first[0].Battery == "75%", "Basic data");
Check(DeviceReader.Merge(account, first).Count == 0, "First snapshot is baseline, not a notification");
var second = DeviceReader.Parse("""{"content":[{"id":"one","name":"renamed"},{"id":"two","name":"renamed","lostModeEnabled":false,"lostModePending":true,"batteryLevel":null,"location":{"timeStamp":null}}]}""", now)!;
Check(second[1].Battery == "—" && second[1].Lost == "Ожидает включения", "Unknown and pending fields");
var added = DeviceReader.Merge(account, second);
Check(added.Count == 1 && added[0].Id == "two", "Identify by ID, not display name");
Check(account.Devices.Single(d => d.Id == "one").Name == "renamed", "Rename updates same device");
Check(DeviceReader.Merge(account, second).Count == 0, "No duplicate notifications");
DeviceReader.Merge(account, []);
Check(account.Devices.Count == 2 && account.Devices.All(d => !d.InLastResponse), "Missing records are retained as unconfirmed");
Check(DeviceReader.Parse("""{"statusCode":401,"content":[]}""", now) == null, "Authentication failure cannot become a snapshot");
Check(DeviceReader.Parse("""{"content":[{"name":"bad"}]}""", now) == null, "Malformed entry rejected");
Check(DeviceReader.Parse("""{"error":"login"}""", now) == null, "Unrecognized format rejected");
var unknown = DeviceReader.Parse("""{"content":[{"id":"x","batteryLevel":"bad","lostModeCapable":true,"location":null}]}""", now)![0];
Check(unknown.Lost == "Неизвестно" && unknown.Battery == "—", "Capability is not lost status");
Check(DeviceReader.IsDeviceResponse("https://p123-fmipweb.icloud.com/fmipservice/client/web/refreshClient?x=1"), "Apple API matched");
Check(!DeviceReader.IsDeviceResponse("https://icloud.com.evil.example/fmipservice/client/web/refreshClient"), "Other host rejected");
Check(!DeviceReader.IsDeviceResponse("http://icloud.com/fmipservice/client/web/refreshClient"), "Plain HTTP rejected");
Check(!DeviceReader.IsDeviceResponse("https://www.icloud.com/find/"), "HTML page is not a device response");
var separate = new Account();
DeviceReader.Merge(separate, DeviceReader.Parse("""{"content":[{"id":"one","name":"other account"}]}""", now)!);
Check(account.Devices.Single(d => d.Id == "one").Name == "renamed", "Account isolation");
var testRoot = Path.Combine(Path.GetTempPath(), "colpak-persistence-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
Diagnostics.Folder = Path.Combine(testRoot, "logs");
try {
    string roundTrip = Path.Combine(testRoot, "roundtrip");
    var config = new Settings { Accounts = [account, separate], Interval = 45 };
    var store = new SettingsStore(roundTrip);
    store.Save(config);
    var loaded = new SettingsStore(roundTrip).Load();
    Check(loaded.Accounts.Count == 2 && loaded.Interval == 45 && loaded.Accounts[0].Devices.Count == 2, "All accounts and cached devices survive restart before browser initialization");
    config.Accounts.Add(new Account { Label = "Third account" });
    store.Save(config);
    string main = Path.Combine(roundTrip, "devices.json");
    Check(File.Exists(main + ".bak"), "Atomic replacement retains previous snapshot");
    File.WriteAllText(main, "{broken");
    var recovered = new SettingsStore(roundTrip).Load();
    Check(recovered.Accounts.Count == 2 && recovered.Interval == 45, "Corrupted main file recovers from valid backup");
    Check(Directory.GetFiles(roundTrip, "*.damaged-*").Length == 1, "Damaged file preserved for recovery");

    string pending = Path.Combine(testRoot, "pending");
    var pendingStore = new SettingsStore(pending);
    pendingStore.Save(new Settings { Accounts = [new Account { Label = "Before" }] });
    var pendingConfig = new Settings { Accounts = [new Account { Label = "After" }, new Account { Label = "Added before interruption" }] };
    File.WriteAllText(Path.Combine(pending, "devices.json.tmp"), System.Text.Json.JsonSerializer.Serialize(pendingConfig));
    File.SetLastWriteTimeUtc(Path.Combine(pending, "devices.json.tmp"), DateTime.UtcNow.AddSeconds(1));
    Check(new SettingsStore(pending).Load().Accounts.Count == 2, "Completed temporary snapshot survives interruption before rename");
    File.WriteAllText(Path.Combine(pending, "devices.json.tmp"), "{unfinished");
    Check(new SettingsStore(pending).Load().Accounts.Single().Label == "Before", "Incomplete temporary write does not destroy valid primary");

    string orphan = Path.Combine(testRoot, "profiles");
    string orphanId = Guid.NewGuid().ToString("N");
    string ignoredId = Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(Path.Combine(orphan, "Profiles", orphanId));
    Directory.CreateDirectory(Path.Combine(orphan, "Profiles", ignoredId));
    var orphanStore = new SettingsStore(orphan);
    orphanStore.Save(new Settings { DetachedProfiles = [ignoredId] });
    var orphans = new SettingsStore(orphan).Load();
    Check(orphans.Accounts.Count == 1 && orphans.Accounts[0].Id == orphanId, "Lost v0.1 index recovers profile without resurrecting intentionally removed account");
    Check(orphans.DetachedProfiles.Contains(ignoredId), "Profile removal marker persists");

    string pressure = Path.Combine(testRoot, "write-failure");
    var pressureStore = new SettingsStore(pressure);
    pressureStore.Save(new Settings { Interval = 60, Accounts = [new Account { Label = "Keep" }] });
    Directory.CreateDirectory(Path.Combine(pressure, "devices.json.tmp"));
    bool writeFailed = false;
    try { pressureStore.Save(new Settings { Interval = 120, Accounts = [new Account { Label = "Latest" }] }); } catch (IOException) { writeFailed = true; }
    catch (UnauthorizedAccessException) { writeFailed = true; }
    Check(writeFailed && new SettingsStore(pressure).Load().Accounts.Single().Label == "Keep", "Failed temporary write preserves committed file");
    Directory.Delete(Path.Combine(pressure, "devices.json.tmp"));
    pressureStore.EmergencySave();
    Check(new SettingsStore(pressure).Load().Accounts.Single().Label == "Latest", "Emergency save retries latest complete snapshot without reading live UI collections");

    bool invalid = false;
    try { SettingsStore.Validate(new Settings { Accounts = [new Account { Id = "../escape" }] }); } catch (InvalidDataException) { invalid = true; }
    Check(invalid, "Malformed profile path rejected");
} finally { Directory.Delete(testRoot, true); }
Console.WriteLine($"PASS: {checks} checks");
