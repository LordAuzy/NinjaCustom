using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;

namespace NinjaTrader.NinjaScript.Indicators
{
    public enum DATradeSnapshotCaptureMode
    {
        NativeChart,
        ScreenChart,
        ScreenWindow,
        ScreenMonitor
    }

    public class DATradeSnapshot : Indicator
    {
        private Account monitoredAccount;
        private ChartControl chart;
        private string chartInstrument;
        private volatile bool active;
        private readonly object gate = new object();
        private readonly HashSet<string> seen = new HashSet<string>();
        private readonly string instanceId = Guid.NewGuid().ToString("N").Substring(0, 8);
        private int sequence;
        // Accessed only on the chart dispatcher.
        private DispatcherTimer captureTimer;
        private CaptureRequest pendingCapture;
        private bool pendingEntry;
        private bool pendingExit;
        private DispatcherTimer rollingTimer;
        private readonly Queue<RollingFrame> rollingFrames = new Queue<RollingFrame>();
        private long signedQuantity;
        private bool preExitSavedForReduction;
        private sealed class RollingFrame
        {
            public DateTime CapturedUtc;
            public BitmapSource Image;
        }

        private sealed class CaptureRequest
        {
            public DateTime Time;
            public string Instrument;
            public string Label;
            public int Priority;
        }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "DATradeSnapshot";
                Description = "Save chart PNGs on order events and retain a rolling pre-exit snapshot.";
                IsOverlay = true;
                IsChartOnly = true;
                IsSuspendedWhileInactive = false;
                DisplayInDataBox = false;
                AccountName = "Sim101";
                InstrumentFilter = "";
                ChartLabel = "Chart";
                CaptureSubmitted = true;
                CaptureExecutions = true;
                CaptureFilledState = false;
                DelayMs = 0;
                PreExitCaptureIntervalMs = 250;
                CaptureMode = DATradeSnapshotCaptureMode.ScreenChart;
                OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "NinjaTrader 8", "TradeSnapshots");
            }
            else if (State == State.Realtime)
            {
                chart = ChartControl;
                if (chart == null) return;
                chartInstrument = Instrument.FullName;
                lock (Account.All)
                    monitoredAccount = Account.All.FirstOrDefault(a => a.Name == AccountName);
                if (monitoredAccount == null)
                {
                    Print(Name + ": account not found: " + AccountName);
                    return;
                }
                // Seed from the account position, including when attached mid-trade.
                lock (monitoredAccount.Positions)
                {
                    var position = monitoredAccount.Positions.FirstOrDefault(p =>
                        p.Instrument != null && string.Equals(p.Instrument.FullName,
                        EffectiveInstrument, StringComparison.OrdinalIgnoreCase));
                    signedQuantity = position == null ? 0 :
                        position.MarketPosition == MarketPosition.Long ? position.Quantity :
                        position.MarketPosition == MarketPosition.Short ? -position.Quantity : 0;
                }
                active = true;
                monitoredAccount.OrderUpdate += AccountOrderUpdate;
                monitoredAccount.ExecutionUpdate += AccountExecutionUpdate;
                chart.Dispatcher.InvokeAsync(new Action(() =>
                {
                    if (active) UpdateRollingTimer();
                }));
                Print(Name + ": listening to " + AccountName + " / " + EffectiveInstrument);
            }
            else if (State == State.Terminated)
            {
                active = false;
                if (monitoredAccount != null)
                {
                    monitoredAccount.OrderUpdate -= AccountOrderUpdate;
                    monitoredAccount.ExecutionUpdate -= AccountExecutionUpdate;
                }
                lock (gate) seen.Clear();
                var control = chart;
                if (control != null && !control.Dispatcher.HasShutdownStarted)
                {
                    if (control.Dispatcher.CheckAccess()) StopCaptureTimer();
                    else control.Dispatcher.InvokeAsync(new Action(StopCaptureTimer));
                }
            }
        }

        protected override void OnBarUpdate() { }

        private string EffectiveInstrument
        {
            get { return string.IsNullOrWhiteSpace(InstrumentFilter) ? chartInstrument : InstrumentFilter.Trim(); }
        }

        private bool Matches(Instrument instrument)
        {
            return active && instrument != null && string.Equals(instrument.FullName,
                EffectiveInstrument, StringComparison.OrdinalIgnoreCase);
        }

        private bool First(string key)
        {
            lock (gate) return seen.Add(key);
        }

        private void AccountOrderUpdate(object sender, OrderEventArgs e)
        {
            if (e.Order == null || !Matches(e.Order.Instrument)) return;
            string kind;
            if (CaptureSubmitted && e.OrderState == OrderState.Submitted) kind = "SUBMITTED";
            else if (CaptureFilledState && e.OrderState == OrderState.Filled) kind = "FILLED";
            else return;
            string id = e.Order.OrderId;
            if (!string.IsNullOrEmpty(id) && !First(kind + "|" + id)) return;
            QueueCapture(kind, e.Order.Instrument.FullName, e.Order.OrderAction.ToString(),
                e.Order.Name, e.Time);
        }

        private void AccountExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            var execution = e.Execution;
            if (execution == null || !Matches(execution.Instrument) || e.Quantity <= 0) return;
            string id = execution.ExecutionId;
            if (!string.IsNullOrEmpty(id) && !First("EXECUTION|" + id)) return;
            string action = execution.Order == null ? execution.MarketPosition.ToString() : execution.Order.OrderAction.ToString();
            var request = new CaptureRequest { Time = execution.Time,
                Instrument = execution.Instrument.FullName, Label = "PREEXIT", Priority = 2 };
            // Capture immutable event values before dispatching to the UI thread.
            long delta = action == "Buy" || action == "BuyToCover" ? e.Quantity :
                action == "Sell" || action == "SellShort" ? -e.Quantity : 0;
            string orderName = execution.Order == null ? execution.Name : execution.Order.Name;
            DateTime receivedUtc = DateTime.UtcNow;
            var control = chart;
            if (control != null && !control.Dispatcher.HasShutdownStarted)
                control.Dispatcher.InvokeAsync(new Action(() =>
                {
                    if (!active) return;
                    long before = signedQuantity;
                    long after = before + delta;
                    bool reducing = before != 0 && delta != 0 && Math.Sign(before) != Math.Sign(delta);
                    if (reducing && !preExitSavedForReduction)
                    {
                        SavePreExit(request, receivedUtc);
                        preExitSavedForReduction = true;
                    }
                    signedQuantity = after;
                    if (after == 0 || (before != 0 && Math.Sign(before) != Math.Sign(after)))
                        rollingFrames.Clear();
                    if (!reducing || after == 0 || Math.Sign(before) != Math.Sign(after))
                        preExitSavedForReduction = false;
                    UpdateRollingTimer();
                    if (CaptureExecutions)
                    {
                        string label = delta == 0 ? null : reducing
                            ? (after != 0 && Math.Sign(before) != Math.Sign(after) ? "ENTRY_EXIT" : "EXIT")
                            : "ENTRY";
                        QueueCapture("EXECUTION", request.Instrument, action, orderName, request.Time, label);
                    }
                }), DispatcherPriority.Normal);
        }

        private void QueueCapture(string kind, string tradedInstrument, string action, string orderName, DateTime eventTime, string labelOverride = null)
        {
            var control = chart;
            if (!active || control == null || control.Dispatcher.HasShutdownStarted) return;

            // Use actual fills to label the burst, not protective order submissions.
            bool isFill = kind == "EXECUTION" || kind == "FILLED";
            string label = kind;
            if (isFill)
            {
                // ATM entry orders can be named Entry even when the action is Sell.
                string name = orderName ?? "";
                if (name.Equals("Entry", StringComparison.OrdinalIgnoreCase)) label = "ENTRY";
                else if (name.StartsWith("Stop", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("Target", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("Exit", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("Close", StringComparison.OrdinalIgnoreCase)) label = "EXIT";
                else if (action == "SellShort") label = "ENTRY";
                else if (action == "BuyToCover") label = "EXIT";
                // Buy/Sell alone can open or close futures positions. Do not guess.
                else if (action == "Buy" || action == "Sell") label = action.ToUpperInvariant();
            }
            if (labelOverride != null) label = labelOverride;
            var request = new CaptureRequest
            {
                Time = eventTime,
                Instrument = tradedInstrument,
                Label = label,
                Priority = kind == "EXECUTION" ? 2 : kind == "FILLED" ? 1 : 0
            };

            control.Dispatcher.InvokeAsync(new Action(() =>
            {
                if (!active) return;
                if (DelayMs == 0)
                {
                    SaveRequest(control, request, request.Label);
                    return;
                }

                if (pendingCapture == null || request.Priority > pendingCapture.Priority ||
                    (request.Priority == pendingCapture.Priority && request.Time >= pendingCapture.Time))
                    pendingCapture = request;
                pendingEntry |= request.Label == "ENTRY" || request.Label == "ENTRY_EXIT";
                pendingExit |= request.Label == "EXIT" || request.Label == "ENTRY_EXIT";

                if (captureTimer == null)
                {
                    captureTimer = new DispatcherTimer(DispatcherPriority.Background, control.Dispatcher);
                    captureTimer.Tick += CaptureTimerTick;
                }
                // Trailing-edge debounce: every qualifying event restarts the quiet period.
                captureTimer.Stop();
                captureTimer.Interval = TimeSpan.FromMilliseconds(DelayMs);
                captureTimer.Start();
            }), DispatcherPriority.Background);
        }

        private void CaptureTimerTick(object sender, EventArgs e)
        {
            captureTimer.Stop();
            var request = pendingCapture;
            string label = pendingEntry && pendingExit ? "ENTRY_EXIT" : request == null ? "" : request.Label;
            pendingCapture = null;
            pendingEntry = pendingExit = false;
            preExitSavedForReduction = false;
            if (active && request != null && chart != null)
                SaveRequest(chart, request, label);
        }

        private void StopCaptureTimer()
        {
            if (rollingTimer != null)
            {
                rollingTimer.Stop();
                rollingTimer.Tick -= RollingTimerTick;
                rollingTimer = null;
            }
            rollingFrames.Clear();
            if (captureTimer != null)
            {
                captureTimer.Stop();
                captureTimer.Tick -= CaptureTimerTick;
                captureTimer = null;
            }
            pendingCapture = null;
            pendingEntry = pendingExit = false;
        }

        private void UpdateRollingTimer()
        {
            if (signedQuantity == 0 || PreExitCaptureIntervalMs == 0)
            {
                if (rollingTimer != null) rollingTimer.Stop();
                rollingFrames.Clear();
                return;
            }
            if (rollingTimer == null)
            {
                rollingTimer = new DispatcherTimer(DispatcherPriority.Background, chart.Dispatcher);
                rollingTimer.Tick += RollingTimerTick;
            }
            if (!rollingTimer.IsEnabled)
            {
                rollingTimer.Interval = TimeSpan.FromMilliseconds(PreExitCaptureIntervalMs);
                rollingTimer.Start();
            }
        }

        private void RollingTimerTick(object sender, EventArgs e)
        {
            if (!active || signedQuantity == 0 || chart == null) return;
            try
            {
                var image = GetCaptureBitmap(chart, false);
                if (image == null) { rollingFrames.Clear(); return; }
                // A frozen bitmap can safely be passed to a background encoder.
                if (!image.IsFrozen) image.Freeze();
                rollingFrames.Enqueue(new RollingFrame { CapturedUtc = DateTime.UtcNow, Image = image });
                while (rollingFrames.Count > 3) rollingFrames.Dequeue();
                // Fresh image allows a subsequent separate reduction to be recorded.
                if (pendingCapture == null) preExitSavedForReduction = false;
            }
            catch (Exception ex) { Print(Name + ": rolling capture failed: " + ex.Message); }
        }

        private void SavePreExit(CaptureRequest request, DateTime receivedUtc)
        {
            // Prefer a frame at least one interval old: the newest may already
            // show removed order lines before the execution callback arrives.
            var candidates = rollingFrames.Where(f => f.CapturedUtc < receivedUtc && (receivedUtc - f.CapturedUtc).TotalMilliseconds <= Math.Max(2000, PreExitCaptureIntervalMs * 4)).ToList();
            var frame = candidates.LastOrDefault(f => f.CapturedUtc <=
                receivedUtc.AddMilliseconds(-PreExitCaptureIntervalMs)) ?? candidates.LastOrDefault();
            if (frame == null)
            {
                if (PreExitCaptureIntervalMs > 0) Print(Name + ": no buffered pre-exit frame available");
                return;
            }
            SaveBitmap(frame.Image, BuildPath(request, "PREEXIT"));
            Print(Name + ": pre-exit frame age " + (receivedUtc - frame.CapturedUtc).TotalMilliseconds.ToString("F0") + " ms");
        }

        private void SaveRequest(ChartControl control, CaptureRequest request, string label)
        {
            Capture(control, BuildPath(request, label));
        }

        private string BuildPath(CaptureRequest request, string label)
        {
            int number = Interlocked.Increment(ref sequence);
            string folder = Path.Combine(OutputFolder, request.Time.ToString("yyyy-MM-dd"), Safe(AccountName));
            string chartLabel = string.IsNullOrWhiteSpace(ChartLabel) || ChartLabel == "Chart"
                ? "" : "_" + Safe(ChartLabel);
            // Keep a compact unique suffix for immediate captures and multiple indicator instances.
            string file = string.Format(CultureInfo.InvariantCulture,
                "{0:yyyyMMdd_HHmmss_fff}_{1}{2}_{3}_{4}_{5:D3}.png",
                request.Time, Safe(request.Instrument), chartLabel, label, instanceId.Substring(0, 6), number);
            return Path.Combine(folder, file);
        }

        private BitmapSource GetCaptureBitmap(ChartControl control, bool log)
        {
            if (!control.IsVisible) return null;
            var window = Window.GetWindow(control) as Chart;
            if (window == null || window.WindowState == WindowState.Minimized) return null;
            return CaptureMode == DATradeSnapshotCaptureMode.NativeChart
                ? window.GetScreenshot(ShareScreenshotType.Chart)
                : CaptureScreen(control, window, log);
        }

        private void Capture(ChartControl control, string path)
        {
            try
            {
                var bitmap = GetCaptureBitmap(control, true);
                if (bitmap == null) { Print(Name + ": screenshot unavailable: " + path); return; }
                if (!bitmap.IsFrozen) bitmap.Freeze();
                SaveBitmap(bitmap, path);
            }
            catch (Exception ex) { Print(Name + ": capture failed: " + ex.Message); }
        }

        private void SaveBitmap(BitmapSource bitmap, string path)
        {
            // Only selected images are encoded, and encoding/file I/O are off the UI thread.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                        encoder.Save(stream);
                    Print(Name + ": saved " + path);
                }
                catch (Exception ex) { Print(Name + ": save failed: " + ex.Message); }
            });
        }

        // Capture desktop pixels, not WPF device-independent units.
        // GDI interop avoids adding a System.Drawing assembly reference.
        private BitmapSource CaptureScreen(ChartControl control, Chart window, bool log)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            RECT bounds;
            if (CaptureMode == DATradeSnapshotCaptureMode.ScreenMonitor)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info))
                    throw new InvalidOperationException("Cannot determine monitor bounds.");
                bounds = info.rcMonitor;
            }
            else if (CaptureMode == DATradeSnapshotCaptureMode.ScreenWindow)
            {
                if (DwmGetWindowAttribute(hwnd, 9, out bounds, Marshal.SizeOf(typeof(RECT))) != 0)
                    throw new InvalidOperationException("Cannot determine window bounds.");
            }
            else
            {
                Point a = control.PointToScreen(new Point(0, 0));
                Point b = control.PointToScreen(new Point(control.ActualWidth, control.ActualHeight));
                bounds = new RECT { Left = (int)Math.Floor(a.X), Top = (int)Math.Floor(a.Y),
                    Right = (int)Math.Ceiling(b.X), Bottom = (int)Math.Ceiling(b.Y) };
            }
            int width = bounds.Right - bounds.Left;
            int height = bounds.Bottom - bounds.Top;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("Invalid capture bounds.");
            IntPtr screen = IntPtr.Zero, memory = IntPtr.Zero, bitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                screen = GetDC(IntPtr.Zero);
                if (screen == IntPtr.Zero) throw new InvalidOperationException("GetDC failed.");
                memory = CreateCompatibleDC(screen);
                if (memory == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleDC failed.");
                bitmap = CreateCompatibleBitmap(screen, width, height);
                if (bitmap == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleBitmap failed.");
                old = SelectObject(memory, bitmap);
                if (old == IntPtr.Zero || old == new IntPtr(-1)) throw new InvalidOperationException("SelectObject failed.");
                if (!BitBlt(memory, 0, 0, width, height, screen, bounds.Left, bounds.Top, 0x40CC0020))
                    throw new InvalidOperationException("BitBlt failed.");
                // Deselect before converting the HBITMAP into a WPF image.
                SelectObject(memory, old);
                old = IntPtr.Zero;
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero,
                    Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // Screen pixels are opaque; avoid undefined GDI alpha values.
                var opaque = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgr24, null, 0);
                opaque.Freeze();
                if (log) Print(Name + ": captured " + opaque.PixelWidth + " x " + opaque.PixelHeight + " (" + CaptureMode + ")");
                return opaque;
            }
            finally
            {
                if (old != IntPtr.Zero && old != new IntPtr(-1)) SelectObject(memory, old);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (memory != IntPtr.Zero) DeleteDC(memory);
                if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height,
            IntPtr src, int srcX, int srcY, uint operation);

        private static string Safe(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "NA";
            foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
            value = value.Replace(' ', '_');
            return value.Length > 40 ? value.Substring(0, 40) : value;
        }

        [NinjaScriptProperty, Display(Name = "Account name", GroupName = "Capture", Order = 0)]
        public string AccountName { get; set; }
        [NinjaScriptProperty, Display(Name = "Traded instrument override (full name)", GroupName = "Capture", Order = 1)]
        public string InstrumentFilter { get; set; }
        [NinjaScriptProperty, Display(Name = "Chart label", GroupName = "Capture", Order = 2)]
        public string ChartLabel { get; set; }
        [NinjaScriptProperty, Display(Name = "Capture submitted", GroupName = "Capture", Order = 3)]
        public bool CaptureSubmitted { get; set; }
        [NinjaScriptProperty, Display(Name = "Capture executions", GroupName = "Capture", Order = 4)]
        public bool CaptureExecutions { get; set; }
        [NinjaScriptProperty, Display(Name = "Capture filled state", GroupName = "Capture", Order = 5)]
        public bool CaptureFilledState { get; set; }
        [NinjaScriptProperty, Range(0, 5000), Display(Name = "Capture delay (ms)", GroupName = "Capture", Order = 6)]
        public int DelayMs { get; set; }
        [NinjaScriptProperty, Display(Name = "Output folder", GroupName = "Capture", Order = 7)]
        public string OutputFolder { get; set; }
        [NinjaScriptProperty, Display(Name = "Capture mode", GroupName = "Capture", Order = 8)]
        public DATradeSnapshotCaptureMode CaptureMode { get; set; }
        [NinjaScriptProperty, Range(0, 5000), Display(Name = "Pre-exit capture interval (ms)", GroupName = "Capture", Order = 9)]
        public int PreExitCaptureIntervalMs { get; set; }
    }
}
