using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace RoDock;

public enum Kind { Idle, Working, Good, Warn, Bad }

/// Saved properties are persisted (encrypted); [JsonIgnore] ones are live state shown in the UI.
public class Account : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    string _name = "", _cookie = "", _link = "", _status = "Idle";
    long _userId;
    long? _placeId;
    bool _running;
    Kind _kind;
    string? _avatar, _gameName, _gameIcon, _gameThumb;
    bool _selected;
    DateTime? _inGameSince;
    long _memoryBytes;
    int _sessionDrops;

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Cookie { get => _cookie; set => Set(ref _cookie, value); }
    public long UserId { get => _userId; set => Set(ref _userId, value); }
    public long? PlaceId
    {
        get => _placeId;
        set
        {
            if (_placeId == value) return;
            Set(ref _placeId, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceInput)));
        }
    }

    /// Editable Place ID field that also accepts pasted Roblox game URLs, private server links, or formatted numbers.
    [JsonIgnore]
    public string PlaceInput
    {
        get => _placeId?.ToString() ?? "";
        set
        {
            var trimmed = value?.Trim() ?? "";
            if (trimmed.Length == 0)
            {
                PlaceId = null;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceInput)));
                return;
            }
            var parsed = Roblox.ParseGameInput(trimmed);
            if (parsed.PlaceId is { } id) PlaceId = id;
            if (parsed.PrivateServerLink is { } link) PrivateServerLink = link;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceInput)));
        }
    }

    public string PrivateServerLink { get => _link; set => Set(ref _link, value ?? ""); }

    [JsonIgnore]
    public string Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            Set(ref _status, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileLabel)));
        }
    }
    [JsonIgnore] public Kind StatusKind
    {
        get => _kind;
        private set
        {
            if (_kind == value) return;
            Set(ref _kind, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileLabel)));
        }
    }

    /// Short state for chips on the dashboard; Status has the full text.
    [JsonIgnore] public string Label => _kind switch { Kind.Good => "In game", Kind.Working => "Launching", Kind.Warn => "Retrying", Kind.Bad => "Needs attention", _ => "Stopped" };

    /// Tile chip label: includes retry countdown (e.g. "Retrying · 24s") so backoff is visible at a glance.
    [JsonIgnore]
    public string TileLabel =>
        _kind == Kind.Warn && System.Text.RegularExpressions.Regex.Match(_status, @"Retrying in (\d+s)") is { Success: true } m
            ? $"Retrying · {m.Groups[1].Value}"
            : Label;
    [JsonIgnore] public bool Running { get => _running; set => Set(ref _running, value); }
    [JsonIgnore] public string? AvatarUrl { get => _avatar; set => Set(ref _avatar, value); }
    [JsonIgnore] public string? GameName { get => _gameName; set => Set(ref _gameName, value); }
    [JsonIgnore] public string? GameIcon { get => _gameIcon; set => Set(ref _gameIcon, value); }
    [JsonIgnore] public string? GameThumb { get => _gameThumb; set => Set(ref _gameThumb, value); }
    [JsonIgnore] public bool Selected { get => _selected; set => Set(ref _selected, value); }

    [JsonIgnore]
    public DateTime? InGameSince
    {
        get => _inGameSince;
        set { if (_inGameSince == value) return; _inGameSince = value; NotifyTelemetry(); }
    }

    [JsonIgnore]
    public long MemoryBytes
    {
        get => _memoryBytes;
        set { if (_memoryBytes == value) return; _memoryBytes = value; NotifyTelemetry(); }
    }

    [JsonIgnore]
    public int SessionDrops
    {
        get => _sessionDrops;
        set { if (_sessionDrops == value) return; _sessionDrops = value; NotifyTelemetry(); }
    }

    /// Compact live telemetry shown on running cards (e.g. "2h 14m · 1.4 GB").
    [JsonIgnore]
    public string TelemetryText
    {
        get
        {
            var parts = new List<string>(2);
            if (_inGameSince is { } since)
            {
                var d = DateTime.UtcNow - since;
                if (d.TotalHours >= 1) parts.Add($"{(int)d.TotalHours}h {d.Minutes}m");
                else parts.Add($"{Math.Max(1, (int)d.TotalMinutes)}m");
            }
            if (_memoryBytes > 0)
            {
                var mb = _memoryBytes / (1024.0 * 1024.0);
                parts.Add(mb >= 1024 ? $"{mb / 1024.0:0.0} GB" : $"{mb:0} MB");
            }
            return string.Join(" · ", parts);
        }
    }

    public void NotifyTelemetry() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TelemetryText)));

    /// Roblox client processes we started for this account (not saved).
    [JsonIgnore] public int[] Pids = [];

    /// The Roblox log of the client we started (not saved).
    [JsonIgnore] public ClientLog? Log;

    public void Report(string text, Kind kind) { Status = text; StatusKind = kind; Trace(text); }

    static readonly string TracePath = Path.Combine(Environment.GetEnvironmentVariable("RODOCK_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RoDock"), "trace.log");
    static readonly object TraceLock = new();
    string _lastTrace = "";

    /// Appends a line to %APPDATA%\RoDock\trace.log (no secrets: status text and process ids) so "why did it relaunch?" can be answered afterwards.
    public void Trace(string text)
    {
        var key = System.Text.RegularExpressions.Regex.Replace(text, @"Retrying in \d+s", "Retrying"); // one line per countdown, not per second
        if (key == _lastTrace) return;
        _lastTrace = key;
        try
        {
            lock (TraceLock)
            {
                if (File.Exists(TracePath) && new FileInfo(TracePath).Length > 1_000_000) File.Delete(TracePath); // shortcut: wipes instead of rotating
                File.AppendAllText(TracePath, $"{DateTime.UtcNow:HH:mm:ss.fff} {Name}: {text}\n");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // tracing must never break an account
    }
}
