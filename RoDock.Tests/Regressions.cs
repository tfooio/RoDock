using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using RoDock;

/// One check per bug that was found and fixed. Offline: every HTTP call is answered here, and no Roblox client is started or closed.
static class Regressions
{
    sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<string>> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await reply(r, ct)) };
    }

    const string InGame = "{\"userPresences\":[{\"userPresenceType\":2}]}";

    static void Serve(Func<string, Task<string>> reply) => Roblox.Http = new(new Fake((r, _) => reply(r.RequestUri!.ToString())));

    static Task<string> Online(string url, Func<Task<string>> presence) =>
        url.Contains("presence.") ? presence() : url == "https://www.roblox.com/" ? Task.FromResult("") : throw new HttpRequestException("offline test: " + url);

    static Account Alt() => new() { Name = "alt", Cookie = "fake", UserId = 7, PlaceId = 1 };

    static async Task<bool> Until(Func<bool> done, int ms = 5000)
    {
        for (var t = 0; t < ms && !done(); t += 10) await Task.Delay(10);
        return done();
    }

    static TaskCompletionSource<string> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task Run(Action<bool, string> check)
    {
        var real = Roblox.Http;
        try
        {
            await TimeoutIsRetried(check);
            await StopWhileCheckingNetwork(check);
            await StopWhileCheckingPresence(check);
            await OldRunCannotEndNewRun(check);
            await UnreadablePresenceKeepsClient(check);
            await FirstErrorDecides(check);
            await StopClosesPausedClient(check);
            await StatusFitsDiscord(check);
            await SlowGameLookup(check);
            await SlowShareLink(check);
            await MissingPictureIsNotCached(check);
            UptimeIgnoresRemovedAccounts(check);
        }
        finally { Roblox.Http = real; }

        check(Supervisor.FirstFailure([new(LogKind.Failure, 285), new(LogKind.Join, null)]) is null, "an error followed by a new join is a teleport, not a failed join");
        check(Supervisor.FirstFailure([new(LogKind.Join, null), new(LogKind.Failure, 2)])?.Reason == "Error 2 (ConnectErrors)", "an error after the join still counts");
        FailedSaveKeepsAccounts(check);
    }

    // HttpClient reports its own timeout as a cancellation, which was mistaken for the user pressing Stop.
    static async Task TimeoutIsRetried(Action<bool, string> check)
    {
        Roblox.Http = new(new Fake(async (r, ct) => { if (r.RequestUri!.Host != "www.roblox.com") await Task.Delay(-1, ct); return ""; })) { Timeout = TimeSpan.FromMilliseconds(300) };
        var sup = new Supervisor { Launch = async (a, _) => { await Roblox.ResolveShareLink(a.Cookie, "code"); return ([], null); } };
        var acc = Alt();
        sup.Start(acc);
        check(await Until(() => acc.StatusKind == Kind.Warn, 3000), $"a request that times out during launch is retried (stuck at '{acc.Status}')");
        await sup.Stop(acc);
    }

    static async Task StopWhileCheckingNetwork(Action<bool, string> check)
    {
        var gate = Gate();
        Serve(_ => gate.Task);
        var sup = new Supervisor();
        var acc = Alt();
        sup.Start(acc);
        await sup.Stop(acc);
        gate.SetException(new HttpRequestException("offline"));
        await Task.Delay(200);
        check(acc.Status == "Stopped", $"Stop during the network check stays stopped (shows '{acc.Status}')");
    }

    static async Task StopWhileCheckingPresence(Action<bool, string> check)
    {
        var gate = Gate();
        var asked = false;
        Serve(url => Online(url, () => { asked = true; return gate.Task; }));
        var sup = new Supervisor { Tick = TimeSpan.FromMilliseconds(20), Launch = (_, _) => Task.FromResult<(int[], ClientLog?)>(([], null)) };
        var acc = Alt();
        sup.Start(acc);
        await Until(() => asked);
        await sup.Stop(acc);
        gate.SetResult(InGame);
        await Task.Delay(200);
        check(acc.Status == "Stopped" && acc.InGameSince is null, $"Stop during the presence check stays stopped (shows '{acc.Status}')");
    }

    static async Task OldRunCannotEndNewRun(Action<bool, string> check)
    {
        Serve(url => Online(url, () => Task.FromResult(InGame)));
        var first = Gate();
        var launches = 0;
        var sup = new Supervisor { Launch = async (_, ct) => { if (++launches == 1) await first.Task; else await Task.Delay(-1, ct); return ([], null); } };
        var acc = Alt();
        sup.Start(acc);
        await Until(() => launches == 1);
        await sup.Stop(acc);
        sup.Start(acc);
        first.SetException(new AuthException());
        check(await Until(() => launches == 2) && acc.Running, $"a stopped run that fails late must not end the run started after it (shows '{acc.Status}')");
        await sup.Stop(acc);
    }

    static async Task UnreadablePresenceKeepsClient(Action<bool, string> check)
    {
        int asked = 0, launches = 0;
        Serve(url => Online(url, () => Task.FromResult(++asked == 2 ? "<html>busy</html>" : InGame)));
        var sup = new Supervisor { Tick = TimeSpan.FromMilliseconds(20), Launch = (_, _) => { launches++; return Task.FromResult<(int[], ClientLog?)>(([], null)); } };
        var acc = Alt();
        sup.Start(acc);
        await Until(() => asked >= 4 || acc.StatusKind == Kind.Warn);
        check(launches == 1 && acc.StatusKind == Kind.Good, $"one unreadable presence answer does not drop an account that is in game (shows '{acc.Status}')");
        await sup.Stop(acc);
    }

    // Roblox logs the real reason first and then the socket closing as 285 (see the "Error Code: 2" sample in Program.cs).
    static async Task FirstErrorDecides(Action<bool, string> check)
    {
        Serve(url => Online(url, () => Task.FromResult(InGame)));
        var path = Path.GetTempFileName();
        var sup = new Supervisor { Tick = TimeSpan.FromMilliseconds(20), Launch = (_, _) => Task.FromResult<(int[], ClientLog?)>(([], new ClientLog(path))) };
        var acc = Alt();
        sup.Start(acc);
        await Until(() => acc.StatusKind == Kind.Good);
        File.AppendAllText(path, "Disconnected from server for reason: Player: 600 (PlacelaunchCreatorBan)\nSending disconnect with reason: 285\n");
        await Until(() => acc.StatusKind is Kind.Warn or Kind.Bad);
        check(acc.StatusKind == Kind.Bad && acc.Status.Contains("600"), $"a ban followed by the usual 285 stops the account instead of retrying (shows '{acc.Status}')");
        await sup.Stop(acc);
        File.Delete(path);
    }

    static async Task StopClosesPausedClient(Action<bool, string> check)
    {
        var acc = Alt();
        acc.Pids = [int.MaxValue]; // no such process, so nothing is really closed
        await new Commands([acc], new Supervisor()).Handle("stop", "alt");
        check(acc.Pids.Length == 0, "/stop also closes the client of an account that paused itself after failures");
    }

    static async Task StatusFitsDiscord(Action<bool, string> check)
    {
        var many = Enumerable.Range(0, 60).Select(i => new Account { Name = $"account_number_{i}" }).ToList();
        foreach (var a in many) a.Report("Paused after 5 failures: Did not get into the game in time", Kind.Bad);
        check((await new Commands(many, new Supervisor()).Handle("status")).Length <= 2000, "/status stays within Discord's 2000 character limit");
    }

    static async Task SlowGameLookup(Action<bool, string> check)
    {
        var slow = Gate();
        Serve(async url =>
        {
            if (url.Contains("/places/101/")) return await slow.Task;
            if (url.Contains("/places/102/")) return "{\"universeId\":2}";
            if (url.Contains("/v1/games?")) return $"{{\"data\":[{{\"name\":\"Game {url[^1]}\"}}]}}";
            throw new HttpRequestException("no picture");
        });
        var acc = new Account { PlaceId = 101 };
        var old = MainWindow.LoadGame(acc);
        acc.PlaceId = 102;
        await MainWindow.LoadGame(acc);
        slow.SetResult("{\"universeId\":1}");
        await old;
        check(acc.GameName == "Game 2", $"a slow lookup of the previous place does not replace the current game (shows '{acc.GameName}')");
    }

    static async Task SlowShareLink(Action<bool, string> check)
    {
        const string code = "abcdef0123456789";
        var slow = Gate();
        Serve(_ => slow.Task);
        var acc = new Account { Cookie = "fake", PrivateServerLink = $"https://www.roblox.com/share?code={code}&type=Server" };
        var window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow)); // the success path uses no window state
        var resolving = window.ResolveShare(acc, code);
        acc.PrivateServerLink = ""; // what picking a game in the browser does
        acc.PlaceId = 222;
        slow.SetResult("{\"privateServerInviteData\":{\"placeId\":111,\"linkCode\":\"x\"}}");
        await resolving;
        check(acc.PlaceId == 222, $"a share link that was replaced while resolving does not overwrite the new Place ID (got {acc.PlaceId})");
    }

    static async Task MissingPictureIsNotCached(Action<bool, string> check)
    {
        var down = true;
        Serve(url => Task.FromResult(
            url.Contains("/universe") && url.Contains("/places/") ? "{\"universeId\":3}" :
            url.Contains("/v1/games?") ? "{\"data\":[{\"name\":\"G\"}]}" :
            down ? throw new HttpRequestException("busy") :
            url.Contains("multiget") ? "{\"data\":[{\"thumbnails\":[{\"imageUrl\":\"thumb\"}]}]}" : "{\"data\":[{\"imageUrl\":\"icon\"}]}"));
        await Roblox.GameInfo(103);
        down = false;
        check(await Roblox.GameInfo(103) is { Icon: "icon", Thumb: "thumb" }, "game pictures that failed to load once are asked for again");
    }

    // A locked byte range makes the write fail after the file was already emptied, like a full disk or a crash would.
    static void FailedSaveKeepsAccounts(Action<bool, string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dat");
        var store = new Store(path);
        store.Save([Alt()]);
        using (var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            other.Lock(0, 1);
            try { store.Save([Alt(), Alt()]); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        var kept = 0;
        try { kept = store.Load().Count; } catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or ArgumentException) { }
        check(kept > 0, $"a save that fails partway does not destroy the saved accounts (file is now {new FileInfo(path).Length} bytes)");
        File.Delete(path);
    }

    // The history keeps a removed account's hours, but the share is taken of the accounts that are left.
    static void UptimeIgnoresRemovedAccounts(Action<bool, string> check)
    {
        Serve(url => throw new HttpRequestException("offline test: " + url));
        string? shown = null, problem = null;
        var th = new Thread(() =>
        {
            var dir = Directory.CreateTempSubdirectory("rodock-uptime-").FullName;
            try
            {
                Velopack.VelopackApp.Build().Run(); // the real app does this in Program.Main
                new RoDock.App().InitializeComponent();
                new Store(Path.Combine(dir, "accounts.dat")).Save([Alt()]);
                File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"Multi\":false}");
                var history = new History(Path.Combine(dir, "history.json"));
                for (var h = 1; h < 24; h++)
                    foreach (var user in new long[] { 7, 8, 9 }) // 8 and 9 were removed
                        history.Add(DateTime.UtcNow.AddHours(-h), user, 60, 0);
                history.Save();
                var window = new MainWindow(new Store(Path.Combine(dir, "accounts.dat")), Path.Combine(dir, "settings.json"));
                shown = ((StatVm)window.StatUptime.DataContext).Value;
                window.Close();
            }
            catch (Exception e) { problem = e.ToString(); }
            finally { Directory.Delete(dir, true); }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join();
        check(shown == "96%", $"uptime counts only the accounts that still exist: 23 of 24 hours = 96% (shows {shown}{problem})");
    }
}
