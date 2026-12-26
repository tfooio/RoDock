using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoDock;

/// Result of parsing a user-pasted Place ID, game URL, or private server link.
public record ParsedGameInput(long? PlaceId, string? PrivateServerLink);

/// A game entry returned by Roblox's public search or explore APIs.
public record GameEntry(long PlaceId, long UniverseId, string Name, int Playing, int LikePercent, string? Thumb)
{
    public string PlayingText => Playing >= 1_000_000 ? $"{Playing / 1_000_000.0:0.#}M" : Playing >= 1_000 ? $"{Playing / 1_000.0:0.#}K" : Playing.ToString();
    public string Meta => LikePercent > 0 ? $"{PlayingText} playing · {LikePercent}% liked" : $"{PlayingText} playing";
}

/// One selectable Roblox client build (Version == null means "follow latest").
public record RobloxVersionOption(string? Version, string Label, string Note, bool Archived, bool Selected);

/// The cookie was rejected by Roblox: stop retrying, the user must re-add the account.
public class AuthException() : Exception("Cookie expired. Re-add the account.");

/// Windows has no handler for roblox-player: links, so nothing can be launched. Retrying won't help.
public class RobloxNotInstalledException() : Exception("Roblox is not installed. Install it from roblox.com, then press Start.");

public static class Roblox
{
    // Redirects are followed by hand in Send() so the cookie can never be forwarded to a non-Roblox host.
    internal static HttpClient Http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    static readonly ConcurrentDictionary<string, string> Csrf = new();
    static readonly ConcurrentDictionary<long, (string Name, string? Icon, string? Thumb)> Games = new();
    static Mutex? _multi;

