using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;

namespace NinjaTrader.NinjaScript.Indicators
{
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

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "DATradeSnapshot";
                Description = "Save chart PNGs on order submission and execution.";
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
                active = true;
                monitoredAccount.OrderUpdate += AccountOrderUpdate;
                monitoredAccount.ExecutionUpdate += AccountExecutionUpdate;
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
                e.Order.Name, id, e.Time);
        }

        private void AccountExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            var execution = e.Execution;
            if (!CaptureExecutions || execution == null || !Matches(execution.Instrument) || e.Quantity <= 0) return;
            string id = execution.ExecutionId;
            if (!string.IsNullOrEmpty(id) && !First("EXECUTION|" + id)) return;
            string action = execution.Order == null ? execution.MarketPosition.ToString() : execution.Order.OrderAction.ToString();
            QueueCapture("EXECUTION", execution.Instrument.FullName, action,
                execution.Name + "_" + e.Quantity + "x" + e.Price.ToString("0.########", CultureInfo.InvariantCulture), id, execution.Time);
        }

        private void QueueCapture(string kind, string tradedInstrument, string action, string orderName, string id, DateTime eventTime)
        {
            var control = chart;
            if (!active || control == null || control.Dispatcher.HasShutdownStarted) return;
            int number = Interlocked.Increment(ref sequence);
            string folder = Path.Combine(OutputFolder, eventTime.ToString("yyyy-MM-dd"), Safe(AccountName));
            string file = string.Format(CultureInfo.InvariantCulture, "{0:yyyyMMdd_HHmmss_fff}_{1}_{2}_{3}_{4}_{5}_{6}_{7:D5}_{8}.png",
                eventTime, Safe(tradedInstrument), Safe(ChartLabel), kind, Safe(action), Safe(orderName), Safe(id), number, instanceId);
            string path = Path.Combine(folder, file);
            control.Dispatcher.InvokeAsync(new Action(() =>
            {
                if (!active) return;
                if (DelayMs == 0) Capture(control, path);
                else
                {
                    var timer = new DispatcherTimer(DispatcherPriority.Background, control.Dispatcher);
                    timer.Interval = TimeSpan.FromMilliseconds(DelayMs);
                    timer.Tick += (s, args) => { timer.Stop(); if (active) Capture(control, path); };
                    timer.Start();
                }
            }), DispatcherPriority.Background);
        }

        private void Capture(ChartControl control, string path)
        {
            try
            {
                if (!control.IsVisible)
                {
                    Print(Name + ": skipped hidden chart: " + path);
                    return;
                }
                var window = Window.GetWindow(control) as Chart;
                if (window == null || window.WindowState == WindowState.Minimized) return;
                // Use NinjaTrader's own screenshot routine (including rendered chart content).
                var bitmap = window.GetScreenshot(ShareScreenshotType.Chart);
                if (bitmap == null) { Print(Name + ": screenshot was null"); return; }
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                byte[] bytes;
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    bytes = stream.ToArray();
                }
                // File I/O off the UI thread; WPF bitmap never crosses threads.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllBytes(path, bytes);
                        Print(Name + ": saved " + path);
                    }
                    catch (Exception ex) { Print(Name + ": save failed: " + ex.Message); }
                });
            }
            catch (Exception ex) { Print(Name + ": capture failed: " + ex.Message); }
        }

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
    }
}
