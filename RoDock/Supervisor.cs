using System.Diagnostics;

namespace RoDock;

/// Why an account is not in its game, and what to do about it.
public record Failure(string Reason, Act Act);

/// Keeps each started account in its game: launches it, watches it, and closes + relaunches it when it drops.
public class Supervisor
{
    static readonly int[] BackoffSeconds = [10, 30, 60, 120, 300];
    const int MaxFailures = 5;
    const int SlowSeconds = 120; // minimum wait after errors Roblox lists as "wait longer" (see RobloxErrors)
    static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(5);

    // Replaced by the self-checks, which must never start a real client or wait minutes.
    internal Func<Account, CancellationToken, Task<(int[] Pids, ClientLog? Log)>> Launch = (a, ct) => Roblox.Launch(a.Cookie, a.PlaceId ?? 0, a.PrivateServerLink, a.UserId, ct);
    internal TimeSpan Tick = TimeSpan.FromSeconds(5);

    readonly SemaphoreSlim _launchGate = new(1); // one launch/join in flight at a time
    readonly Dictionary<Account, CancellationTokenSource> _running = [];

    public void Start(Account a)
    {
        if (_running.ContainsKey(a)) return;
        var cts = _running[a] = new CancellationTokenSource();
        a.Running = true;
        a.Report("Queued...", Kind.Working);
        _ = Run(a, cts.Token);
    }

    /// The returned task completes once the old client is really gone.
    public Task Stop(Account a)
    {
        if (!_running.Remove(a, out var cts)) return CloseClients(a); // an account that paused itself can still have its client open
        cts.Cancel();
        cts.Dispose();
        a.Running = false;
        a.InGameSince = null;
        a.MemoryBytes = 0;
        a.Report("Stopped", Kind.Idle);
        return CloseClients(a);
    }

    void Finish(Account a, string text, Kind kind)
    {
        if (_running.Remove(a, out var cts)) cts.Dispose();
        a.Running = false;
        a.InGameSince = null;
        a.MemoryBytes = 0;
        a.Report(text, kind);
    }

