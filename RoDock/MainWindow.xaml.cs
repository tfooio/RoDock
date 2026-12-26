using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace RoDock;

/// Resume = user ids of accounts that were running when an update restarted the app; they are started again on the next launch.
/// ThemeName = the chosen theme; Themes = only the themes that differ from the built-in ones (edited built-ins and the user's own).
public record Settings(bool Simple = false, bool Multi = true, long[]? Resume = null, string? ThemeName = null, Theme[]? Themes = null, bool Animations = true, bool Buddies = false, string? BuddyTheme = null);

public record ThemeChip(string Name, Brush A, Brush B, Brush C, bool Selected);
public record SlotVm(string Key, string Label, Brush Fill, Brush Ink, string Hex);

/// One line of the activity list; StatusKind picks the dot colour.
public record FeedItem(string Text, string Time, Kind StatusKind);
public record Rank(string Name, string Hours, double Share, Brush Fill);
public record StatVm(string Label, string Value, string Note);

public partial class MainWindow : Window
{
    // RODOCK_DATA lets the test project point the window at a scratch folder, so it can never touch real accounts or settings.
    static readonly string Dir = Environment.GetEnvironmentVariable("RODOCK_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RoDock");
    static readonly HashSet<string?> Persisted = [nameof(Account.Name), nameof(Account.Cookie), nameof(Account.UserId), nameof(Account.PlaceId), nameof(Account.PrivateServerLink)];

