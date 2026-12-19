using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RoDock;

/// Lightweight transparent taskbar-edge overlay where each Roblox account walks around as a crisp pixel-art buddy
/// reflecting its live state (strolling = in game, sprinting = launching, pacing = retrying, alert = error, sleeping = stopped).
/// Ticks at 12 FPS (retro pixel cadence, <0.2% CPU) and is completely click-through everywhere except on the buddies themselves.
public partial class BuddyOverlay : Window
{
    const double SpriteSize = 48;
    const double GroundY = 112 - SpriteSize - 2; // sits cleanly right on top of the Windows taskbar

    sealed class Actor
    {
        public required Account Account;
        public required Grid Root;
        public required Image Sprite;
        public required Border Bubble;
        public required TextBlock BubbleText;
        public required Border HoverTip;
        public required TextBlock HoverText;
        public double X, Y = GroundY, Vx, Vy;
        public bool FacingLeft;
        public bool Hovering, Dragging;
        public double DragOffsetX, DragOffsetY;
        public Point DragStart;
        public int PauseTicks, StepPhase;
        public Dictionary<(BuddyPose Pose, bool Flip), BitmapSource> Frames = [];
    }

    sealed class Flake
    {
        public required Rectangle Rect;
        public double X, Y, Vy, Drift, Phase;
    }