    static HttpRequestMessage Req(HttpMethod method, string url, string cookie)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.TryAddWithoutValidation("Cookie", ".ROBLOSECURITY=" + cookie);
        r.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");
        return r;
    }

    /// Only https://roblox.com and its subdomains may ever receive the cookie.
    public static bool IsRoblox(Uri u) => u.Scheme == Uri.UriSchemeHttps && (u.Host == "roblox.com" || u.Host.EndsWith(".roblox.com", StringComparison.Ordinal));

    /// Authenticated request. Handles Roblox's CSRF dance (403 + x-csrf-token, then resend) and maps 401 to AuthException.
    static async Task<HttpResponseMessage> Send(HttpMethod method, string url, string cookie, string? json = null)
    {
        if (!IsRoblox(new Uri(url))) throw new InvalidOperationException("Refusing to send the cookie to a non-Roblox address.");

        async Task<HttpResponseMessage> Once(string target)
        {
            var r = Req(method, target, cookie);
            if (method == HttpMethod.Post) r.Content = new StringContent(json ?? "", Encoding.UTF8, "application/json");
            if (Csrf.TryGetValue(cookie, out var t)) r.Headers.TryAddWithoutValidation("x-csrf-token", t);
            return await Http.SendAsync(r);
        }

        var res = await Once(url);
        if (res.StatusCode == System.Net.HttpStatusCode.Forbidden && res.Headers.TryGetValues("x-csrf-token", out var fresh))
        {
            Csrf[cookie] = fresh.First();
            res.Dispose();
            res = await Once(url);
        }

        // Only GETs follow redirects (the game page does), and only to Roblox.
        for (var hops = 0; method == HttpMethod.Get && res.Headers.Location is { } loc && (int)res.StatusCode is >= 300 and < 400; hops++)
        {
            var next = loc.IsAbsoluteUri ? loc : new Uri(new Uri(url), loc);
            res.Dispose();
            if (hops >= 5 || !IsRoblox(next)) throw new InvalidOperationException("Blocked a redirect away from roblox.com.");
            url = next.ToString();
            res = await Once(url);
        }

        if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized) { res.Dispose(); throw new AuthException(); }
        return res;
    }

    /// Id and name of the account the cookie belongs to; throws AuthException if the cookie is bad.
    public static async Task<(long Id, string Name)> GetUser(string cookie)
    {
        using var res = await Send(HttpMethod.Get, "https://users.roblox.com/v1/users/authenticated", cookie);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("id").GetInt64(), doc.RootElement.GetProperty("name").GetString()!);
    }

    /// True/false = whether the account is currently in a game. Presence can lag a little behind reality.
    public static async Task<bool> IsInGame(string cookie, long userId)
    {
        using var res = await Send(HttpMethod.Post, "https://presence.roblox.com/v1/presence/users", cookie, $"{{\"userIds\":[{userId}]}}");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("userPresences")[0].GetProperty("userPresenceType").GetInt32() == 2;
    }

    public static async Task<bool> IsOnline()
    {
        try
        {
            using var res = await Http.GetAsync("https://www.roblox.com", HttpCompletionOption.ResponseHeadersRead);
            return res.IsSuccessStatusCode || (int)res.StatusCode is >= 300 and < 400;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) { return false; }
    }

    static async Task<string> GetAuthTicket(string cookie)
    {
        using var res = await Send(HttpMethod.Post, "https://auth.roblox.com/v1/authentication-ticket", cookie);
        if (!res.Headers.TryGetValues("rbx-authentication-ticket", out var ticket))
            throw new InvalidOperationException($"Roblox gave no login ticket (HTTP {(int)res.StatusCode}).");
        return ticket.First();
    }

    /// Removes Private Use Area / replacement characters that render as missing-glyph tofu boxes in Roblox game titles.
    public static string CleanGameName(string name) =>
        Regex.Replace(name, @"[\uE000-\uF8FF\uFFFD\u200B-\u200D\uFE0E\uFE0F]", "").Trim();

    /// Extracts a Place ID and/or private server link from a raw ID, Roblox game URL, or share link.
    public static ParsedGameInput ParseGameInput(string? raw)
    {
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s)) return new(null, null);

        if (ShareCode(s) is not null) return new(null, s);

        if (Regex.Match(s, @"/games/(\d+)") is { Success: true } gm && long.TryParse(gm.Groups[1].Value, out var gid) && gid > 0)
            return new(gid, LinkCode(s) is not null ? s : null);

        if (Regex.Match(s, @"(?:placeId|placeid)=(\d+)") is { Success: true } pm && long.TryParse(pm.Groups[1].Value, out var pid) && pid > 0)
            return new(pid, LinkCode(s) is not null ? s : null);

        var digits = Regex.Replace(s, @"[\s,_]+", "");
        if (long.TryParse(digits, out var direct) && direct > 0)
            return new(direct, null);

        return new(null, null);
    }

    static string? LinkCode(string? link) => link is null ? null : Regex.Match(link, @"privateServerLinkCode=([^&\s]+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// The code of a new-style private server link (roblox.com/share?code=...&type=Server), or null if it isn't one.
    public static string? ShareCode(string? link) =>
        link is not null && link.Contains("type=Server", StringComparison.OrdinalIgnoreCase) && Regex.Match(link, @"roblox\.com/share\?[^#\s]*\bcode=([\w-]{8,64})") is { Success: true } m
            ? m.Groups[1].Value : null;

    /// Turns a new-style share link into the place and the old-style link code that the launch needs.
    public static async Task<(long PlaceId, string LinkCode)> ResolveShareLink(string cookie, string shareCode)
    {
        using var res = await Send(HttpMethod.Post, "https://apis.roblox.com/sharelinks/v1/resolve-link", cookie, $"{{\"linkId\":\"{shareCode}\",\"linkType\":\"Server\"}}");
        var body = await res.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var d = doc.RootElement.GetProperty("privateServerInviteData");
            return (d.GetProperty("placeId").GetInt64(), d.GetProperty("linkCode").GetString()!);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Field names only (never values), so the message helps debugging without leaking codes.
            string keys;
            try { keys = string.Join(",", JsonDocument.Parse(body).RootElement.EnumerateObject().Select(p => p.Name)); } catch { keys = "not JSON"; }
            throw new InvalidOperationException($"Could not resolve the private server share link (HTTP {(int)res.StatusCode}, response fields: {keys}). It may be expired, not for this account, or Roblox changed the format.");
        }
    }

    // The access code only exists inside the game page's HTML, so this breaks if Roblox redesigns that page.
    static async Task<string> GetAccessCode(string cookie, long placeId, string linkCode)
    {
        using var res = await Send(HttpMethod.Get, $"https://www.roblox.com/games/{placeId}?privateServerLinkCode={linkCode}", cookie);
        var m = Regex.Match(await res.Content.ReadAsStringAsync(), @"joinPrivateGame\(\d+,\s*'([\w-]+)'");
        return m.Success ? m.Groups[1].Value
            : throw new InvalidOperationException("Could not read the private server access code (bad link, or Roblox changed the page).");
    }

    static string BuildPlaceLauncherUrl(long placeId, string? accessCode, string? linkCode, string trackerId) =>
        accessCode is null
            ? $"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame&browserTrackerId={trackerId}&placeId={placeId}&isPlayTogetherGame=false"
            : $"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestPrivateGame&placeId={placeId}&accessCode={accessCode}&linkCode={linkCode}";

    public static string BuildLaunchUri(string ticket, long placeId, string? accessCode, string? linkCode, string trackerId, long launchTimeMs)
    {
        var request = BuildPlaceLauncherUrl(placeId, accessCode, linkCode, trackerId);
        return $"roblox-player:1+launchmode:play+gameinfo:{ticket}+launchtime:{launchTimeMs}+placelauncherurl:{Uri.EscapeDataString(request)}" +
               $"+browsertrackerid:{trackerId}+robloxLocale:en_us+gameLocale:en_us+channel:+LaunchExp:InApp";
    }

    /// Direct client arguments for a pinned Roblox build: bypasses RobloxPlayerBeta's URI bootstrapper so it does not auto-update to the latest build.
    public static string[] BuildDirectArgs(string ticket, long placeId, string? accessCode, string? linkCode, string trackerId, long launchTimeMs) =>
    [
        "--app",
        "-t", ticket,
        "-j", BuildPlaceLauncherUrl(placeId, accessCode, linkCode, trackerId),
        "-b", trackerId,
        $"--launchtime={launchTimeMs}",
        "--rloc", "en_us",
        "--gloc", "en_us",
    ];

    public static bool IsProtocolRegistered(string scheme)
    {
        using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"{scheme}\shell\open\command");
        return key is not null;
    }

    static HashSet<int> RobloxPids()
    {
        var ids = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("RobloxPlayerBeta"))
            using (p) ids.Add(p.Id);
        return ids;
    }

    static bool IsInstalling()
    {
        var procs = Process.GetProcessesByName("RobloxPlayerInstaller");
        var any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    static readonly string VersionsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");
    static readonly string DataDir = Environment.GetEnvironmentVariable("RODOCK_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RoDock");
    static readonly string ArchivedVersionsDir = Path.Combine(DataDir, "versions");

    /// The newest Roblox client's exe if it is installed, else null (offline, or the update is not downloaded yet).
    /// Going through Windows' roblox-player: handler instead starts whatever older build it was registered to, which then updates and
    /// hands the launch on, and that is where the stub, the double launches and the stale idle copies came from.
    static readonly string PinFile = Path.Combine(DataDir, "roblox-version.txt");

    public static string? PinnedVersion =>
        File.Exists(PinFile) && File.ReadAllText(PinFile).Trim() is { Length: > 0 } pin ? pin : null;

    public static bool IsArchived(string? version) => PlayerExe(version, ArchivedVersionsDir) is not null;

    public static void SetPinnedVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            if (File.Exists(PinFile)) File.Delete(PinFile);
            return;
        }
        version = version.Trim();
        if (!Regex.IsMatch(version, "^version-[0-9a-f]{8,32}$"))
            throw new ArgumentException("Version must look like version-xxxxxxxxxxxxxxxx.");
        Directory.CreateDirectory(Path.GetDirectoryName(PinFile)!);
        File.WriteAllText(PinFile, version);
    }

    /// Lists "Follow latest" followed by all locally installed or protected Roblox builds, newest first.
    public static List<RobloxVersionOption> InstalledVersions() => InstalledVersions(VersionsDir, ArchivedVersionsDir, PinnedVersion);

    internal static List<RobloxVersionOption> InstalledVersions(string versionsDir, string archivedDir, string? pinned)
    {
        var found = new Dictionary<string, (DateTime Written, bool Archived)>(StringComparer.OrdinalIgnoreCase);

        void Scan(string dir, bool archived)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.EnumerateDirectories(dir, "version-*"))
            {
                var name = Path.GetFileName(sub);
                if (PlayerExe(name, dir) is not { } exe) continue;
                var written = File.GetLastWriteTime(exe);
                if (found.TryGetValue(name, out var prev))
                    found[name] = (written > prev.Written ? written : prev.Written, prev.Archived || archived);
                else
                    found[name] = (written, archived);
            }
        }

        Scan(archivedDir, true);
        Scan(versionsDir, false);

        var list = new List<RobloxVersionOption>
        {
            new(null, "Follow latest", "Auto-updates when Roblox releases a new build", false, pinned is null)
        };

        foreach (var kv in found.OrderByDescending(x => x.Value.Written))
        {
            var note = kv.Value.Archived ? $"{kv.Value.Written:MMM d, yyyy} · Protected copy" : $"{kv.Value.Written:MMM d, yyyy}";
            list.Add(new(kv.Key, kv.Key, note, kv.Value.Archived, string.Equals(kv.Key, pinned, StringComparison.OrdinalIgnoreCase)));
        }

        if (pinned is not null && !found.ContainsKey(pinned))
            list.Add(new(pinned, pinned, "Not installed on this PC", false, true));

        return list;
    }

    /// Copies an installed version into %APPDATA%\RoDock\versions\ so browser updates cannot wipe it.
    public static Task ArchiveVersion(string version) => ArchiveVersion(version, VersionsDir, ArchivedVersionsDir);

    internal static Task ArchiveVersion(string version, string versionsDir, string archivedDir) => Task.Run(() =>
    {
        if (PlayerExe(version, versionsDir) is null)
            throw new InvalidOperationException($"{version} is not installed in Roblox's Versions folder.");
        var src = Path.Combine(versionsDir, version);
        var dst = Path.Combine(archivedDir, version);
        var tmp = dst + ".tmp";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        CopyDirectory(src, tmp);
        if (Directory.Exists(dst)) Directory.Delete(dst, true);
        Directory.Move(tmp, dst);
    });

    public static void DeleteArchivedVersion(string version)
    {
        if (!Regex.IsMatch(version, "^version-[0-9a-f]{8,32}$")) return;
        var dst = Path.Combine(ArchivedVersionsDir, version);
        if (Directory.Exists(dst)) Directory.Delete(dst, true);
    }

    public static void OpenVersionsFolder()
    {
        Directory.CreateDirectory(VersionsDir);
        Process.Start(new ProcessStartInfo(VersionsDir) { UseShellExecute = true });
    }

    static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            // Omit the updater inside RoDock's protected copy so WindowsUpdateController cannot spawn it to overwrite or relaunch a newer build.
            if (name.Equals("RobloxPlayerInstaller.exe", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    /// A version named in roblox-version.txt (e.g. version-f0ea5da9412f4e35) is used instead of the latest; delete the file to follow the latest again.
    /// Checks the protected copy first, then Roblox's Versions folder. A pin that isn't installed fails the launch rather than silently running another build.
    internal static async Task<string?> WantedPlayerExe()
    {
        if (PinnedVersion is { } pin)
        {
            if (PlayerExe(pin, ArchivedVersionsDir) is { } archived)
            {
                // Strip RobloxPlayerInstaller.exe from any protected copy created by an earlier RoDock build.
                var updater = Path.Combine(Path.GetDirectoryName(archived)!, "RobloxPlayerInstaller.exe");
                try { if (File.Exists(updater)) File.Delete(updater); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return archived;
            }
            return PlayerExe(pin, VersionsDir) ?? throw new InvalidOperationException($"Pinned Roblox {pin} is not installed");
        }
        return await LatestPlayerExe();
    }

    static async Task<string?> LatestPlayerExe()
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync("https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer"));
            return PlayerExe(doc.RootElement.GetProperty("clientVersionUpload").GetString(), VersionsDir);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { return null; }
    }

    /// The version name becomes part of a path, so it must look like Roblox's own ("version-" + hex).
    internal static string? PlayerExe(string? version, string versionsDir) =>
        version is not null && Regex.IsMatch(version, "^version-[0-9a-f]{8,32}$") && Path.Combine(versionsDir, version, "RobloxPlayerBeta.exe") is var exe && File.Exists(exe) ? exe : null;

    static readonly TimeSpan StubLifetime = TimeSpan.FromSeconds(10);

    /// Clients not in `before` that have outlived the update stub.
    static int[] Settled(HashSet<int> before)
    {
        var ids = new List<int>();
        foreach (var p in Process.GetProcessesByName("RobloxPlayerBeta"))
            using (p)
                try { if (!before.Contains(p.Id) && DateTime.UtcNow - p.StartTime.ToUniversalTime() > StubLifetime) ids.Add(p.Id); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // exited meanwhile
        return [.. ids];
    }

    /// Starts Roblox for the account and returns the client's process ids (and its log, when it was an existing client that took the join).
    // shortcut: new clients are found by diffing process ids, so a Roblox started by another app in the same few seconds could be mistaken for ours.
    public static async Task<(int[] Pids, ClientLog? Log)> Launch(string cookie, long placeId, string? privateLink, long userId, CancellationToken ct = default)
    {
        if (!IsProtocolRegistered("roblox-player")) throw new RobloxNotInstalledException();

        string? access = null, code = LinkCode(privateLink);
        if (!string.IsNullOrWhiteSpace(privateLink))
        {
            if (ShareCode(privateLink) is { } share) (placeId, code) = await ResolveShareLink(cookie, share);
            if (code is null) throw new ArgumentException("Private server link must be a roblox.com/share?code=...&type=Server link or contain privateServerLinkCode=...");
            access = await GetAccessCode(cookie, placeId, code);
        }

        ct.ThrowIfCancellationRequested();
        var ticket = await GetAuthTicket(cookie);
        ct.ThrowIfCancellationRequested();
        var tracker = $"{Random.Shared.Next(100000, 175000)}{Random.Shared.Next(100000, 900000)}";
        var launchTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var uri = BuildLaunchUri(ticket, placeId, access, code, tracker, launchTimeMs);
        // Windows hands this string to Roblox's registered handler; whitespace could smuggle extra command-line arguments.
        if (uri.Any(char.IsWhiteSpace)) throw new InvalidOperationException("Refusing to launch: unexpected characters in the launch link.");

        // Best effort: a settings file that can't be written must never stop an account from joining.
        try { RobloxSettings.Default.Apply(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        var before = RobloxPids();
        var existing = before.Select(pid => (Pid: pid, Log: ClientLog.For(pid))).Where(x => x.Log is not null).ToList();
        foreach (var x in existing) x.Log!.SeekToEnd(); // skip prior lines in O(1) without reading hundreds of MB
        if (await WantedPlayerExe() is { } exe)
        {
            var psi = new ProcessStartInfo(exe);
            if (PinnedVersion is not null)
                foreach (var arg in BuildDirectArgs(ticket, placeId, access, code, tracker, launchTimeMs)) psi.ArgumentList.Add(arg);
            else
                psi.ArgumentList.Add(uri); // the same command line Roblox's own installer uses
            Process.Start(psi);
        }
        else Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); // not installed yet: the registered launcher downloads it

        // Roblox's launch link often starts a stale stub first (it starts the installer and exits after 3-7 s); the installer then
        // starts the real client 10-60 s later. So only a client that has been alive StubLifetime counts, and we keep waiting (up to
        // 2 min) while the installer runs. Returning the stub made the caller think it crashed and launch a second copy.
        var stubSeen = false;
        try
        {
            for (var i = 0; i < 120; i++)
            {
                await Task.Delay(1000, ct);
                if (Settled(before) is { Length: > 0 } alive) return (alive, null);
                stubSeen |= RobloxPids().Except(before).Any();
                if (NoNewClient(i, stubSeen, IsInstalling())) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Clean up any client we just spawned so Stop/Rejoin never leaves an orphan behind.
            foreach (var pid in RobloxPids().Except(before))
                try { using var p = Process.GetProcessById(pid); if (p.ProcessName == "RobloxPlayerBeta") p.Kill(true); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
        // Roblox keeps an idle "tray" copy of itself after a client closes. The launch link hands the join to that copy (the stub it
        // starts exits at once), so no new client appears even though the account is joining. Failing here made RoDock launch again,
        // and that second launch's updater closed the copy that was already in the game. So look for the existing client that logged
        // this account joining; with none, return no pids and let the presence check decide.
        // shortcut: the same account joining by another route inside this window would be taken for this launch.
        var took = existing.Where(x => x.Log!.Poll().Any(e => e.Kind == LogKind.Join && e.UserId == userId)).ToList();
        return (took.Select(x => x.Pid).ToArray(), took.Select(x => x.Log).FirstOrDefault());
    }

    /// True once waiting for a new client is pointless: nothing is updating, and either only a throwaway stub came and went
    /// (15 s covers a first client that is still settling) or nothing appeared at all for 30 s.
    internal static bool NoNewClient(int second, bool stubSeen, bool installing) => !installing && (stubSeen ? second >= 15 : second >= 30);

    // --- pictures and names (public data, no login needed) ---

    static async Task<string?> ImageUrl(string url)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            return doc.RootElement.GetProperty("data")[0].GetProperty("imageUrl").GetString();
        }
        catch { return null; }
    }

    public static Task<string?> AvatarUrl(long userId) =>
        ImageUrl($"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={userId}&size=150x150&format=Png&isCircular=false");

    /// The wide (16:9) game screenshot used as the tile art.
    static async Task<string?> GameThumb(long universe)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://thumbnails.roblox.com/v1/games/multiget/thumbnails?universeIds={universe}&countPerUniverse=1&defaults=true&size=768x432&format=Png&isCircular=false"));
            return doc.RootElement.GetProperty("data")[0].GetProperty("thumbnails")[0].GetProperty("imageUrl").GetString();
        }
        catch { return null; }
    }

    /// Batch-fetches 16:9 game thumbnails for a list of universe IDs.
    static async Task<Dictionary<long, string>> GameThumbs(IEnumerable<long> universeIds)
    {
        var ids = universeIds.Where(id => id > 0).Distinct().Take(30).ToList();
        var map = new Dictionary<long, string>();
        if (ids.Count == 0) return map;
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(
                $"https://thumbnails.roblox.com/v1/games/multiget/thumbnails?universeIds={string.Join(",", ids)}&countPerUniverse=1&defaults=true&size=480x270&format=Png&isCircular=false"));
            foreach (var item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                var uid = item.GetProperty("universeId").GetInt64();
                var thumbs = item.GetProperty("thumbnails");
                if (thumbs.GetArrayLength() > 0 && thumbs[0].TryGetProperty("imageUrl", out var u) && u.GetString() is { Length: > 0 } url)
                    map[uid] = url;
            }
        }
        catch { }
        return map;
    }

    static int LikePct(JsonElement el)
    {
        long up = el.TryGetProperty("totalUpVotes", out var u) ? u.GetInt64() : 0;
        long down = el.TryGetProperty("totalDownVotes", out var d) ? d.GetInt64() : 0;
        return up + down > 0 ? (int)Math.Round(100.0 * up / (up + down)) : 0;
    }

    static readonly ConcurrentDictionary<string, List<GameEntry>> ExploreCache = new();
    static readonly string BrowserSession = Guid.NewGuid().ToString();

    /// Public Roblox game search (no auth needed). Also supports pasting a Place ID or game URL directly.
    public static async Task<List<GameEntry>> SearchGames(string query)
    {
        var parsed = ParseGameInput(query);
        if (parsed.PlaceId is { } pid)
        {
            if (await GameInfo(pid) is { } info)
                return [new GameEntry(pid, 0, info.Name, 0, 0, info.Thumb)];
        }

        var raw = new List<(long PlaceId, long UniverseId, string Name, int Playing, int Like)>();
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://apis.roblox.com/search-api/omni-search?searchQuery={Uri.EscapeDataString(query.Trim())}&pageType=all&sessionId={BrowserSession}"));
        if (doc.RootElement.TryGetProperty("searchResults", out var groups))
        {
            foreach (var g in groups.EnumerateArray())
            {
                if (!g.TryGetProperty("contents", out var contents)) continue;
                foreach (var c in contents.EnumerateArray())
                {
                    if (!c.TryGetProperty("rootPlaceId", out var rp) || !c.TryGetProperty("universeId", out var uv)) continue;
                    var placeId = rp.GetInt64();
                    var uniId = uv.GetInt64();
                    var name = c.TryGetProperty("name", out var n) ? CleanGameName(n.GetString() ?? "") : "";
                    var playing = c.TryGetProperty("playerCount", out var p) ? p.GetInt32() : 0;
                    if (placeId > 0 && name.Length > 0 && raw.All(x => x.PlaceId != placeId))
                        raw.Add((placeId, uniId, name, playing, LikePct(c)));
                    if (raw.Count >= 24) break;
                }
                if (raw.Count >= 24) break;
            }
        }
        var thumbs = await GameThumbs(raw.Select(x => x.UniverseId));
        return raw.Select(x => new GameEntry(x.PlaceId, x.UniverseId, x.Name, x.Playing, x.Like, thumbs.GetValueOrDefault(x.UniverseId))).ToList();
    }

    /// Public Roblox explore sorts (e.g. "top-playing-now", "top-trending", "up-and-coming"), cached in memory.
    public static async Task<List<GameEntry>> ExploreGames(string sortId)
    {
        if (ExploreCache.TryGetValue(sortId, out var cached)) return cached;

        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://apis.roblox.com/explore-api/v1/get-sorts?sessionId={BrowserSession}"));
        var rawBySort = new Dictionary<string, List<(long PlaceId, long UniverseId, string Name, int Playing, int Like)>>();
        if (doc.RootElement.TryGetProperty("sorts", out var sorts))
        {
            foreach (var s in sorts.EnumerateArray())
            {
                if (!s.TryGetProperty("sortId", out var sidProp) || !s.TryGetProperty("games", out var games)) continue;
                var sid = sidProp.GetString() ?? "";
                if (sid is not ("top-playing-now" or "top-trending" or "up-and-coming")) continue;
                var list = new List<(long, long, string, int, int)>();
                foreach (var g in games.EnumerateArray())
                {
                    if (!g.TryGetProperty("rootPlaceId", out var rp) || !g.TryGetProperty("universeId", out var uv)) continue;
                    var placeId = rp.GetInt64();
                    var uniId = uv.GetInt64();
                    var name = g.TryGetProperty("name", out var n) ? CleanGameName(n.GetString() ?? "") : "";
                    var playing = g.TryGetProperty("playerCount", out var p) ? p.GetInt32() : 0;
                    if (placeId > 0 && name.Length > 0 && list.All(x => x.Item1 != placeId))
                        list.Add((placeId, uniId, name, playing, LikePct(g)));
                    if (list.Count >= 24) break;
                }
                rawBySort[sid] = list;
            }
        }

        if (!rawBySort.TryGetValue(sortId, out var wanted)) return [];
        var thumbs = await GameThumbs(wanted.Select(x => x.UniverseId));
        var entries = wanted.Select(x => new GameEntry(x.PlaceId, x.UniverseId, x.Name, x.Playing, x.Like, thumbs.GetValueOrDefault(x.UniverseId))).ToList();
        ExploreCache[sortId] = entries;
        return entries;
    }

    public static async Task<(string Name, string? Icon, string? Thumb)?> GameInfo(long placeId)
    {
        if (Games.TryGetValue(placeId, out var cached)) return cached;
        try
        {
            using var u = JsonDocument.Parse(await Http.GetStringAsync($"https://apis.roblox.com/universes/v1/places/{placeId}/universe"));
            var universe = u.RootElement.GetProperty("universeId").GetInt64();
            using var g = JsonDocument.Parse(await Http.GetStringAsync($"https://games.roblox.com/v1/games?universeIds={universe}"));
            var name = CleanGameName(g.RootElement.GetProperty("data")[0].GetProperty("name").GetString()!);
            var icon = await ImageUrl($"https://thumbnails.roblox.com/v1/games/icons?universeIds={universe}&returnPolicy=PlaceHolder&size=150x150&format=Png&isCircular=false");
            var thumb = await GameThumb(universe);
            if (icon is not null && thumb is not null) Games[placeId] = (name, icon, thumb); // a picture that failed to load is asked for again next time
            return (name, icon, thumb);
        }
        catch { return null; }
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hWnd);

    /// Brings the first live Roblox client window for this account to the front. Returns false if none has a window.
    public static bool FocusClient(int[] pids)
    {
        foreach (var pid in pids)
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited || p.ProcessName != "RobloxPlayerBeta" || p.MainWindowHandle == 0) continue;
                if (IsIconic(p.MainWindowHandle)) ShowWindow(p.MainWindowHandle, 9); // SW_RESTORE
                return SetForegroundWindow(p.MainWindowHandle);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return false;
    }

    /// Roblox clients try to acquire "ROBLOX_singletonMutex"; whoever gets it makes the client that already has it close its window.
    /// So we must OWN it (not just create it), or the clients take it and evict each other. Call on one thread (the UI thread): a mutex is released by its owner thread.
    public static void SetMultiInstance(bool on)
    {
        if (on && _multi == null)
        {
            _multi = new Mutex(true, "ROBLOX_singletonMutex", out var created);
            if (!created)
            {
                // It already existed: ours only if nobody holds it (or its holder died), i.e. no Roblox client or other manager is running.
                bool owned;
                try { owned = _multi.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
                if (!owned) { _multi.Dispose(); _multi = null; throw new InvalidOperationException("Another app (or an open Roblox) already holds the multi-instance lock."); }
            }
        }
        else if (!on && _multi != null)
        {
            try { _multi.ReleaseMutex(); } catch (ApplicationException) { } // not owned by this thread
            _multi.Dispose();
            _multi = null;
        }
    }
}
