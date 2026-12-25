// NetWidget - small desktop widget for Windows 10/11.
// Shows ping (default 8.8.8.8) with a sparkline and packet loss, plus current
// network download / upload speed and session totals.
//
// Command line:  NetWidget.exe [-Target 1.1.1.1] [-IntervalMs 1000] [-TimeoutMs 1000]
// Move:          drag with the left mouse button (position is remembered)
// Pin:           pin button in the top right corner keeps it on top of all windows
// Menu:          right click (always on top, reset totals, exit)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace NetWidget
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string target = "8.8.8.8";
            int intervalMs = 1000, timeoutMs = 1000;
            for (int i = 0; i + 1 < args.Length; i++)
            {
                string key = args[i].TrimStart('-', '/').ToLowerInvariant();
                string val = args[i + 1];
                if (key == "target") { target = val; i++; }
                else if (key == "intervalms" && int.TryParse(val, out var iv)) { intervalMs = Math.Max(200, iv); i++; }
                else if (key == "timeoutms" && int.TryParse(val, out var tv)) { timeoutMs = Math.Max(100, tv); i++; }
            }

            using (var mutex = new Mutex(true, @"Local\NetWidget_8888", out bool created))
            {
                if (!created) return;   // only one copy
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                // Log unexpected errors instead of silently crashing; keep the widget running.
                app.DispatcherUnhandledException += (s, e) => { Log.Error(e.Exception); e.Handled = true; };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error(e.ExceptionObject as Exception);
                TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error(e.Exception); e.SetObserved(); };
                try
                {
                    var widget = new Widget(target, intervalMs, timeoutMs);
                    app.Run(widget.Window);
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                    MessageBox.Show("NetWidget could not start:\n\n" + ex.Message + "\n\nDetails: " + Log.FilePath,
                                    "NetWidget", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    internal static class Log
    {
        public static readonly string FilePath = System.IO.Path.Combine(Settings.Dir, "error.log");
        private const long MaxSize = 256 * 1024;

        public static void Error(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxSize) File.Delete(FilePath);
                File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }

    internal sealed class Settings
    {
        public bool Pinned;
        public double? Left;
        public double? Top;

        public static readonly string Dir =
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetWidget");
        private static readonly string FilePath = System.IO.Path.Combine(Dir, "settings.json");

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                string json = File.ReadAllText(FilePath);
                var m = Regex.Match(json, "\"Pinned\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                if (m.Success) s.Pinned = m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                s.Left = ReadNumber(json, "Left");
                s.Top = ReadNumber(json, "Top");
                if (s.Left == null || s.Top == null) { s.Left = null; s.Top = null; }
            }
            catch { }
            return s;
        }

        private static double? ReadNumber(string json, string name)
        {
            var m = Regex.Match(json, "\"" + name + "\"\\s*:\\s*(-?[0-9]+(?:\\.[0-9]+)?)");
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                return v;
            return null;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string Num(double? v) => v.HasValue ? Math.Round(v.Value).ToString(CultureInfo.InvariantCulture) : "null";
                string json = "{\r\n" +
                              "    \"Pinned\":  " + (Pinned ? "true" : "false") + ",\r\n" +
                              "    \"Left\":  " + Num(Left) + ",\r\n" +
                              "    \"Top\":  " + Num(Top) + "\r\n" +
                              "}";
                // Write to a temp file first so a crash never leaves a half-written settings file.
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch (Exception ex) { Log.Error(ex); }
        }
    }

    internal sealed class Widget
    {
        private const int MaxPoints = 60;
        private const string SkipPattern = "Hyper-V|VirtualBox|VMware|vEthernet|Virtual|Pseudo|Loopback|Bluetooth|TAP-|WAN Miniport";

        public Window Window { get; }

        private readonly string _target;
        private readonly int _timeoutMs;
        private readonly Settings _cfg = Settings.Load();
        private readonly Ping _ping = new Ping();
        private readonly DispatcherTimer _timer = new DispatcherTimer();
        private readonly List<int?> _history = new List<int?>();
        private Task<PingReply> _pingTask;

        private Dictionary<string, (long rx, long tx)> _prev;
        private DateTime _prevTime;
        private double _totalIn, _totalOut;

        private readonly TextBlock _pingText, _lossText, _avgText, _downText, _downTotal, _upText, _upTotal, _pinIcon;
        private readonly Button _pinBtn;
        private readonly Canvas _sparkCanvas;
        private readonly Polyline _spark;
        private readonly MenuItem _menuTop;

        private static readonly Brush Good = Freeze("#4ADE80");
        private static readonly Brush Mid = Freeze("#FACC15");
        private static readonly Brush Bad = Freeze("#F87171");
        private static readonly Brush Dim = Freeze("#80FFFFFF");
        private static readonly Brush PinOn = Freeze("#FACC15");

        private static Brush Freeze(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            b.Freeze();
            return b;
        }

        public Widget(string target, int intervalMs, int timeoutMs)
        {
            _target = target;
            _timeoutMs = timeoutMs;

            string xaml = Xaml.Replace("{TARGET}", SecurityElement.Escape(target));
            Window = (Window)XamlReader.Parse(xaml);

            T Find<T>(string name) where T : class => (T)Window.FindName(name);
            _pingText = Find<TextBlock>("PingText");
            _lossText = Find<TextBlock>("LossText");
            _avgText = Find<TextBlock>("AvgText");
            _downText = Find<TextBlock>("DownText");
            _downTotal = Find<TextBlock>("DownTotal");
            _upText = Find<TextBlock>("UpText");
            _upTotal = Find<TextBlock>("UpTotal");
            _pinIcon = Find<TextBlock>("PinIcon");
            _pinBtn = Find<Button>("PinBtn");
            _sparkCanvas = Find<Canvas>("SparkCanvas");
            _spark = Find<Polyline>("Spark");

            var menu = Window.ContextMenu;
            _menuTop = menu.Items.OfType<MenuItem>().First(m => m.Name == "MenuTop");
            var menuReset = menu.Items.OfType<MenuItem>().First(m => m.Name == "MenuReset");
            var menuExit = menu.Items.OfType<MenuItem>().First(m => m.Name == "MenuExit");

            _pinBtn.Click += (s, e) => SetPinned(!_cfg.Pinned);
            _menuTop.Click += (s, e) => SetPinned(_menuTop.IsChecked);
            menuReset.Click += (s, e) => { _totalIn = 0; _totalOut = 0; _history.Clear(); UpdateNetText(0, 0, 1); DrawSpark(); };
            menuExit.Click += (s, e) => Window.Close();

            Window.MouseLeftButtonDown += (s, e) =>
            {
                try { Window.DragMove(); } catch { }
                SavePosition();
            };
            Window.Loaded += (s, e) => PlaceWindow();
            Window.Closed += (s, e) =>
            {
                _timer.Stop();
                _ping.Dispose();
            };

            _prev = GetCounters();
            _prevTime = DateTime.UtcNow;

            SetPinned(_cfg.Pinned);

            _timer.Interval = TimeSpan.FromMilliseconds(intervalMs);
            _timer.Tick += (s, e) =>
            {
                try { UpdatePing(); } catch { }
                try { UpdateNet(); } catch { }
            };
            _timer.Start();
            UpdatePing();
        }

        // ---------- window ----------
        private void PlaceWindow()
        {
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
            if (_cfg.Left is double x && _cfg.Top is double y &&
                x >= vl - Window.ActualWidth + 40 && x <= vl + vw - 40 &&
                y >= vt && y <= vt + vh - 40)
            {
                Window.Left = x;
                Window.Top = y;
            }
            else
            {
                var wa = SystemParameters.WorkArea;
                Window.Left = wa.Right - Window.ActualWidth - 16;
                Window.Top = wa.Top + 16;
            }
            Window.Opacity = 1;   // shown only after it is in place, so it does not jump
        }

        private void SavePosition()
        {
            _cfg.Left = Math.Round(Window.Left);
            _cfg.Top = Math.Round(Window.Top);
            _cfg.Save();
        }

        private void SetPinned(bool on)
        {
            _cfg.Pinned = on;
            Window.Topmost = on;
            _menuTop.IsChecked = on;
            if (on)
            {
                _pinIcon.Text = "\uE840";       // filled pin
                _pinIcon.Foreground = PinOn;
                _pinBtn.ToolTip = "Pinned on top (click to unpin)";
            }
            else
            {
                _pinIcon.Text = "\uE718";       // outline pin
                _pinIcon.Foreground = Dim;
                _pinBtn.ToolTip = "Pin on top of all windows";
            }
            _cfg.Save();
        }

        // ---------- ping ----------
        private static Brush PingBrush(int? ms) =>
            ms == null ? Bad : ms < 60 ? Good : ms < 150 ? Mid : Bad;

        private void UpdatePing()
        {
            var t = _pingTask;
            if (t != null && t.IsCompleted)
            {
                int? ms = null;
                string failText = "timeout";
                if (t.Status == TaskStatus.RanToCompletion)
                {
                    if (t.Result.Status == IPStatus.Success) ms = (int)t.Result.RoundtripTime;
                    else if (t.Result.Status != IPStatus.TimedOut) failText = "no route";
                }
                else
                {
                    failText = "error";   // e.g. no network, or the host name cannot be resolved
                }
                _history.Add(ms);
                while (_history.Count > MaxPoints) _history.RemoveAt(0);
                _pingTask = null;

                _pingText.Text = ms == null ? failText : ms + " ms";
                _pingText.Foreground = PingBrush(ms);

                var ok = _history.Where(v => v.HasValue).Select(v => v.Value).ToList();
                double loss = _history.Count == 0 ? 0 : 100.0 * (_history.Count - ok.Count) / _history.Count;
                _lossText.Text = string.Format("loss {0:0}% ({1}s)", loss, _history.Count);
                _avgText.Text = ok.Count == 0 ? "" :
                    string.Format("min {0} / avg {1:0} / max {2}", ok.Min(), ok.Average(), ok.Max());
                DrawSpark();
            }
            if (_pingTask == null)
            {
                try { _pingTask = _ping.SendPingAsync(_target, _timeoutMs); }
                catch (Exception ex) { _pingTask = Task.FromException<PingReply>(ex); }   // shown as "error" next tick
            }
        }

        private void DrawSpark()
        {
            double w = _sparkCanvas.ActualWidth, h = _sparkCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;
            var ok = _history.Where(v => v.HasValue).Select(v => v.Value).ToList();
            double max = Math.Max(100, ok.Count > 0 ? ok.Max() : 0);
            var pts = new PointCollection();
            double step = w / (MaxPoints - 1);
            int offset = MaxPoints - _history.Count;
            for (int i = 0; i < _history.Count; i++)
            {
                int? v = _history[i];
                double y = v == null ? 1 : h - 2 - ((h - 4) * v.Value / max);
                pts.Add(new Point((offset + i) * step, y));
            }
            _spark.Points = pts;
            _spark.Stroke = PingBrush(_history.Count > 0 ? _history[_history.Count - 1] : null);
        }

        // ---------- network ----------
        private static Dictionary<string, (long rx, long tx)> GetCounters()
        {
            var result = new Dictionary<string, (long, long)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (Regex.IsMatch(nic.Description ?? "", SkipPattern) || Regex.IsMatch(nic.Name ?? "", SkipPattern)) continue;
                try
                {
                    var s = nic.GetIPStatistics();
                    result[nic.Id] = (s.BytesReceived, s.BytesSent);
                }
                catch { }
            }
            return result;
        }

        private void UpdateNet()
        {
            var now = DateTime.UtcNow;
            var cur = GetCounters();
            double dt = (now - _prevTime).TotalSeconds;
            if (dt <= 0) return;
            double din = 0, dout = 0;
            foreach (var kv in cur)
            {
                if (!_prev.TryGetValue(kv.Key, out var p)) continue;
                long a = kv.Value.rx - p.rx, b = kv.Value.tx - p.tx;
                if (a > 0) din += a;    // counters can reset when an adapter reconnects
                if (b > 0) dout += b;
            }
            _prev = cur;
            _prevTime = now;
            _totalIn += din;
            _totalOut += dout;
            UpdateNetText(din, dout, dt);
        }

        private void UpdateNetText(double din, double dout, double dt)
        {
            _downText.Text = FormatRate(din / dt);
            _upText.Text = FormatRate(dout / dt);
            _downTotal.Text = FormatBytes(_totalIn);
            _upTotal.Text = FormatBytes(_totalOut);
        }

        private static string FormatRate(double bytesPerSec)
        {
            double bits = bytesPerSec * 8;
            if (bits >= 1e9) return string.Format("{0:0.00} Gbps", bits / 1e9);
            if (bits >= 1e6) return string.Format("{0:0.0} Mbps", bits / 1e6);
            return string.Format("{0:0} Kbps", bits / 1e3);
        }

        private static string FormatBytes(double b)
        {
            const double KB = 1024, MB = KB * 1024, GB = MB * 1024, TB = GB * 1024;
            if (b >= TB) return string.Format("{0:0.00} TB", b / TB);
            if (b >= GB) return string.Format("{0:0.00} GB", b / GB);
            if (b >= MB) return string.Format("{0:0.0} MB", b / MB);
            return string.Format("{0:0} KB", b / KB);
        }

        // ---------- layout ----------
        private const string Xaml = @"
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
        Title=""NetWidget"" WindowStyle=""None"" AllowsTransparency=""True""
        Background=""Transparent"" Topmost=""False"" ShowInTaskbar=""True""
        ResizeMode=""NoResize"" SizeToContent=""WidthAndHeight""
        FontFamily=""Segoe UI Variable Text, Segoe UI"" UseLayoutRounding=""True"" Opacity=""0"">
  <Border CornerRadius=""12"" Background=""#E6202127"" BorderBrush=""#30FFFFFF""
          BorderThickness=""1"" Padding=""14,10,14,12"">
    <StackPanel Width=""190"">
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width=""*""/>
          <ColumnDefinition Width=""Auto""/>
          <ColumnDefinition Width=""Auto""/>
        </Grid.ColumnDefinitions>
        <TextBlock Grid.Column=""0"" Text=""PING {TARGET}"" Foreground=""#99FFFFFF"" FontSize=""11""
                   VerticalAlignment=""Center""/>
        <TextBlock Grid.Column=""1"" x:Name=""PingText"" Text=""..."" Foreground=""#FFFFFF"" FontSize=""20""
                   FontWeight=""SemiBold"" VerticalAlignment=""Center""/>
        <Button Grid.Column=""2"" x:Name=""PinBtn"" Width=""22"" Height=""22"" Margin=""6,0,-6,0""
                VerticalAlignment=""Center"" Cursor=""Hand"" Focusable=""False"">
          <Button.Template>
            <ControlTemplate TargetType=""Button"">
              <Border x:Name=""Bd"" Background=""Transparent"" CornerRadius=""5"">
                <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property=""IsMouseOver"" Value=""True"">
                  <Setter TargetName=""Bd"" Property=""Background"" Value=""#26FFFFFF""/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Button.Template>
          <TextBlock x:Name=""PinIcon"" FontFamily=""Segoe Fluent Icons, Segoe MDL2 Assets""
                     FontSize=""12"" Text=""&#xE718;"" Foreground=""#80FFFFFF""/>
        </Button>
      </Grid>
      <Border Height=""30"" Margin=""0,4,0,2"" Background=""#14FFFFFF"" CornerRadius=""4""
              ClipToBounds=""True"">
        <Canvas x:Name=""SparkCanvas"">
          <Polyline x:Name=""Spark"" Stroke=""#4ADE80"" StrokeThickness=""1.5""
                    StrokeLineJoin=""Round""/>
        </Canvas>
      </Border>
      <Grid Margin=""0,0,0,6"">
        <TextBlock x:Name=""LossText"" Text=""loss 0%"" Foreground=""#80FFFFFF"" FontSize=""10""/>
        <TextBlock x:Name=""AvgText"" Text="""" Foreground=""#80FFFFFF"" FontSize=""10""
                   HorizontalAlignment=""Right""/>
      </Grid>
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width=""*""/>
          <ColumnDefinition Width=""*""/>
        </Grid.ColumnDefinitions>
        <StackPanel Grid.Column=""0"">
          <TextBlock Text=""&#x2193; IN"" Foreground=""#60A5FA"" FontSize=""11"" FontWeight=""SemiBold""/>
          <TextBlock x:Name=""DownText"" Text=""0 Kbps"" Foreground=""#FFFFFF"" FontSize=""15""/>
          <TextBlock x:Name=""DownTotal"" Text=""0 KB"" Foreground=""#80FFFFFF"" FontSize=""10""/>
        </StackPanel>
        <StackPanel Grid.Column=""1"">
          <TextBlock Text=""&#x2191; OUT"" Foreground=""#F472B6"" FontSize=""11"" FontWeight=""SemiBold""/>
          <TextBlock x:Name=""UpText"" Text=""0 Kbps"" Foreground=""#FFFFFF"" FontSize=""15""/>
          <TextBlock x:Name=""UpTotal"" Text=""0 KB"" Foreground=""#80FFFFFF"" FontSize=""10""/>
        </StackPanel>
      </Grid>
    </StackPanel>
  </Border>
  <Window.ContextMenu>
    <ContextMenu>
      <MenuItem x:Name=""MenuTop"" Header=""Always on top"" IsCheckable=""True""/>
      <MenuItem x:Name=""MenuReset"" Header=""Reset totals""/>
      <Separator/>
      <MenuItem x:Name=""MenuExit"" Header=""Exit""/>
    </ContextMenu>
  </Window.ContextMenu>
</Window>";
    }
}