    readonly ObservableCollection<Account> _accounts;
    readonly Action<Account> _onClick;
    readonly Dictionary<Account, Actor> _actors = [];
    readonly List<Flake> _flakes = [];
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(83) }; // ~12 FPS
    string _theme;
    int _tick;

    public BuddyOverlay(ObservableCollection<Account> accounts, string theme, Action<Account> onClick)
    {
        _accounts = accounts;
        _theme = theme;
        _onClick = onClick;
        InitializeComponent();
        PositionOnWorkArea();
        InitSnow();
        SyncAccounts();
        _accounts.CollectionChanged += OnAccountsChanged;
        _timer.Tick += (_, _) => Step();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _accounts.CollectionChanged -= OnAccountsChanged;
        };
    }

    public void SetTheme(string theme)
    {
        if (_theme == theme) return;
        _theme = theme;
        foreach (var actor in _actors.Values)
            actor.Frames = BuildFrames(_theme, actor.Account.UserId);
        UpdateSnowVisibility();
    }

    void PositionOnWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left;
        Width = wa.Width;
        Top = wa.Bottom - Height;
    }

    static Dictionary<(BuddyPose, bool), BitmapSource> BuildFrames(string theme, long userId)
    {
        var map = new Dictionary<(BuddyPose, bool), BitmapSource>(10);
        foreach (var pose in Enum.GetValues<BuddyPose>())
        {
            map[(pose, false)] = BuddySprites.Render(theme, pose, userId, flipX: false);
            map[(pose, true)] = BuddySprites.Render(theme, pose, userId, flipX: true);
        }
        return map;
    }

    void InitSnow()
    {
        var snowBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
        snowBrush.Freeze();
        for (var i = 0; i < 24; i++)
        {
            var sz = Random.Shared.Next(2, 5);
            var r = new Rectangle { Width = sz, Height = sz, Fill = snowBrush, IsHitTestVisible = false };
            var f = new Flake
            {
                Rect = r,
                X = Random.Shared.NextDouble() * Math.Max(800, Width),
                Y = Random.Shared.NextDouble() * Height,
                Vy = 0.7 + Random.Shared.NextDouble() * 1.1,
                Drift = 0.4 + Random.Shared.NextDouble() * 0.7,
                Phase = Random.Shared.NextDouble() * Math.PI * 2,
            };
            Canvas.SetLeft(r, f.X);
            Canvas.SetTop(r, f.Y);
            Stage.Children.Add(r);
            _flakes.Add(f);
        }
        UpdateSnowVisibility();
    }

    void UpdateSnowVisibility()
    {
        var vis = _theme == "Christmas" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var f in _flakes) f.Rect.Visibility = vis;
    }

    void OnAccountsChanged(object? s, NotifyCollectionChangedEventArgs e) => SyncAccounts();

    void SyncAccounts()
    {
        foreach (var removed in _actors.Keys.Where(a => !_accounts.Contains(a)).ToList())
        {
            Stage.Children.Remove(_actors[removed].Root);
            _actors.Remove(removed);
        }

        var idx = 0;
        var span = Math.Max(300, Width - 160);
        foreach (var a in _accounts)
        {
            if (_actors.ContainsKey(a)) { idx++; continue; }
            var sprite = new Image { Width = SpriteSize, Height = SpriteSize, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(sprite, BitmapScalingMode.NearestNeighbor);

            var bubbleText = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
            var bubble = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 1, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -18, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = bubbleText,
            };

            var hoverText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
            var hoverTip = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x14, 0x14, 0x18)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -36, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = hoverText,
            };

            var root = new Grid { Width = SpriteSize, Height = SpriteSize, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            root.Children.Add(sprite);
            root.Children.Add(bubble);
            root.Children.Add(hoverTip);

            var startX = 80 + (idx * 96 + Random.Shared.Next(20, 60)) % span;
            var actor = new Actor
            {
                Account = a,
                Root = root,
                Sprite = sprite,
                Bubble = bubble,
                BubbleText = bubbleText,
                HoverTip = hoverTip,
                HoverText = hoverText,
                X = startX,
                Vx = Random.Shared.Next(2) == 0 ? 1.8 : -1.8,
                FacingLeft = false,
                Frames = BuildFrames(_theme, a.UserId),
            };

            root.MouseEnter += (_, _) => { actor.Hovering = true; actor.HoverTip.Visibility = Visibility.Visible; };
            root.MouseLeave += (_, _) => { actor.Hovering = false; if (!actor.Dragging) actor.HoverTip.Visibility = Visibility.Collapsed; };
            root.MouseLeftButtonDown += (_, e) =>
            {
                actor.Dragging = true;
                actor.DragStart = e.GetPosition(Stage);
                actor.DragOffsetX = actor.DragStart.X - actor.X;
                actor.DragOffsetY = actor.DragStart.Y - actor.Y;
                root.CaptureMouse();
                e.Handled = true;
            };
            root.MouseMove += (_, e) =>
            {
                if (!actor.Dragging) return;
                var pt = e.GetPosition(Stage);
                actor.X = Math.Clamp(pt.X - actor.DragOffsetX, 0, Math.Max(0, Width - SpriteSize));
                actor.Y = Math.Clamp(pt.Y - actor.DragOffsetY, 0, GroundY);
                Canvas.SetLeft(root, actor.X);
                Canvas.SetTop(root, actor.Y);
            };
            root.MouseLeftButtonUp += (_, e) =>
            {
                if (!actor.Dragging) return;
                actor.Dragging = false;
                root.ReleaseMouseCapture();
                var pt = e.GetPosition(Stage);
                if (Math.Abs(pt.X - actor.DragStart.X) < 6 && Math.Abs(pt.Y - actor.DragStart.Y) < 6)
                    _onClick(actor.Account);
                e.Handled = true;
            };

            Canvas.SetLeft(root, actor.X);
            Canvas.SetTop(root, actor.Y);
            Stage.Children.Add(root);
            _actors[a] = actor;
            idx++;
        }
    }

    static readonly SolidColorBrush WarnBrush = FreezeBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
    static readonly SolidColorBrush BadBrush = FreezeBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
    static readonly SolidColorBrush WorkBrush = FreezeBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
    static readonly SolidColorBrush IdleBrush = FreezeBrush(Color.FromArgb(0xB8, 0x3A, 0x3A, 0x44));
    static SolidColorBrush FreezeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    void Step()
    {
        _tick++;
        var maxX = Math.Max(0, Width - SpriteSize);

        // Gentle pixel snowflakes when Christmas theme is active.
        if (_theme == "Christmas")
        {
            foreach (var f in _flakes)
            {
                f.Y += f.Vy;
                f.X += Math.Sin(_tick * 0.12 + f.Phase) * f.Drift;
                if (f.Y > Height) { f.Y = -4; f.X = Random.Shared.NextDouble() * Math.Max(800, Width); }
                if (f.X < 0) f.X = Width; else if (f.X > Width) f.X = 0;
                Canvas.SetLeft(f.Rect, f.X);
                Canvas.SetTop(f.Rect, f.Y);
            }
        }

        foreach (var a in _actors.Values)
        {
            var kind = a.Account.StatusKind;
            var telemetry = a.Account.TelemetryText;
            a.HoverText.Text = string.IsNullOrEmpty(telemetry)
                ? $"{a.Account.Name} · {a.Account.TileLabel}"
                : $"{a.Account.Name} · {a.Account.TileLabel} ({telemetry})";

            if (a.Dragging)
            {
                a.Sprite.Source = a.Frames[(BuddyPose.Alert, a.FacingLeft)];
                continue;
            }

            // Gravity when dropped from a drag or hopping.
            if (a.Y < GroundY || a.Vy < 0)
            {
                a.Vy += 1.6;
                a.Y = Math.Min(GroundY, a.Y + a.Vy);
                if (a.Y >= GroundY) a.Vy = 0;
            }

            BuddyPose pose;
            switch (kind)
            {
                case Kind.Idle:
                    pose = BuddyPose.Sleep;
                    a.Bubble.Background = IdleBrush;
                    a.BubbleText.Text = ((_tick / 6) % 3) switch { 0 => "z", 1 => "zZ", _ => "zZz" };
                    a.Bubble.Visibility = Visibility.Visible;
                    break;

                case Kind.Bad:
                    pose = BuddyPose.Alert;
                    a.Bubble.Background = BadBrush;
                    a.BubbleText.Text = "!";
                    a.Bubble.Visibility = Visibility.Visible;
                    break;

                case Kind.Warn:
                    // Nervous little hop + pacing with retry countdown.
                    if (!a.Hovering)
                    {
                        var speed = 2.6;
                        a.X += a.FacingLeft ? -speed : speed;
                        if (a.X <= 0) { a.X = 0; a.FacingLeft = false; }
                        else if (a.X >= maxX) { a.X = maxX; a.FacingLeft = true; }
                        else if (Random.Shared.Next(30) == 0) a.FacingLeft = !a.FacingLeft;
                        if (a.Y >= GroundY && Random.Shared.Next(24) == 0) a.Vy = -6.5;
                    }
                    pose = (_tick / 2) % 2 == 0 ? BuddyPose.Alert : BuddyPose.Walk2;
                    a.Bubble.Background = WarnBrush;
                    a.BubbleText.Text = a.Account.TileLabel.Replace("Retrying · ", "");
                    a.Bubble.Visibility = Visibility.Visible;
                    break;

                case Kind.Working:
                    // Sprinting excitedly while launching/joining.
                    if (!a.Hovering)
                    {
                        var speed = 4.6;
                        a.X += a.FacingLeft ? -speed : speed;
                        if (a.X <= 0) { a.X = 0; a.FacingLeft = false; }
                        else if (a.X >= maxX) { a.X = maxX; a.FacingLeft = true; }
                    }
                    pose = (_tick / 2) % 2 == 0 ? BuddyPose.Run : BuddyPose.Walk2;
                    a.Bubble.Background = WorkBrush;
                    a.BubbleText.Text = "...";
                    a.Bubble.Visibility = Visibility.Visible;
                    break;

                default: // Kind.Good (In game): happy strolling & occasional celebratory hop!
                    a.Bubble.Visibility = Visibility.Collapsed;
                    if (!a.Hovering)
                    {
                        if (a.PauseTicks > 0)
                        {
                            a.PauseTicks--;
                            pose = BuddyPose.Walk1;
                        }
                        else
                        {
                            var speed = 1.9;
                            a.X += a.FacingLeft ? -speed : speed;
                            if (a.X <= 0) { a.X = 0; a.FacingLeft = false; }
                            else if (a.X >= maxX) { a.X = maxX; a.FacingLeft = true; }
                            else if (Random.Shared.Next(90) == 0) { a.PauseTicks = Random.Shared.Next(12, 32); if (Random.Shared.Next(2) == 0) a.FacingLeft = !a.FacingLeft; }
                            if (a.Y >= GroundY && Random.Shared.Next(140) == 0) a.Vy = -7.5; // happy little jump!
                            pose = (++a.StepPhase / 3) % 2 == 0 ? BuddyPose.Walk1 : BuddyPose.Walk2;
                        }
                    }
                    else pose = BuddyPose.Walk1;
                    break;
            }

            a.Sprite.Source = a.Frames[(pose, a.FacingLeft)];
            Canvas.SetLeft(a.Root, a.X);
            Canvas.SetTop(a.Root, a.Y);
        }
    }
}
