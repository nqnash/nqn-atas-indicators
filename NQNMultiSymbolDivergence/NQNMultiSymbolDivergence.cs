// NQN Multi-Symbol Divergence (2026-12-12): NQ, ES, YM, GC, CL, RTY on one normalised line chart in its own
// panel. Every symbol starts at 0 at each reset and plots its own % change from there, so a gap between lines
// is a real divergence. Reset: hourly, 4-hour, NY open, daily (default, 18:00 NY), weekly, monthly.
// Shows the current period plus up to two faded previous ones; older periods are blank.
//
// Data: ATAS DataProvider.CandlesDataProvider.SubscribeCandles (1-minute candles per symbol). Symbol names must
// match ATAS's instrument names (e.g. NQ@CME_Ind, GC@NYMEX_Com). If a name doesn't load, a few common
// exchange suffixes are tried in turn; the status shows in the panel legend.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Linq;
using ATAS.Indicators;
using OFT.Attributes;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace NQN
{
    [DisplayName("NQN Multi-Symbol Divergence")]
    [System.ComponentModel.Category("NQN Tools")]
    public class NQNMultiSymbolDivergence : Indicator
    {
        public enum ResetPeriod
        {
            Hourly, [Display(Name = "4 hours")] FourHours, [Display(Name = "NY open (9:30)")] NyOpen,
            [Display(Name = "Daily (18:00 NY)")] Daily, Weekly, Monthly
        }

        private const int N = 6;
        private static readonly TimeZoneInfo Ny = FindNy();
        private static TimeZoneInfo FindNy() { try { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); } catch { return TimeZoneInfo.Utc; } }

        #region Settings

        private ResetPeriod _reset = ResetPeriod.Daily;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Reset every", GroupName = "Features", Order = 10, Description = "Every symbol goes back to 0 at each reset.")]
        public ResetPeriod Reset { get => _reset; set { _reset = value; Resubscribe(); } }

        private int _periods = 3;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Periods shown", GroupName = "Features", Order = 20, Description = "1 = current only; 3 = current + two faded previous.")][Range(1, 3)]
        public int PeriodsShown { get => _periods; set { _periods = Math.Max(1, Math.Min(3, value)); RecalculateValues(); } }

        private string[] _sym = { "NQ@CME_Ind", "ES@CME_Ind", "YM@CBOT_Ind", "GC@NYMEX_Com", "CL@NYMEX_Com", "RTY@CME_Ind" };
        private bool[] _on = { true, true, true, true, true, true };

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 1", GroupName = "Symbols", Order = 10)] public string Symbol1 { get => _sym[0]; set { _sym[0] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 1", GroupName = "Symbols", Order = 11)] public bool Show1 { get => _on[0]; set { _on[0] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 2", GroupName = "Symbols", Order = 20)] public string Symbol2 { get => _sym[1]; set { _sym[1] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 2", GroupName = "Symbols", Order = 21)] public bool Show2 { get => _on[1]; set { _on[1] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 3", GroupName = "Symbols", Order = 30)] public string Symbol3 { get => _sym[2]; set { _sym[2] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 3", GroupName = "Symbols", Order = 31)] public bool Show3 { get => _on[2]; set { _on[2] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 4", GroupName = "Symbols", Order = 40)] public string Symbol4 { get => _sym[3]; set { _sym[3] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 4", GroupName = "Symbols", Order = 41)] public bool Show4 { get => _on[3]; set { _on[3] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 5", GroupName = "Symbols", Order = 50)] public string Symbol5 { get => _sym[4]; set { _sym[4] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 5", GroupName = "Symbols", Order = 51)] public bool Show5 { get => _on[4]; set { _on[4] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Symbol 6", GroupName = "Symbols", Order = 60)] public string Symbol6 { get => _sym[5]; set { _sym[5] = value; Resubscribe(); } }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Show 6", GroupName = "Symbols", Order = 61)] public bool Show6 { get => _on[5]; set { _on[5] = value; Resubscribe(); } }

        private int _prevOpacity = 35;
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Previous periods opacity (%)", GroupName = "Lines", Order = 5)][Range(5, 100)]
        public int PrevOpacity { get => _prevOpacity; set { _prevOpacity = value; RecalculateValues(); } }

        private Color[] _col =
        {
            Color.FromArgb(255, 30, 150, 245),   // NQ  blue
            Color.FromArgb(255, 235, 70, 70),    // ES  red
            Color.FromArgb(255, 170, 120, 255),  // YM  purple
            Color.FromArgb(255, 245, 190, 40),   // GC  gold
            Color.FromArgb(255, 140, 140, 150),  // CL  grey
            Color.FromArgb(255, 60, 200, 110),   // RTY green
        };
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 1", GroupName = "Lines", Order = 10)] public Color Color1 { get => _col[0]; set { _col[0] = value; RecalculateValues(); } }
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 2", GroupName = "Lines", Order = 20)] public Color Color2 { get => _col[1]; set { _col[1] = value; RecalculateValues(); } }
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 3", GroupName = "Lines", Order = 30)] public Color Color3 { get => _col[2]; set { _col[2] = value; RecalculateValues(); } }
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 4", GroupName = "Lines", Order = 40)] public Color Color4 { get => _col[3]; set { _col[3] = value; RecalculateValues(); } }
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 5", GroupName = "Lines", Order = 50)] public Color Color5 { get => _col[4]; set { _col[4] = value; RecalculateValues(); } }
        [Tab(TabName = "Visualization", TabOrder = 1)][Display(Name = "Colour 6", GroupName = "Lines", Order = 60)] public Color Color6 { get => _col[5]; set { _col[5] = value; RecalculateValues(); } }

        #endregion

        private sealed class Sym
        {
            public string[] Names; public int Idx; public ICandleSeriesSubscription Sub; public DateTime Started; public string Status = "";
            public readonly Dictionary<DateTime, decimal> Ref = new Dictionary<DateTime, decimal>();
        }

        private readonly Sym[] _s = new Sym[N];
        private readonly ValueDataSeries[] _lines = new ValueDataSeries[N];
        private readonly ValueDataSeries _zero = new ValueDataSeries("Zero", "0%");
        private DateTime _lastPeriod = DateTime.MinValue;
        private bool _timerOn;

        public NQNMultiSymbolDivergence() : base(true)
        {
            Panel = IndicatorDataProvider.NewPanel;
            EnableCustomDrawing = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);
            DataSeries[0].IsHidden = true;
            _zero.Color = Color.FromArgb(120, 140, 140, 150);
            _zero.ShowZeroValue = true;
            _zero.ShowCurrentValue = false;
            DataSeries.Add(_zero);
            for (var i = 0; i < N; i++)
            {
                _lines[i] = new ValueDataSeries("Sym" + (i + 1), "Symbol " + (i + 1)) { VisualType = VisualMode.Line, Width = 2, ShowZeroValue = false, ShowCurrentValue = true };
                DataSeries.Add(_lines[i]);
            }
        }

        protected override void OnInitialize()
        {
            Resubscribe();
            if (!_timerOn) { SubscribeToTimer(TimeSpan.FromSeconds(2), OnTimer); _timerOn = true; }
        }

        protected override void OnDispose()
        {
            if (_timerOn) { try { UnsubscribeFromTimer(TimeSpan.FromSeconds(2), OnTimer); } catch { } _timerOn = false; }
        }

        // Candidate names: the setting first, then the same code on common Rithmic exchange suffixes.
        private static string[] Candidates(string name)
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(name)) list.Add(name.Trim());
            var code = (name ?? "").Split('@')[0].Trim();
            if (code.Length > 0)
                foreach (var ex in new[] { "CME_Ind", "CBOT_Ind", "NYMEX_Com", "COMEX_Com", "NYMEX", "CME", "CBOT" })
                    if (!list.Contains(code + "@" + ex)) list.Add(code + "@" + ex);
            if (code.Length > 0 && !list.Contains(code)) list.Add(code);
            return list.ToArray();
        }

        private int DaysToLoad => Reset switch
        {
            ResetPeriod.Hourly => 2, ResetPeriod.FourHours => 3, ResetPeriod.NyOpen => 5, ResetPeriod.Daily => 5,
            ResetPeriod.Weekly => 24, _ => 95
        };

        private CandleSeriesTimeFrame Tf => Reset == ResetPeriod.Monthly ? CandleSeriesTimeFrame.Minutes(15) : Reset == ResetPeriod.Weekly ? CandleSeriesTimeFrame.Minutes(5) : CandleSeriesTimeFrame.Minutes(1);

        private void Resubscribe()
        {
            if (DataProvider?.CandlesDataProvider == null) return;
            for (var i = 0; i < N; i++)
            {
                _s[i] = _on[i] ? new Sym { Names = Candidates(_sym[i]) } : null;
                if (_s[i] != null) Subscribe(_s[i]);
            }
            RecalculateValues();
        }

        private void Subscribe(Sym s)
        {
            try
            {
                var req = new CandleSeriesRequest { TimeFrame = Tf, Instrument = s.Names[s.Idx], DaysToLoad = DaysToLoad };
                s.Sub = DataProvider.CandlesDataProvider.SubscribeCandles(req);
                s.Started = DateTime.UtcNow;
                s.Status = "loading";
                s.Ref.Clear();
                if (s.Sub != null) s.Sub.Reloaded += _ => { s.Ref.Clear(); _needRecalc = true; };
            }
            catch (Exception ex) { s.Sub = null; s.Status = "error: " + ex.Message; }
        }

        private volatile bool _needRecalc;

        // Watches loading: a name that loads nothing within 20 s moves on to the next candidate.
        private void OnTimer()
        {
            var any = false;
            for (var i = 0; i < N; i++)
            {
                var s = _s[i];
                if (s == null) continue;
                if (s.Sub != null && s.Sub.IsLoaded && s.Status == "loading")
                {
                    var lastT = CurrentBar > 0 ? GetCandle(CurrentBar - 1).LastTime : DateTime.UtcNow;
                    if (s.Sub.GetCandleByTime(lastT) != null || s.Sub.GetCandleByTime(lastT.AddHours(-1)) != null) { s.Status = "ok"; any = true; continue; }
                }
                if (s.Status != "ok" && (DateTime.UtcNow - s.Started).TotalSeconds > 20)
                {
                    if (s.Idx + 1 < s.Names.Length) { s.Idx++; Subscribe(s); }
                    else s.Status = "no data";
                }
            }
            if (any || _needRecalc) { _needRecalc = false; RecalculateValues(); }
            var p = CurrentBar > 0 ? PeriodStart(GetCandle(CurrentBar - 1).Time) : DateTime.MinValue;
            if (p != _lastPeriod) { _lastPeriod = p; RecalculateValues(); }   // a new period: older ones fade / drop
        }

        // Start (UTC) of the reset period holding this UTC time.
        private DateTime PeriodStart(DateTime utc)
        {
            var ny = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Ny);
            DateTime start;
            switch (Reset)
            {
                case ResetPeriod.Hourly: start = new DateTime(ny.Year, ny.Month, ny.Day, ny.Hour, 0, 0); break;
                case ResetPeriod.FourHours:
                    // 4-hour blocks from the 18:00 NY session open: 18, 22, 02, 06, 10, 14.
                    var h = ((ny.Hour - 18) % 24 + 24) % 24;
                    start = ny.Date.AddHours(ny.Hour).AddHours(-(h % 4)); break;
                case ResetPeriod.NyOpen:
                    start = ny.Date.AddHours(9.5);
                    if (ny < start) start = start.AddDays(-1);
                    break;
                case ResetPeriod.Weekly:
                    var s0 = ny.Date.AddHours(18);
                    while (s0.DayOfWeek != DayOfWeek.Sunday || s0 > ny) s0 = s0.AddDays(-1);
                    start = s0; break;
                case ResetPeriod.Monthly:
                    // Trading month: the session that opens 18:00 NY on the evening before the 1st.
                    var td = ny.AddHours(6);
                    start = new DateTime(td.Year, td.Month, 1).AddHours(-6); break;
                default:
                    start = ny.Date.AddHours(18);
                    if (ny < start) start = start.AddDays(-1);
                    break;
            }
            try { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(start, DateTimeKind.Unspecified), Ny); }
            catch { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(start.AddHours(1), DateTimeKind.Unspecified), Ny); }
        }

        // How many periods back from the latest bar's period (0 = current).
        private int PeriodsBack(DateTime ps, DateTime lastPs)
        {
            var k = 0; var p = lastPs;
            while (p > ps && k < 4) { p = PeriodStart(p.AddSeconds(-1)); k++; }
            return k;
        }

        private static decimal? PriceAt(ICandleSeriesSubscription sub, DateTime utc, bool open)
        {
            var c = sub?.GetCandleByTime(utc);
            if (c == null) return null;
            if (open) return utc <= c.Time ? c.Open : c.Close;   // a reset inside a gap uses the last price before it
            return c.Close;
        }

        protected override void OnCalculate(int bar, decimal value)
        {
            _zero[bar] = 0m;
            var c = GetCandle(bar);
            var ps = PeriodStart(c.Time);
            var lastPs = PeriodStart(GetCandle(CurrentBar - 1).Time);
            var back = PeriodsBack(ps, lastPs);
            var newPeriod = bar > 0 && PeriodStart(GetCandle(bar - 1).Time) != ps;
            for (var i = 0; i < N; i++)
            {
                var line = _lines[i];
                if (newPeriod) line.SetPointOfEndLine(bar - 1);   // no line across a reset
                var s = _s[i];
                if (s == null || s.Sub == null || back >= PeriodsShown) { line[bar] = 0m; continue; }
                if (!s.Ref.TryGetValue(ps, out var rf))
                {
                    var r = PriceAt(s.Sub, ps, true) ?? PriceAt(s.Sub, c.Time, true);
                    if (r == null || r.Value <= 0) { line[bar] = 0m; continue; }
                    rf = r.Value;
                    s.Ref[ps] = rf;
                }
                var px = PriceAt(s.Sub, c.LastTime, false) ?? PriceAt(s.Sub, c.Time, false);
                if (px == null) { line[bar] = bar > 0 ? line[bar - 1] : 0m; continue; }
                var pct = (px.Value / rf - 1m) * 100m;
                line[bar] = pct == 0m ? 0.000001m : pct;   // a true 0 must still draw (zero values are hidden)
                line.Colors[bar] = back == 0 ? _col[i] : Color.FromArgb(255 * PrevOpacity / 100, _col[i]);
            }
        }

        // Legend: symbol name, colour and current % (or load status) top-left of the panel.
        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            var font = new RenderFont("Helvetica Neue", 9);
            var x = context.ClipBounds.Left + 6; var y = context.ClipBounds.Top + 4;
            for (var i = 0; i < N; i++)
            {
                var s = _s[i];
                if (s == null) continue;
                var name = s.Names[s.Idx].Split('@')[0];
                var last = CurrentBar > 0 ? _lines[i][CurrentBar - 1] : 0m;
                var txt = s.Status == "ok" ? $"{name} {last:+0.00;-0.00;0.00}%" : $"{name} {s.Status}";
                var sz = context.MeasureString(txt, font);
                context.FillRectangle(_col[i], new Rectangle(x, y + sz.Height / 2 - 2, 8, 4));
                context.DrawString(txt, font, s.Status == "ok" ? _col[i] : Color.FromArgb(255, 140, 140, 150), x + 11, y);
                x += sz.Width + 24;
            }
        }
    }
}