    async Task Run(Account a, CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                if (a.PlaceId is not > 0 && string.IsNullOrWhiteSpace(a.PrivateServerLink)) { Finish(a, "Set a Place ID first", Kind.Bad); return; }
                var online = await Roblox.IsOnline();
                ct.ThrowIfCancellationRequested(); // stopped meanwhile: this run may no longer touch the account
                if (!online) { a.Report("Waiting for network...", Kind.Warn); await Task.Delay(15000, ct); continue; }

                Failure failure;
                try
                {
                    if (await JoinGame(a, ct) is { } joinFailure) failure = joinFailure;
                    else
                    {
                        var upSince = DateTime.UtcNow;
                        a.InGameSince = upSince;
                        a.MemoryBytes = ClientMemory(a.Pids);
                        failure = await Watch(a, ct);
                        a.InGameSince = null;
                        a.MemoryBytes = 0;
                        a.SessionDrops++;
                        if (DateTime.UtcNow - upSince > StableAfter) failures = 0;
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; } // stopped: a newer run may own the account by now
                catch (Exception e) when (e is AuthException or RobloxNotInstalledException) { Finish(a, e.Message, Kind.Bad); return; } // retrying can't fix these
                catch (Exception e) { failure = new Failure(e.Message, Act.Retry); }

                // Roblox said retrying can't help (ban, moderation, link revoked...): close the error screen and tell the user.
                if (failure.Act == Act.Stop) { await CloseClients(a); ct.ThrowIfCancellationRequested(); Finish(a, $"Stopped: {failure.Reason}. Needs your attention.", Kind.Bad); return; }
                if (++failures >= MaxFailures) { Finish(a, $"Paused after {MaxFailures} failures: {failure.Reason}", Kind.Bad); return; }
                var wait = Math.Max(BackoffSeconds[Math.Min(failures - 1, BackoffSeconds.Length - 1)], failure.Act == Act.Slow ? SlowSeconds : 0);
                for (var s = wait; s > 0; s--)
                {
                    a.Report($"{failure.Reason}. Retrying in {s}s", Kind.Warn);
                    await Task.Delay(1000, ct);
                }
            }
        }
        catch (OperationCanceledException) { } // Stop() already updated the status
    }

    /// Closes the old client, launches a new one, and waits until Roblox reports the account in a game.
    /// Returns null once in game, or why it failed. An error in the client's own log fails it within seconds (not after the 90 s timeout).
    async Task<Failure?> JoinGame(Account a, CancellationToken ct)
    {
        // Only serialize the process launch + PID diffing; once PIDs are settled, other accounts can launch while this one finishes joining.
        await _launchGate.WaitAsync(ct);
        try
        {
            a.Report("Closing old client...", Kind.Working);
            await CloseClients(a);
            ct.ThrowIfCancellationRequested();
            a.Report("Launching...", Kind.Working);
            var (pids, log) = await Launch(a, ct);
            a.Pids = pids;
            a.Trace($"client pids {string.Join(",", a.Pids.Select(p => $"{p} {Build(p)}"))}{(log is not null ? " (took the join)" : "")}");
            var claimed = _running.Keys.Where(x => x != a && x.Log is not null).Select(x => x.Log!.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            a.Log = log ?? a.Pids.Select(p => ClientLog.For(p, claimed)).FirstOrDefault(l => l is not null);
        }
        finally { _launchGate.Release(); }

        a.Report("Joining...", Kind.Working);
        for (var i = 0; i < 18; i++) // ~90 s
        {
            await Task.Delay(Tick, ct);
            if (a.Pids.Length > 0 && a.Pids.All(IsDead)) return new Failure("Client closed while joining", Act.Retry); // no pids = joining in an existing client
            if (FirstFailure(a.Log?.Poll() ?? []) is { } failure) return failure;
            if (await TryInGame(a, ct) == true) { a.Report("In game", Kind.Good); return null; }
        }
        return new Failure("Did not get into the game in time", Act.Retry);
    }

    /// Returns why the account dropped. Process exit is noticed within 5 s; an error in the client's log within about 30 s
    /// (the wait lets a teleport, which also logs a disconnect, rejoin first); leaving the game needs 3 presence misses in a row (~45 s).
    async Task<Failure> Watch(Account a, CancellationToken ct)
    {
        int tick = 0, misses = 0;
        Failure? pending = null;
        int? pendingCode = null;
        var pendingAt = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(Tick, ct);
            if (a.Pids.Length > 0 && a.Pids.All(IsDead)) return new Failure("Client closed", Act.Retry);

            foreach (var e in a.Log?.Poll() ?? [])
                if (e.Kind == LogKind.Join) pending = null; // joined again: it was a teleport
                else if (pending is null || (e.Code is not null && pendingCode is null or 285)) // the first real error decides; the 285 that follows it is only the socket closing
                {
                    pending = FirstFailure([e]);
                    pendingCode = e.Code;
                    pendingAt = DateTime.UtcNow;
                    // Trace only: a teleport logs its 285 and its join in either order (285 first in 202 of 269 real cases, by up to 8 s), so
                    // showing a warning here sent a false "trouble" alert to Discord on every place change. A real drop is reported below once the wait ends.
                    a.Trace($"{pending!.Reason}, waiting to see if it rejoins...");
                }
            if (pending is not null && DateTime.UtcNow - pendingAt > 5 * Tick) return pending;

            if (++tick % 3 != 0) continue;
            a.MemoryBytes = ClientMemory(a.Pids);
            a.NotifyTelemetry();
            switch (await TryInGame(a, ct))
            {
                case true: misses = 0; if (pending is null) a.Report("In game", Kind.Good); break;
                case false when ++misses >= 3: return pending ?? new Failure("Left the game", Act.Retry);
                case false: a.Trace($"Not in game ({misses}/3)..."); break; // presence lags during a place change (55 one-or-two-miss blips, all recovered); only the third miss is reported
            }
        }
    }

    /// The first failure in the log events, described with Roblox's own error name and the action for it; null if there is none.
    /// Errors before a later join don't count: the client got in after all (a teleport logs its 285 first).
    internal static Failure? FirstFailure(IEnumerable<LogEvent> events)
    {
        var failures = events.Reverse().TakeWhile(e => e.Kind == LogKind.Failure).Reverse().ToList();
        if (failures.Count == 0) return null;
        var (text, act) = RobloxErrors.Describe(failures.Select(f => f.Code).FirstOrDefault(c => c is not null));
        return new Failure(text, act);
    }

    /// null = couldn't tell (network hiccup); a bad cookie still throws AuthException.
    static async Task<bool?> TryInGame(Account a, CancellationToken ct)
    {
        bool? inGame;
        try { inGame = await Roblox.IsInGame(a.Cookie, a.UserId); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException) { inGame = null; }
        ct.ThrowIfCancellationRequested();
        return inGame;
    }

    /// Which Roblox build a client runs, for the trace ("version-..."); "?" if it can't be read.
    static string Build(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return Path.GetFileName(Path.GetDirectoryName(p.MainModule?.FileName)) ?? "?"; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "?"; }
    }

    static long ClientMemory(int[] pids)
    {
        long total = 0;
        foreach (var pid in pids)
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited && p.ProcessName == "RobloxPlayerBeta") total += p.WorkingSet64; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return total;
    }

    static bool IsDead(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.HasExited || p.ProcessName != "RobloxPlayerBeta"; }
        catch (ArgumentException) { return true; }
    }

    /// Force-closes the clients we started and waits until they are gone. Not a polite close: that makes Roblox leave a hidden
    /// "--launch-to-tray" copy, and killing that copy left a dead window handle that crashed every later launch (SingleInstanceGuard).
    /// shortcut: the server sees the client vanish instead of leaving, so an immediate rejoin could be refused for a moment; the retry loop covers it.
    internal static Task CloseClients(Account a)
    {
        var pids = a.Pids;
        if (pids.Length > 0) a.Trace($"closing pids {string.Join(",", pids)}");
        a.Pids = [];
        a.Log = null;
        return Task.Run(() =>
        {
            foreach (var pid in pids)
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.ProcessName != "RobloxPlayerBeta") continue;
                    p.Kill(true);
                    p.WaitForExit(5000);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { } // already gone, or not ours to touch
        });
    }
}
