using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Puls
{
    internal sealed partial class Dashboard : Window
    {
        private static SolidColorBrush Color(string hex)
        {
            var c = (SolidColorBrush)new BrushConverter().ConvertFromString("#" + hex);
            c.Freeze();
            return c;
        }
        private static readonly Brush Fore = Color("F1F6FC"), Dim = Color("A5B6CA"), Surface = Color("1B2430"),
            Track = Color("303E4E"), Mint = Color("54E0B7"), Sky = Color("79BDFF"), Violet = Color("C1ABFF"),
            Amber = Color("FFCA72"), Red = Color("FF8B92"), Ink = Color("102726");
        private readonly Brush[] shades = { Color("293442"), Color("153A33"), Color("433624"), Color("49292F") };
        private readonly Monitor m;
        private readonly Analysis ai;
        private readonly Action quit;
        private readonly Border root;
        private readonly RadioButton[] tabs;
        private readonly StackPanel content, alerts;
        private readonly ScrollViewer scroll;
        private int page, selected = -1;
        private string chosenModel, bannerText;
        private bool moved, dragging, switching, shuttingDown;
        private const double PanelWidth = 432, PanelHeight = 688;
        private TextBlock cpu, ram, ramBytes, read, write, busy;
        private TextBlock localText, peaks;
        private Spark cpuLine, ramLine;

        private T Find<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }
        private Preferences Pref { get { return m.Pref; } }
        internal bool HasDraft { get { return editing || editingRouter || preview != null || !IsEnabled; } }

        internal Dashboard(Monitor monitor, Analysis analysis, Action exit)
        {
            m = monitor;
            if (m.Updates != null) m.Updates.Changed += UpdateVersionDisplay;
            ai = analysis;
            quit = exit;
            Title = "Пульс";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            UseLayoutRounding = true;
            Width = PanelWidth;
            Height = PanelHeight;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))
                root = (Border)XamlReader.Load(stream);
            Content = root;
            content = Find<StackPanel>("ContentPanel");
            alerts = Find<StackPanel>("Banners");
            scroll = Find<ScrollViewer>("Scroller");
            tabs = new[] { "HomeTab", "DiskTab", "AiTab", "PrefsTab", "NetworkTab" }.Select(Find<RadioButton>).ToArray();
            m.Net.Changed += () => { if (IsVisible && page == 4 && !editingRouter) NetworkPage(false); };
            foreach (RadioButton tab in tabs) tab.Checked += (s, e) => {
                if (!switching) Select(Array.IndexOf(tabs, (RadioButton)s));
            };
            Find<Button>("Dismiss").Click += (s, e) => Hide();
            Find<Button>("Refresh").Click += (s, e) => m.Scan();
            Button pin = Find<Button>("Pin");
            Topmost = Pref.Extra.Pinned;
            Action showPin = () => {
                pin.Foreground = Topmost ? Mint : Dim;
                pin.Content = Topmost ? "\uE77A" : "\uE718";
                pin.ToolTip = Topmost ? "Открепить" : "Закрепить поверх окон";
            };
            showPin();
            pin.Click += (s, e) => {
                Topmost = !Topmost;
                showPin();
                Pref.Extra.Pinned = Topmost;
                Save();
            };
            Find<StackPanel>("Drag").MouseLeftButtonDown += (s, e) => {
                if (!IsVisible || dragging || e.ButtonState != MouseButtonState.Pressed) return;
                Point start = new Point(Left, Top);
                dragging = true;
                try { DragMove(); }
                catch (InvalidOperationException) { } // Button released before the modal move started.
                catch (Win32Exception) { } // Display disconnected while moving the window.
                finally { dragging = false; }
                if (Math.Abs(Left - start.X) > 2 || Math.Abs(Top - start.Y) > 2) moved = true;
                Refit();
            };
            PreviewKeyDown += (s, e) => {
                if (e.Key == Key.Escape) { Hide(); e.Handled = true; }
                if (e.Key == Key.F5) { m.Scan(); e.Handled = true; }
                if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
                {
                    int step = (Keyboard.Modifiers & ModifierKeys.Shift) == 0 ? 1 : -1;
                    var order = new[] { 0, 1, 4, 2, 3 };
                    Select(order[(Array.IndexOf(order, page) + step + order.Length) % order.Length]);
                    tabs[page].Focus();
                    e.Handled = true;
                }
            };
            Closing += (s, e) => {
                if (!shuttingDown && !Dispatcher.HasShutdownStarted) { e.Cancel = true; Hide(); }
            };
            IsVisibleChanged += (s, e) => { if (!IsVisible) { preview = null; CloseEditor(); } };
            SourceInitialized += (s, e) => {
                var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
                if (source != null) source.AddHook(DisplayMessage);
            };
        }

        internal void Open(int tab)
        {
            if (!IsVisible)
            {
                new WindowInteropHelper(this).EnsureHandle();
                moved = false;
                FitScreen(Forms.Screen.FromPoint(Forms.Cursor.Position));
            }
            else Refit();
            Select(tab < 0 ? page : tab);
            if (!IsVisible) Show();
            Activate();
            tabs[page].Focus();
        }

        private IntPtr DisplayMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int DisplayChanged = 0x7E, SettingChanged = 0x1A, WorkAreaChanged = 0x2F, DpiChanged = 0x2E0;
            if (IsVisible && (message == DisplayChanged || message == DpiChanged ||
                (message == SettingChanged && wParam == new IntPtr(WorkAreaChanged))))
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Refit));
            return IntPtr.Zero;
        }

        private void Refit()
        {
            if (!IsVisible || dragging || shuttingDown || Dispatcher.HasShutdownStarted) return;
            FitScreen(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
        }

        private void FitScreen(Forms.Screen screen)
        {
            // Screen and the window share the DPI awareness specified by the manifest.
            var r = screen.WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            Fit(new Rect(r.X / dpi.DpiScaleX, r.Y / dpi.DpiScaleY,
                r.Width / dpi.DpiScaleX, r.Height / dpi.DpiScaleY));
        }

        private void Fit(Rect area)
        {
            if (area.Width <= 0 || area.Height <= 0) return;
            // Prefer a scrollable body and wrapping labels. Scale only on unusually tiny desktops.
            const double compactWidth = 376, compactHeight = 240;
            double x = Math.Min(12, Math.Max(0, (area.Width - compactWidth) / 2));
            double y = Math.Min(12, Math.Max(0, (area.Height - compactHeight) / 2));
            double width = area.Width - 2 * x, height = area.Height - 2 * y;
            double scale = Math.Min(1, Math.Min(width / compactWidth, height / compactHeight));
            root.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
            Width = Math.Min(width, PanelWidth * scale);
            Height = Math.Min(height, PanelHeight * scale);
            double right = area.Right - Width, bottom = area.Bottom - Height;
            Left = moved ? Math.Max(area.Left, Math.Min(Left, right)) : right - x;
            Top = moved ? Math.Max(area.Top, Math.Min(Top, bottom)) : bottom - y;
        }

        private void Select(int tab)
        {
            editingRouter = false;
            showingHistory = false;
            if (tab != 2) CloseEditor();
            if (page != tab) preview = null;
            page = tab;
            switching = true;
            tabs[page].IsChecked = true;
            switching = false;
            scroll.ScrollToHome();
            bannerText = null;
            Render(true);
        }

        internal void Render(bool refresh)
        {
            int value = m.Status;
            var tone = Tone(value);
            Find<Border>("StatusBox").Background = shades[value + 1];
            Find<Ellipse>("Dot").Fill = tone;
            var label = Find<TextBlock>("StatusText");
            label.Foreground = tone;
            label.Text = value == -1 ? (m.StorageData == null ? "Проверка" : "Часть данных") :
                value == 0 ? "В норме" : value == 1 ? "Внимание" : "Критично";
            Find<Button>("Refresh").IsEnabled = !m.Scanning;
            Find<TextBlock>("Uptime").Text = m.Current.Uptime == TimeSpan.Zero ? "" : "В работе  " + Format.Uptime(m.Current.Uptime);
            Find<TextBlock>("Stamp").Text = m.Scanning ? "Проверка дисков…" :
                m.LastScan == default(DateTime) ? "Подготовка…" : "Диски  " + m.LastScan.ToLocalTime().ToString("HH:mm:ss");
            var list = new List<string>();
            if (page == 0 || page == 1)
            {
                list.AddRange(m.Issues.Select(i => i.Text));
                if (m.Slow) list.Add("Проверка затянулась. Данные могут устареть.");
                if (m.StorageData != null && !string.IsNullOrEmpty(m.StorageData.Error)) list.Add(m.StorageData.Error);
            }
            if (Pref.ReadFailed) list.Add("Не удалось прочитать или сохранить настройки.");
            string all = string.Join("\n", list);
            if (bannerText != all)
            {
                bannerText = all;
                alerts.Children.Clear();
                if (all != "") alerts.Children.Add(Card(Paragraph(all, value == 2 ? Red : Amber), value == 2 ? shades[3] : shades[2]));
            }
            if (refresh && (page != 3 || content.Tag == null || (int)content.Tag != 3))
            {
                if (page == 0) Home();
                if (page == 1) Details();
                if (page == 2) AnalysisPage();
                if (page == 3) Settings();
                if (page == 4 && !editingRouter) NetworkPage(true);
                content.Tag = page;
            }
            if (page == 0 && cpu != null)
            {
                Sample s = m.Current;
                cpu.Text = Format.Percent(s.Cpu);
                ram.Text = Format.Percent(s.Memory);
                ramBytes.Text = s.Memory.HasValue ? Format.Amount(s.TotalRam - s.AvailableRam, true) + " из " +
                    Format.Amount(s.TotalRam, true) : "Нет данных";
                read.Text = Format.Speed(s.ReadSpeed);
                write.Text = Format.Speed(s.WriteSpeed);
                busy.Text = Format.Percent(s.DiskBusy);
                cpuLine.InvalidateVisual();
                ramLine.InvalidateVisual();
            }
            if (page == 2) UpdateLocal();
        }

        private static Brush Tone(int level) { return level == 0 ? Mint : level == 1 ? Amber : level == 2 ? Red : Dim; }
        private static TextBlock Text(string text, double size = 13, Brush fg = null, bool bold = false)
        {
            return new TextBlock { Text = text, Foreground = fg ?? Fore, FontSize = size,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap };
        }
        private static TextBlock Paragraph(string text, Brush fg = null, double size = 13)
        {
            var t = Text(text, size, fg ?? Dim);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            t.LineHeight = size + 6;
            return t;
        }
        private static T Gap<T>(T el, double top) where T : FrameworkElement
        {
            el.Margin = new Thickness(0, top, 0, 0);
            return el;
        }
        private static StackPanel Column(params UIElement[] items)
        {
            var col = new StackPanel();
            foreach (var item in items) col.Children.Add(item);
            return col;
        }
        private static DockPanel Row(FrameworkElement left, FrameworkElement right)
        {
            var row = new DockPanel();
            DockPanel.SetDock(right, System.Windows.Controls.Dock.Right);
            right.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(right);
            row.Children.Add(left);
            return row;
        }
        private static Border Card(UIElement child, Brush brush = null, double top = 10, double pad = 14)
        {
            return new Border { CornerRadius = new CornerRadius(13), Background = brush ?? Surface,
                Padding = new Thickness(pad), Child = child, Margin = new Thickness(0, top, 0, 0) };
        }
        private Button ActionButton(object label, Action click, bool accent = false)
        {
            var b = new Button { Style = (Style)root.FindResource("Button"), Content = label,
                Background = accent ? Mint : Track, Foreground = accent ? Ink : Fore, FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(10, 8, 10, 8) };
            b.Click += (s, e) => click();
            return b;
        }
        private void Section(string title, string note = "")
        {
            content.Children.Add(Gap(Row(Text(title, 15, Fore, true), Text(note, 12, Dim)), 15));
        }
        private void Exit() { shuttingDown = true; quit(); }
    }

    internal sealed class Spark : FrameworkElement
    {
        private readonly List<Sample> samples;
        private readonly Func<Sample, double?> select;
        private readonly Pen stroke;
        private readonly Brush fill;

        internal Spark(List<Sample> history, Func<Sample, double?> get, Brush tone)
        {
            samples = history;
            select = get;
            Height = 40;
            stroke = new Pen(tone, 1.8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            stroke.Freeze();
            var c = ((SolidColorBrush)tone).Color;
            fill = new LinearGradientBrush(System.Windows.Media.Color.FromArgb(78, c.R, c.G, c.B),
                System.Windows.Media.Color.FromArgb(0, c.R, c.G, c.B), 90);
            fill.Freeze();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth - 4, h = ActualHeight - 5;
            if (w < 1 || h < 1) return;
            var rule = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(24, 215, 228, 243)), 1);
            for (int i = 0; i < 3; i++)
            {
                double y = 2 + i * h / 2;
                dc.DrawLine(rule, new Point(0, y), new Point(w + 4, y));
            }
            var dots = new List<Point>();
            for (int i = 0; i < samples.Count; ++i)
            {
                double? value = select(samples[i]);
                if (!value.HasValue) { DrawLine(dc, dots); dots.Clear(); continue; }
                dots.Add(new Point(2 + w * (30 + i + 1 - samples.Count) / 30, 2 + h * (1 - value.Value / 100)));
            }
            DrawLine(dc, dots);
        }

        private void DrawLine(DrawingContext dc, List<Point> dots)
        {
            if (dots.Count == 0) return;
            var last = dots[dots.Count - 1];
            var shape = new StreamGeometry();
            using (var g = shape.Open())
            {
                g.BeginFigure(new Point(dots[0].X, Height), true, false);
                g.LineTo(dots[0], false, false);
                g.PolyLineTo(dots, true, true);
                g.LineTo(new Point(last.X, Height), false, false);
            }
            dc.DrawGeometry(fill, stroke, shape);
            dc.DrawEllipse(stroke.Brush, null, last, 2.4, 2.4);
        }
    }
}