    readonly Store _store;
    readonly string _settingsPath;
    readonly ObservableCollection<Account> _accounts = [];
    readonly Supervisor _supervisor = new();
    readonly Updater _updater = new();
    readonly System.Windows.Threading.DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(4) };
    readonly DiscordBot _bot;
    readonly string _discordPath;
    DiscordConfig? _discord;
    readonly bool _ready;
    bool _revertingMulti, _multiWanted;
    readonly History _history;
    readonly ObservableCollection<FeedItem> _feed = [];
    readonly System.Windows.Threading.DispatcherTimer _minute = new() { Interval = TimeSpan.FromMinutes(1) };
    Account? _selected;
    List<Theme> _themes = Themes.Merge(null);
    Theme _theme = Themes.Presets[0];
    string _slot = "Bg";
    double[] _hourly = [];
    bool _gamesLoaded;
    int _gameReqId;
    bool _mini;
    double _savedWidth = 1280, _savedHeight = 860;
    Account? _confirmRemove;
    readonly System.Windows.Threading.DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    System.Windows.Forms.NotifyIcon? _tray;
    BuddyOverlay? _buddies;
    string _buddyTheme = "Christmas";

    public ObservableCollection<Account> Accounts => _accounts;

    public MainWindow() : this(new Store(Path.Combine(Dir, "accounts.dat")), Path.Combine(Dir, "settings.json")) { }

    public MainWindow(Store store, string settingsPath)
    {
        _store = store;
        _settingsPath = settingsPath;
        _discordPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, "discord.dat");
        _bot = new DiscordBot(new Commands(_accounts, _supervisor));
        _bot.StateChanged += connected => Dispatcher.InvokeAsync(() => UpdateDiscordUi(connected));
        _history = new History(Path.Combine(Path.GetDirectoryName(settingsPath)!, "history.json"));
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyRoundedCorners();

        // Entrances: whatever becomes visible eases in. Sheets rise further than views, and the dimmed screen behind them fades. Popovers grow from 0.95 at their trigger instead of rising.
        foreach (UIElement p in new UIElement[] { DashView, EmptyView, SimpleView, GamesView, UpdateToast })
            p.IsVisibleChanged += (s, e) => { if (e.NewValue is true) RoDock.Animations.Enter((UIElement)s); };
        foreach (var p in Sheet)
            p.IsVisibleChanged += (s, e) =>
            {
                if (e.NewValue is true) RoDock.Animations.Enter((UIElement)s, rise: 24);
                SyncScrim();
            };
        PickerPop.Opened += (_, _) => RoDock.Animations.Enter(Picker, rise: 0, scale: .95, origin: new Point(.5, 0));

        try { foreach (var a in _store.Load()) Hook(a); }
        catch (Exception ex)
        {
            // Move the unreadable file aside so the next save can't destroy it.
            ShowToast($"Could not read saved accounts (kept as .bak): {ex.Message}");
            if (File.Exists(_store.FilePath)) File.Move(_store.FilePath, _store.FilePath + ".bak", true);
        }
        Cards.ItemsSource = SimpleView.ItemsSource = DockList.ItemsSource = MiniList.ItemsSource = _accounts;
        Feed.ItemsSource = _feed;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBar.Visibility = Visibility.Collapsed; };
        _accounts.CollectionChanged += (_, _) => OnAccountsChanged();
        _feed.CollectionChanged += (_, _) => FeedEmpty.Visibility = _feed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        Settings s = new();
        try { if (File.Exists(_settingsPath)) s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? s; } catch { }
        _themes = Themes.Merge(s.Themes);
        _theme = _themes.FirstOrDefault(t => t.Name == s.ThemeName) ?? _themes[0];
        Themes.Apply(_theme);
        RefreshThemeUi();
        Picker.Changed += c => UpdateTheme(_theme.With(_slot, $"#{c.R:X2}{c.G:X2}{c.B:X2}"));
        ListRadio.IsChecked = s.Simple;
        CardsRadio.IsChecked = !s.Simple;
        MultiBox.IsChecked = _multiWanted = s.Multi;
        RoDock.Animations.State.On = s.Animations;
        _buddyTheme = BuddySprites.Themes.Contains(s.BuddyTheme) ? s.BuddyTheme! : "Christmas";
        RefreshBuddyThemeUi();
        BuddiesBox.IsChecked = s.Buddies;
        _ready = true;
        RoDock.Animations.State.PropertyChanged += (_, _) => SaveSettings();
        try { if (Vault.Read<DiscordConfig>(_discordPath) is { } cfg) _ = ConnectDiscord(cfg); }
        catch (Exception ex) { ShowToast($"Could not read Discord settings: {ex.Message}"); }
        if (s.Multi) ApplyMulti();
        if (s.Buddies) SetBuddies(true);
        OnAccountsChanged();

        // Once a minute: count who is in game for the charts.
        _minute.Tick += (_, _) =>
        {
            foreach (var a in _accounts.Where(a => a.StatusKind == Kind.Good)) _history.InGameMinute(a.UserId);
            _history.Save();
            RefreshCharts();
        };
        _minute.Start();
        Closed += (_, _) =>
        {
            _minute.Stop();
            _updateTimer.Stop();
            _toastTimer.Stop();
            _history.Save();
            _ = _bot.Disconnect();
            Roblox.SetMultiInstance(false);
            if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            _buddies?.Close();
            _buddies = null;
        };

        if (s.Resume is { Length: > 0 })
        {
            foreach (var a in _accounts.Where(a => s.Resume.Contains(a.UserId))) _supervisor.Start(a);
            SaveSettings(); // clears the resume list
        }

        _updateTimer.Tick += async (_, _) => await CheckUpdate();
        _updateTimer.Start();
        _ = CheckUpdate(); // also at every launch
    }

    void ShowToast(string text)
    {
        Message.Text = text;
        ToastBar.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        _toastTimer.Stop();
        if (!string.IsNullOrWhiteSpace(text)) _toastTimer.Start();
    }

    void DismissToast_Click(object s, MouseButtonEventArgs e)
    {
        _toastTimer.Stop();
        ToastBar.Visibility = Visibility.Collapsed;
    }

    // ---- mini widget & system tray ----

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int val, int size);

    /// Asks Windows 11 DWM for native rounded window corners (prevents sharp black corners around Mini Widget and full window).
    void ApplyRoundedCorners()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;
            var pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
        }
        catch { }
    }

    internal void SetMiniMode(bool on)
    {
        if (_mini == on) return;
        _mini = on;
        MaxButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on)
        {
            CloseSheets();
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            _savedWidth = Width;
            _savedHeight = Height;
            AppContent.Visibility = Visibility.Collapsed;
            MiniView.Visibility = Visibility.Visible;
            MinWidth = 320;
            MinHeight = 220;
            Width = 340;
            Height = Math.Clamp(156 + _accounts.Count * 54, 240, 480);
            Topmost = true;
        }
        else
        {
            Topmost = false;
            MiniView.Visibility = Visibility.Collapsed;
            AppContent.Visibility = Visibility.Visible;
            MinWidth = 1100;
            MinHeight = 700;
            Width = Math.Max(1100, _savedWidth);
            Height = Math.Max(700, _savedHeight);
        }
    }

    void ToggleMini_Click(object s, RoutedEventArgs e) => SetMiniMode(!_mini);

    void EnsureTray()
    {
        if (_tray is not null) return;
        var iconPath = Path.Combine(AppContext.BaseDirectory, "RoDock.ico");
        System.Drawing.Icon? icon = null;
        try { icon = File.Exists(iconPath) ? new System.Drawing.Icon(iconPath) : System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Show RoDock", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("Mini widget", null, (_, _) => Dispatcher.Invoke(() => { RestoreFromTray(); SetMiniMode(true); }));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Start all", null, (_, _) => Dispatcher.Invoke(() => { foreach (var a in _accounts) _supervisor.Start(a); }));
        menu.Items.Add("Stop all", null, (_, _) => Dispatcher.Invoke(() => { foreach (var a in _accounts) _supervisor.Stop(a); }));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Dispatcher.Invoke(Close));
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Text = "RoDock",
            ContextMenuStrip = menu,
            Visible = false,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) Dispatcher.Invoke(RestoreFromTray); };
    }

    void HideToTray_Click(object s, RoutedEventArgs e)
    {
        EnsureTray();
        if (_tray is not null)
        {
            var inGame = _accounts.Count(a => a.StatusKind == Kind.Good);
            _tray.Text = $"RoDock — {inGame} of {_accounts.Count} in game";
            _tray.Visible = true;
        }
        Hide();
    }

    void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_tray is not null) _tray.Visible = false;
    }

    // ---- sheets ----

    static readonly System.Windows.Media.Effects.BlurEffect SheetBlur = CreateSheetBlur();
    static System.Windows.Media.Effects.BlurEffect CreateSheetBlur()
    {
        var b = new System.Windows.Media.Effects.BlurEffect { Radius = 14, KernelType = System.Windows.Media.Effects.KernelType.Gaussian };
        b.Freeze();
        return b;
    }

    UIElement[] Sheet => [ThemePanel, AddPanel, DiscordPanel, RobloxSettingsPanel, AccountSettingsPanel];

    bool AnySheet => Sheet.Any(p => p.Visibility == Visibility.Visible);

    void SyncScrim()
    {
        var any = AnySheet;
        if (any == (Scrim.Visibility == Visibility.Visible)) return;
        Scrim.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        AppContent.Effect = any ? SheetBlur : null;
        if (any) RoDock.Animations.Enter(Scrim, rise: 0);
    }

    void CloseSheets()
    {
        // Commit any in-progress text edit (e.g. Place ID / private server link) before closing via Esc or Done.
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox tb)
            tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        AddPanel.Visibility = DiscordPanel.Visibility = RobloxSettingsPanel.Visibility = AccountSettingsPanel.Visibility = Visibility.Collapsed;
        ThemeToggle.IsChecked = false; // ThemePanel follows its button
        ResetRemoveConfirm();
    }

    void ResetRemoveConfirm()
    {
        _confirmRemove = null;
        RemoveAccountBtn.Content = "Remove account";
    }

    void Sheet_Done(object s, RoutedEventArgs e) => CloseSheets();
    void Scrim_Click(object s, MouseButtonEventArgs e) => CloseSheets();

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !AnySheet) return;
        CloseSheets();
        e.Handled = true;
    }

    // ---- title bar (the window has no native one) ----

    void Minimize_Click(object s, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    void Close_Click(object s, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    void Maximize_Click(object s, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this);
    }

    void Window_StateChanged(object? s, EventArgs e)
    {
        var max = WindowState == WindowState.Maximized;
        // A maximised window without a native frame overhangs the screen by its resize border; pull the content back in.
        RootFrame.Margin = max ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaxGlyph.Data = Geometry.Parse(max ? "M2.5,2.5 L2.5,0.5 L9.5,0.5 L9.5,7.5 L7.5,7.5 M0.5,2.5 L7.5,2.5 L7.5,9.5 L0.5,9.5 Z" : "M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
        MaxButton.ToolTip = max ? "Restore" : "Maximize";
    }

    // ---- updates ----

    async Task CheckUpdate()
    {
        if (await _updater.Check() is not { } version) return;
        UpdateText.Text = $"Update to {version}";
        UpdateToast.Visibility = Visibility.Visible;
    }

    async void Update_Click(object s, RoutedEventArgs e)
    {
        UpdateToast.IsEnabled = false;
        UpdateText.Text = "Downloading update...";
        try
        {
            await _updater.Download(); // accounts keep running while this downloads
            var running = _accounts.Where(a => a.Running).ToList();
            SaveSettings(running.Select(a => a.UserId).ToArray());
            await Task.WhenAll(running.Select(_supervisor.Stop)); // close their clients so none are orphaned by the restart
            _updater.ApplyAndRestart();
        }
        catch (Exception ex)
        {
            UpdateToast.IsEnabled = true;
            UpdateText.Text = "Update failed";
            ShowToast($"Update failed: {ex.Message}");
        }
    }

    // ---- accounts ----

    void Hook(Account a)
    {
        var last = a.StatusKind;
        a.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Account.StatusKind))
            {
                // Dropped (or retrying) and now launching again = a rejoin.
                if (a.StatusKind == Kind.Working && last is Kind.Good or Kind.Warn) { _history.Rejoin(); RefreshCharts(); }
                last = a.StatusKind;
                _feed.Insert(0, new FeedItem($"{a.Name}: {a.Status}", DateTime.Now.ToString("HH:mm"), a.StatusKind));
                if (_feed.Count > 8) _feed.RemoveAt(8);
                RefreshSubtitle();
            }
            if (e.PropertyName == nameof(Account.PrivateServerLink) && Regex.Match(a.PrivateServerLink, @"/games/(\d+)") is { Success: true } m && long.TryParse(m.Groups[1].Value, out var id))
                a.PlaceId = id; // a private server link belongs to one place, so take the Place ID from it
            if (e.PropertyName == nameof(Account.PrivateServerLink) && Roblox.ShareCode(a.PrivateServerLink) is { } share) _ = ResolveShare(a, share);
            if (e.PropertyName == nameof(Account.PlaceId)) _ = LoadGame(a);
            if (e.PropertyName == nameof(Account.Running)) RefreshSubtitle();
            if (Persisted.Contains(e.PropertyName)) _store.Save(_accounts);
        };
        _accounts.Add(a);
        _bot.Watch(a);
        _ = LoadAvatar(a);
        _ = LoadGame(a);
    }

    // Share links don't say which game they are for; ask Roblox so the card can show it.
    internal async Task ResolveShare(Account a, string shareCode)
    {
        try
        {
            var place = (await Roblox.ResolveShareLink(a.Cookie, shareCode)).PlaceId;
            if (Roblox.ShareCode(a.PrivateServerLink) == shareCode) a.PlaceId = place; // the link may have been replaced meanwhile
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    static async Task LoadAvatar(Account a) => a.AvatarUrl = a.UserId > 0 ? await Roblox.AvatarUrl(a.UserId) : null;

    internal static async Task LoadGame(Account a)
    {
        var place = a.PlaceId;
        var info = place > 0 ? await Roblox.GameInfo(place.Value) : null;
        if (a.PlaceId != place) return; // changed meanwhile; the newer lookup fills these in
        a.GameName = info?.Name;
        a.GameIcon = info?.Icon;
        a.GameThumb = info?.Thumb;
    }

    void OnAccountsChanged()
    {
        if (_selected is null || !_accounts.Contains(_selected)) Select(_accounts.FirstOrDefault());
        RefreshSubtitle();
        RefreshView();
        RefreshCharts();
    }

    void Select(Account? a)
    {
        foreach (var x in _accounts) x.Selected = x == a;
        _selected = a;
        GameTargetText.Text = a is not null ? $"Assigning to {a.Name}" : "Add an account to assign games";
    }

    internal void OpenAccountSettings(Account a)
    {
        Select(a);
        ResetRemoveConfirm();
        AccountSettingsPanel.DataContext = a;
        AccountSettingsPanel.Visibility = Visibility.Visible;
    }

    void OpenAccountSettings_Click(object s, RoutedEventArgs e)
    {
        OpenAccountSettings(Of(s));
        e.Handled = true;
    }

    void Select_Click(object s, MouseButtonEventArgs e) => Select(Of(s));

    void RefreshSubtitle()
    {
        var inGame = _accounts.Count(a => a.StatusKind == Kind.Good);
        var running = _accounts.Count(a => a.Running);
        var stopped = _accounts.Count - running;
        GreetRun.Text = GamesRadio.IsChecked == true ? "Games" : ListRadio.IsChecked == true ? "Accounts" : "Dashboard";
        CountRun.Text = _accounts.Count == 0 ? "" : $"{inGame} of {_accounts.Count} in game";
        DockCount.Text = $"{_accounts.Count} account{(_accounts.Count == 1 ? "" : "s")}";
        LineNote.Text = $"Now {inGame} of {_accounts.Count}";
        MiniCount.Text = _accounts.Count == 0 ? "No accounts" : $"{inGame} of {_accounts.Count} in game";
        if (_tray is { Visible: true }) _tray.Text = $"RoDock — {inGame} of {_accounts.Count} in game";
        StatLive.DataContext = new StatVm("In game now", $"{inGame} / {_accounts.Count}", stopped == 0 && _accounts.Count > 0 ? "All running" : $"{stopped} stopped");
    }

    // ---- themes ----

    static Brush Solid(string hex) => new SolidColorBrush(Themes.Parse(hex));

    void RefreshThemeUi(bool slots = true)
    {
        ThemeList.ItemsSource = _themes.Select(t => new ThemeChip(t.Name, Solid(t.Bg), Solid(t.Card), Solid(t.Accent), t.Name == _theme.Name)).ToList();
        if (slots)
        {
            string[] labels = ["Background", "Cards", "Sidebar", "Accent", "Text"];
            Slots.ItemsSource = Theme.Slots.Select((k, i) =>
            {
                var hex = _theme.Get(k);
                return new SlotVm(k, labels[i], Solid(hex), Themes.Luma(Themes.Parse(hex)) > 0.55 ? Brushes.Black : Brushes.White, hex.ToUpperInvariant());
            }).ToList();
        }
        var preset = Themes.Presets.FirstOrDefault(p => p.Name == _theme.Name);
        ThemeReset.IsEnabled = preset is not null && preset != _theme;
        ThemeDelete.IsEnabled = preset is null;
    }

    void ApplyTheme(Theme t, bool slots = true, bool charts = true)
    {
        _theme = t;
        Themes.Apply(t);
        RefreshThemeUi(slots);
        if (charts) RefreshCharts(); // the bars hold brushes of their own
    }

    /// An edit of the current theme (live, while the picker is being dragged). Swatches and charts refresh when the picker closes.
    void UpdateTheme(Theme t)
    {
        _themes[_themes.FindIndex(x => x.Name == t.Name)] = t;
        ApplyTheme(t, slots: false, charts: false);
    }

    static Theme Named(object sender, List<Theme> all) => all.First(t => t.Name == ((ThemeChip)((FrameworkElement)sender).DataContext).Name);

    void ThemePick_Click(object s, RoutedEventArgs e) { ApplyTheme(Named(s, _themes)); SaveSettings(); }

    void Slot_Click(object s, RoutedEventArgs e)
    {
        _slot = ((SlotVm)((FrameworkElement)s).DataContext).Key;
        Picker.SetColor(Themes.Parse(_theme.Get(_slot)));
        PickerPop.PlacementTarget = (UIElement)s;
        PickerPop.IsOpen = true;
    }

    void PickerPop_Closed(object? s, EventArgs e) { RefreshThemeUi(); RefreshCharts(); SaveSettings(); }

    void ThemeNew_Click(object s, RoutedEventArgs e)
    {
        var n = 1;
        while (_themes.Any(t => t.Name == (n == 1 ? "Custom" : $"Custom {n}"))) n++;
        var copy = _theme with { Name = n == 1 ? "Custom" : $"Custom {n}" };
        _themes.Add(copy);
        ApplyTheme(copy);
        SaveSettings();
    }

    void ThemeReset_Click(object s, RoutedEventArgs e)
    {
        var preset = Themes.Presets.First(p => p.Name == _theme.Name);
        _themes[_themes.FindIndex(x => x.Name == preset.Name)] = preset;
        ApplyTheme(preset);
        SaveSettings();
    }

    void ThemeDelete_Click(object s, RoutedEventArgs e)
    {
        if (Themes.Presets.Any(p => p.Name == _theme.Name)) return;
        _themes.RemoveAll(t => t.Name == _theme.Name);
        ApplyTheme(_themes[0]);
        SaveSettings();
    }

    // ---- charts ----

    void Chart_SizeChanged(object s, SizeChangedEventArgs e) => RefreshCharts();

    void Chart_MouseMove(object s, MouseEventArgs e)
    {
        if (_hourly.Length == 0 || LineCanvas.ActualWidth <= 0) return;
        var idx = Math.Clamp((int)Math.Round(e.GetPosition(LineCanvas).X / LineCanvas.ActualWidth * (_hourly.Length - 1)), 0, _hourly.Length - 1);
        var ago = _hourly.Length - 1 - idx;
        var when = ago == 0 ? "This hour" : $"{ago}h ago";
        LineNote.Text = $"{when} · {_hourly[idx]:0.#} avg";
    }

    void Chart_MouseLeave(object s, MouseEventArgs e)
    {
        var inGame = _accounts.Count(a => a.StatusKind == Kind.Good);
        LineNote.Text = $"Now {inGame} of {_accounts.Count}";
    }

    void RefreshCharts()
    {
        var max = Math.Max(1, _accounts.Count);
        YMax.Text = max.ToString();
        YMid.Text = max > 1 ? $"{max / 2.0:0.#}" : "";

        // Main chart: accounts in game, hourly average over the last 24 h. A count jumps, so it is drawn as steps.
        var hourly = _hourly = _history.Hourly(24, _accounts.Select(a => a.UserId).ToList());
        double w = LineCanvas.ActualWidth, h = LineCanvas.ActualHeight;
        if (w > 0 && h > 0)
        {
            double X(int i) => i * w / (hourly.Length - 1);
            double Y(double v) => h - 3 - Math.Min(v, max) / max * (h - 6);
            var pts = new List<Point> { new(0, Y(hourly[0])) };
            for (var i = 1; i < hourly.Length; i++) { pts.Add(new(X(i), Y(hourly[i - 1]))); pts.Add(new(X(i), Y(hourly[i]))); }
            LineLine.Points = new PointCollection(pts);
            LineArea.Points = new PointCollection(pts.Append(new Point(w, h)).Append(new Point(0, h)));
        }

        // Ranked list: hours in game per account over 7 days. The leader gets the accent, the rest a neutral step.
        var minutes = _history.MinutesPerAccount(7).Where(kv => _accounts.Any(a => a.UserId == kv.Key) && kv.Value > 0).OrderByDescending(kv => kv.Value).ToList();
        var total = minutes.Sum(kv => kv.Value);
        Brush accent = (Brush)FindResource("Accent"), neutral = (Brush)FindResource("Neutral");
        Ranks.ItemsSource = minutes.Select((kv, i) => new Rank(_accounts.First(a => a.UserId == kv.Key).Name, $"{kv.Value / 60.0:0.#} h", (double)kv.Value / minutes[0].Value, i == 0 ? accent : neutral)).ToList();
        RankTotal.Text = $"{total / 60.0:0.#} h, 7 days";

        // Top KPI strip numbers.
        var rejoins = _history.RejoinsPerDay(7).Sum(d => d.Rejoins);
        StatUptime.DataContext = new StatVm("Uptime, 24h", $"{Math.Round(100 * hourly.Average() / max)}%", "Average across accounts");
        StatRejoins.DataContext = new StatVm("Rejoins, 7d", rejoins.ToString(), $"{rejoins / 7.0:0.#} a day");
        StatHours.DataContext = new StatVm("Time online, 7d", $"{total / 60.0:0.#} h", $"Across {_accounts.Count} account{(_accounts.Count == 1 ? "" : "s")}");
    }

    void Login_Click(object s, RoutedEventArgs e)
    {
        var login = new LoginWindow { Owner = this };
        if (login.ShowDialog() == true) _ = AddCookie(login.Cookie!);
        else if (login.Error != null) ShowToast(login.Error);
    }

    void Add_Click(object s, RoutedEventArgs e)
    {
        var cookie = CookieBox.Password.Trim();
        if (cookie.Length > 0) _ = AddCookie(cookie);
    }

    void CookieBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Add_Click(s, e);
        e.Handled = true;
    }

    async Task AddCookie(string cookie)
    {
        if (cookie.Length > 4096 || cookie.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            ShowToast("That doesn't look like a .ROBLOSECURITY cookie (it is one line, with no spaces).");
            return;
        }
        AddCookieBtn.IsEnabled = false;
        AddCookieBtn.Content = "Checking cookie...";
        try
        {
            var (id, name) = await Roblox.GetUser(cookie);
            if (_accounts.FirstOrDefault(a => a.UserId == id) is { } existing) { existing.Cookie = cookie; existing.Name = name; }
            else Hook(new Account { Name = name, Cookie = cookie, UserId = id });
            _store.Save(_accounts);
            CookieBox.Clear();
            AddPanel.Visibility = Visibility.Collapsed;
            ShowToast($"Added {name}.");
        }
        catch (Exception ex) { ShowToast($"Add failed (bad or expired cookie?): {ex.Message}"); }
        finally
        {
            AddCookieBtn.IsEnabled = true;
            AddCookieBtn.Content = "Add";
        }
    }

    void ToggleAdd_Click(object s, RoutedEventArgs e) =>
        AddPanel.Visibility = AddPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    void Remove(Account a)
    {
        _supervisor.Stop(a);
        _accounts.Remove(a);
        _store.Save(_accounts);
        if (AccountSettingsPanel.DataContext == a) AccountSettingsPanel.Visibility = Visibility.Collapsed;
    }

    // ---- buttons ----

    static Account Of(object sender) => (Account)((FrameworkElement)sender).DataContext;

    void Toggle_Click(object s, RoutedEventArgs e) { var a = Of(s); if (a.Running) _supervisor.Stop(a); else _supervisor.Start(a); }
    async void Rejoin_Click(object s, RoutedEventArgs e)
    {
        try { var a = Of(s); await _supervisor.Stop(a); _supervisor.Start(a); }
        catch (Exception ex) { ShowToast($"Rejoin failed: {ex.Message}"); }
    }
    void Focus_Click(object s, RoutedEventArgs e)
    {
        var a = Of(s);
        if (!Roblox.FocusClient(a.Pids)) ShowToast($"No Roblox window found for {a.Name}.");
    }
    void Remove_Click(object s, RoutedEventArgs e)
    {
        var a = Of(s);
        if (_confirmRemove != a)
        {
            _confirmRemove = a;
            RemoveAccountBtn.Content = "Click again to confirm removal";
            return;
        }
        ResetRemoveConfirm();
        Remove(a);
    }

    void StartAll_Click(object s, RoutedEventArgs e) { foreach (var a in _accounts) _supervisor.Start(a); }
    void StopAll_Click(object s, RoutedEventArgs e) { foreach (var a in _accounts) _supervisor.Stop(a); }

    IEnumerable<Account> Ticked() => SimpleView.SelectedItems.Cast<Account>().ToList();
    void StartSelected_Click(object s, RoutedEventArgs e) { foreach (var a in Ticked()) _supervisor.Start(a); }
    void StopSelected_Click(object s, RoutedEventArgs e) { foreach (var a in Ticked()) _supervisor.Stop(a); }
    void RemoveSelected_Click(object s, RoutedEventArgs e) { foreach (var a in Ticked()) Remove(a); }

    // ---- roblox settings ----

    void ToggleRobloxSettings_Click(object s, RoutedEventArgs e)
    {
        RobloxSettingsPanel.Visibility = RobloxSettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ShowRobloxSettingsState();
        RefreshVersionsUi();
    }

    void ShowRobloxSettingsState() => RobloxSettingsState.Text = RobloxSettings.Default.HasSaved
        ? "Saved settings are put back before every launch."
        : "Nothing saved yet, so Roblox uses its own settings.";

    void SaveRobloxSettings_Click(object s, RoutedEventArgs e)
    {
        try { RobloxSettings.Default.SaveCurrent(); ShowToast("Saved. These Roblox settings are put back before every launch."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowToast(ex.Message); }
        ShowRobloxSettingsState();
    }

    void ClearRobloxSettings_Click(object s, RoutedEventArgs e)
    {
        try { RobloxSettings.Default.Clear(); ShowToast("Stopped. Roblox uses its own settings again."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowToast(ex.Message); }
        ShowRobloxSettingsState();
    }

    void RefreshVersionsUi()
    {
        VersionList.ItemsSource = Roblox.InstalledVersions();
        var pin = Roblox.PinnedVersion;
        if (pin is null)
        {
            ArchiveVersionBtn.Visibility = Visibility.Collapsed;
            return;
        }
        ArchiveVersionBtn.Visibility = Visibility.Visible;
        ArchiveVersionBtn.IsEnabled = true;
        ArchiveVersionBtn.Content = Roblox.IsArchived(pin)
            ? $"Remove protected copy of {pin}"
            : $"Protect local copy of {pin}";
    }

    void PickVersion_Click(object s, MouseButtonEventArgs e)
    {
        var opt = (RobloxVersionOption)((FrameworkElement)s).DataContext;
        try
        {
            Roblox.SetPinnedVersion(opt.Version);
            RefreshVersionsUi();
            ShowToast(opt.Version is null ? "Following the latest Roblox build." : $"Pinned Roblox to {opt.Version}.");
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    async void ArchiveVersion_Click(object s, RoutedEventArgs e)
    {
        if (Roblox.PinnedVersion is not { } pin) return;
        ArchiveVersionBtn.IsEnabled = false;
        try
        {
            if (Roblox.IsArchived(pin))
            {
                Roblox.DeleteArchivedVersion(pin);
                ShowToast($"Removed protected copy of {pin}.");
            }
            else
            {
                ArchiveVersionBtn.Content = $"Protecting {pin}...";
                await Roblox.ArchiveVersion(pin);
                ShowToast($"Protected {pin} — browser updates can no longer wipe it.");
            }
        }
        catch (Exception ex) { ShowToast($"Could not update protected copy: {ex.Message}"); }
        RefreshVersionsUi();
    }

    void RefreshVersions_Click(object s, RoutedEventArgs e) => RefreshVersionsUi();

    void OpenVersionsFolder_Click(object s, RoutedEventArgs e)
    {
        try { Roblox.OpenVersionsFolder(); }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    // ---- discord ----

    void ToggleDiscord_Click(object s, RoutedEventArgs e)
    {
        DiscordPanel.Visibility = DiscordPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UserIdBox.Text = _discord?.UserId.ToString() ?? UserIdBox.Text;
        ChannelIdBox.Text = _discord?.ChannelId is > 0 ? _discord.ChannelId.ToString() : ChannelIdBox.Text;
    }

    async void SaveDiscord_Click(object s, RoutedEventArgs e)
    {
        var token = TokenBox.Password.Trim();
        if (token.Length == 0) token = _discord?.Token ?? "";
        if (token.Length == 0) { ShowToast("Paste the bot token first."); return; }
        if (!ulong.TryParse(UserIdBox.Text.Trim(), out var user)) { ShowToast("Your Discord user ID must be a number."); return; }
        ulong.TryParse(ChannelIdBox.Text.Trim(), out var channel);
        SaveDiscordBtn.IsEnabled = false;
        SaveDiscordBtn.Content = "Connecting...";
        try { await ConnectDiscord(new DiscordConfig(token, user, channel)); }
        finally { SaveDiscordBtn.IsEnabled = true; SaveDiscordBtn.Content = "Save & connect"; }
    }

    void UpdateDiscordUi(bool connected)
    {
        DiscordDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "Good" : "Idle");
        DisconnectDiscordBtn.Visibility = connected || _discord is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    async void DisconnectDiscord_Click(object s, RoutedEventArgs e)
    {
        try
        {
            await _bot.Disconnect();
            _discord = null;
            if (File.Exists(_discordPath)) File.Delete(_discordPath);
            UpdateDiscordUi(false);
            DiscordPanel.Visibility = Visibility.Collapsed;
            ShowToast("Discord bot disconnected.");
        }
        catch (Exception ex) { ShowToast($"Could not disconnect Discord: {ex.Message}"); }
    }

    async Task ConnectDiscord(DiscordConfig cfg)
    {
        try
        {
            await _bot.Connect(cfg);
            Vault.Write(_discordPath, cfg);
            _discord = cfg;
            UpdateDiscordUi(true);
            TokenBox.Clear();
            DiscordPanel.Visibility = Visibility.Collapsed;
            ShowToast("Discord bot started.");
        }
        catch (Exception ex) { ShowToast($"Discord failed (wrong token?): {ex.Message}"); }
    }

    // ---- game browser ----

    void BrowseGames_Click(object s, RoutedEventArgs e)
    {
        CloseSheets();
        GamesRadio.IsChecked = true;
    }

    void SetSortStyle(string? activeSort)
    {
        var active = (Style)FindResource("AccentButton");
        var normal = (Style)FindResource(typeof(System.Windows.Controls.Button));
        foreach (var btn in new[] { SortPlayingBtn, SortTrendingBtn, SortUpcomingBtn })
            btn.Style = (string)btn.Tag == activeSort ? active : normal;
    }

    void Sort_Click(object s, RoutedEventArgs e)
    {
        var sortId = (string)((FrameworkElement)s).Tag;
        GameSearchBox.Clear();
        _ = LoadGamesAsync(sortId, null);
    }

    void GameSearch_Click(object s, RoutedEventArgs e)
    {
        var q = GameSearchBox.Text.Trim();
        if (q.Length == 0) _ = LoadGamesAsync("top-playing-now", null);
        else _ = LoadGamesAsync(null, q);
    }

    void GameSearch_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        GameSearch_Click(s, e);
        e.Handled = true;
    }

    async Task LoadGamesAsync(string? sortId, string? query)
    {
        var req = ++_gameReqId;
        _gamesLoaded = true;
        SetSortStyle(sortId);
        GameStatus.Text = query is null ? "Loading popular games..." : $"Searching \"{query}\"...";
        GameStatus.Visibility = Visibility.Visible;
        GameResults.ItemsSource = null;
        try
        {
            var list = query is null ? await Roblox.ExploreGames(sortId ?? "top-playing-now") : await Roblox.SearchGames(query);
            Dispatcher.Invoke(() =>
            {
                if (req != _gameReqId) return;
                GameResults.ItemsSource = list;
                GameStatus.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (list.Count == 0) GameStatus.Text = "No games found.";
            });
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                if (req != _gameReqId) return;
                GameStatus.Text = $"Could not load games: {ex.Message}";
                GameStatus.Visibility = Visibility.Visible;
            });
        }
    }

    void PickGame_Click(object s, RoutedEventArgs e)
    {
        var game = (GameEntry)((FrameworkElement)s).DataContext;
        var target = _selected ?? _accounts.FirstOrDefault();
        if (target is null) { ShowToast("Add an account first, then pick a game."); return; }
        target.PrivateServerLink = "";
        target.PlaceId = game.PlaceId;
        ShowToast($"Set {game.Name} ({game.PlaceId}) for {target.Name}.");
    }

    void PickGameAll_Click(object s, RoutedEventArgs e)
    {
        var game = (GameEntry)((FrameworkElement)s).DataContext;
        if (_accounts.Count == 0) { ShowToast("Add an account first, then pick a game."); return; }
        foreach (var a in _accounts)
        {
            a.PrivateServerLink = "";
            a.PlaceId = game.PlaceId;
        }
        ShowToast($"Set {game.Name} ({game.PlaceId}) for all {_accounts.Count} account(s).");
    }

    // ---- settings ----

    /// Dock tiles and activity rows ease in when created; tiles that appear together are staggered 30 ms apart (the first eight).
    void Row_Loaded(object s, RoutedEventArgs e)
    {
        var el = (FrameworkElement)s;
        RoDock.Animations.Enter(el, el.DataContext is Account a ? Math.Clamp(_accounts.IndexOf(a), 0, 8) * 30 : 0);
    }

    void Mode_Changed(object s, RoutedEventArgs e) { if (_ready) { RefreshView(); SaveSettings(); } }

    /// Dashboard, first-run screen (no accounts), simple list, or the built-in game browser.
    void RefreshView()
    {
        var games = GamesRadio.IsChecked == true;
        var simple = ListRadio.IsChecked == true;
        var empty = _accounts.Count == 0;
        GamesView.Visibility = games ? Visibility.Visible : Visibility.Collapsed;
        DashView.Visibility = !games && !simple && !empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyView.Visibility = !games && !simple && empty ? Visibility.Visible : Visibility.Collapsed;
        SimpleView.Visibility = SimpleActions.Visibility = !games && simple ? Visibility.Visible : Visibility.Collapsed;
        Bulk.Visibility = empty ? Visibility.Collapsed : Visibility.Visible; // nothing to start or stop yet
        GreetRun.Text = games ? "Games" : simple ? "Accounts" : "Dashboard";
        if (games && !_gamesLoaded) _ = LoadGamesAsync("top-playing-now", null);
    }

    void Multi_Changed(object s, RoutedEventArgs e)
    {
        if (!_ready || _revertingMulti) return;
        _multiWanted = MultiBox.IsChecked == true;
        ApplyMulti();
        SaveSettings();
    }

    /// If the lock can't be taken (another app or an open Roblox holds it) the box is unticked, but that is not saved:
    /// the preference stays "on" for the next launch.
    void ApplyMulti()
    {
        try { Roblox.SetMultiInstance(MultiBox.IsChecked == true); }
        catch (Exception ex)
        {
            _revertingMulti = true;
            MultiBox.IsChecked = false;
            _revertingMulti = false;
            ShowToast(ex.Message);
        }
    }

    void SetBuddies(bool on)
    {
        if (on && _buddies is null)
        {
            _buddies = new BuddyOverlay(_accounts, _buddyTheme, a =>
            {
                if (a.Running && Roblox.FocusClient(a.Pids)) return;
                RestoreFromTray();
                Select(a);
            });
            _buddies.Show();
        }
        else if (!on && _buddies is not null)
        {
            _buddies.Close();
            _buddies = null;
        }
    }

    void RefreshBuddyThemeUi()
    {
        var active = (Style)FindResource("AccentButton");
        var normal = (Style)FindResource(typeof(System.Windows.Controls.Button));
        foreach (var btn in new[] { BuddyChristmasBtn, BuddyClassicBtn, BuddyCatsBtn, BuddyBotsBtn })
            btn.Style = (string)btn.Tag == _buddyTheme ? active : normal;
    }

    void Buddies_Changed(object s, RoutedEventArgs e)
    {
        if (!_ready) return;
        SetBuddies(BuddiesBox.IsChecked == true);
        SaveSettings();
    }

    void BuddyTheme_Click(object s, RoutedEventArgs e)
    {
        _buddyTheme = (string)((FrameworkElement)s).Tag;
        RefreshBuddyThemeUi();
        _buddies?.SetTheme(_buddyTheme);
        SaveSettings();
    }

    void SaveSettings(long[]? resume = null)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(_settingsPath, JsonSerializer.Serialize(new Settings(ListRadio.IsChecked == true, _multiWanted, resume, _theme.Name, _themes.Where(t => !Themes.Presets.Contains(t)).ToArray(), RoDock.Animations.State.On, BuddiesBox.IsChecked == true, _buddyTheme))); }
        catch { } // a lost preference is not worth an error dialog
    }
}
