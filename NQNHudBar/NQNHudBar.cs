// NQN HUD Bar — slim full-width bar (top or bottom) with account/risk, stats, market info and
// Flatten / Cancel / Breakeven buttons. Every item can be switched off.
//
// Data sources:
//  - Account: TradingManager.Portfolio (the Chart Trader account, on whichever connection it lives).
//    Limits come from the connector's ExtendedInfo when present (Rithmic RMS: LossLimit,
//    MinAccountBalance, AutoLiquidateThresholdCurrentValue; dxFeed prop: StopDrawdown*/ProfitTarget*/
//    DailyNetPl), read by reflection so no connector DLL is referenced. Anything missing comes from the
//    per-account profile entered in the pop-up (click the account name).
//  - Stats: TradingStatisticsProvider.RawStatistics.HistoryMyTrades for the active account, lots merged
//    into positions when they overlap in time.
//  - News: ForexFactory weekly JSON (nfs.faireconomy.media), high impact only, cached on disk.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using ATAS.DataFeedsCore;
using ATAS.DataFeedsCore.Statistics;
using ATAS.Indicators;
using OFT.Attributes;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;
using AvKey = Avalonia.Input.Key;

namespace JakeIndicators
{
    [DisplayName("NQN HUD Bar")]
    [System.ComponentModel.Category("NQN Tools")]
    public partial class NQNHudBar : Indicator
    {
        public enum BarPosition { Bottom, Top }
        public enum NewsImpact { [Display(Name = "High only (red)")] High, [Display(Name = "High + medium (red, orange)")] HighMedium, [Display(Name = "All (red, orange, yellow)")] All }
        public enum MarkerShape { Square, Circle, Diamond, [Display(Name = "Triangle up")] TriangleUp, [Display(Name = "Triangle down")] TriangleDown, [Display(Name = "Tick (vertical bar)")] Tick }
        public enum SessionMode { [Display(Name = "Separate")] Separate, [Display(Name = "Alternate in one chip")] Alternate }
        public enum ClockMode { Off, [Display(Name = "New York")] NewYork, Melbourne, [Display(Name = "NY + Melbourne")] Both, [Display(Name = "Melbourne (NY on hover)")] Alternate }
        public enum HudFont
        {
            [Display(Name = "Mac system (SF Pro)")] MacSystem,
            [Display(Name = "Helvetica Neue")] HelveticaNeue,
            [Display(Name = "Avenir Next")] AvenirNext,
            [Display(Name = "Menlo (monospaced)")] Menlo,
            [Display(Name = "Monaco (monospaced)")] Monaco,
            [Display(Name = "Arial (old)")] Arial
        }
        // Family names SkiaSharp resolves on macOS (checked 2026-12-06; "SF Pro" / "SF Mono" by name fall back to Helvetica).
        private string FontFamily => FontName switch
        {
            HudFont.MacSystem => ".AppleSystemUIFont",
            HudFont.HelveticaNeue => "Helvetica Neue",
            HudFont.AvenirNext => "Avenir Next",
            HudFont.Menlo => "Menlo",
            HudFont.Monaco => "Monaco",
            _ => "Arial"
        };
        public enum ClickMode { [Display(Name = "Single click")] Single, [Display(Name = "Double click")] Double }

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        #region Settings - Data / Features

        private const string F = "Features";

        [Browsable(false)][Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Chip order (old text box)", GroupName = "Bar chips", Order = 1, Description = "Left to right, comma separated: Account, Balance, Lock, DLL/DPT, W/L, Cooldown, Discipline, ADR, Clock, Sessions, Ticker. The ticker takes all the spare room. Chips that don't fit are dropped from the right, so put the important ones first. Missing names are added at the end.")]
        public string ChipOrder { get; set; } = DefaultChipOrder;
        private const string DefaultChipOrder = "Account, Balance, Lock, DLL/DPT, W/L, Cooldown, Discipline, ADR, Clock, Sessions, Ticker";
        private const string OldDefaultChipOrder = "Account, Balance, Lock, DLL/DPT, W/L, Cooldown, Discipline, ADR, Ticker, Clock, Sessions";
        private static readonly string[] ChipNames = { "Account", "Balance", "Lock", "DLL/DPT", "W/L", "Cooldown", "Discipline", "ADR", "Ticker", "Clock", "Sessions" };
        private static string ChipKey(string n)
        {
            var k = new string((n ?? "").ToLowerInvariant().Where(char.IsLetter).ToArray());
            switch (k)
            {
                case "account": case "acct": case "name": return "Account";
                case "balance": case "bal": case "pnl": case "daypnl": case "balancepnl": return "Balance";
                case "lock": case "profitlock": return "Lock";
                case "dlldpt": case "dll": case "dpt": case "risk": case "riskbar": return "DLL/DPT";
                case "wl": case "stats": case "wins": case "winslosses": case "streak": return "W/L";
                case "cooldown": case "cool": return "Cooldown";
                case "discipline": case "disc": return "Discipline";
                case "adr": return "ADR";
                case "ticker": case "alerts": case "alertsticker": case "feed": case "notes": return "Ticker";
                case "clock": case "time": return "Clock";
                case "sessions": case "session": case "ny": case "ldn": case "london": case "nyldn": case "countdown": case "countdowns": return "Sessions";
                case "news": return "Ticker";   // old News chip is now in the ticker
                default: return null;
            }
        }
        private static List<string> ChipKeys(string order)
        {
            var list = new List<string>();
            foreach (var part in (order ?? "").Split(',', ';', '|', '>'))
            {
                var k = ChipKey(part);
                if (k != null && !list.Contains(k)) list.Add(k);
            }
            foreach (var n in ChipNames) if (!list.Contains(n)) list.Add(n);
            return list;
        }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Balance in the DLL / DPT chip", GroupName = "Bar chips", Order = 2, Description = "One chip shows DLL / DPT; hover it to see balance + today's P&L instead.")]
        public bool BalanceInDllChip { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Account name", GroupName = "Bar chips", Order = 10)]
        public bool ShowAccount { get; set; } = false;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Balance", GroupName = "Bar chips", Order = 11)]
        public bool ShowBalance { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Day P&L", GroupName = "Bar chips", Order = 12)]
        public bool ShowDayPnl { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "DLL / DPT", GroupName = "Bar chips", Order = 14)]
        public bool ShowRiskBar { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Consistency (hover on P&L)", GroupName = "Bar chips", Order = 13)]
        public bool ShowConsistency { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Wins / losses", GroupName = "Bar chips", Order = 15)]
        public bool ShowStats { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Streak", GroupName = "Bar chips", Order = 16)]
        public bool ShowStreak { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Cooldown timer", GroupName = "Bar chips", Order = 17)]
        public bool ShowCooldown { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Discipline score", GroupName = "Bar chips", Order = 18)]
        public bool ShowDiscipline { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Data delay (right side)", GroupName = "Bar chips", Order = 21)]
        public bool ShowDelay { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "ADR", GroupName = "Bar chips", Order = 19)]
        public bool ShowAdr { get; set; } = false;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "NY countdown", GroupName = "Clock & sessions", Order = 20)]
        public bool ShowNy { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "London countdown", GroupName = "Clock & sessions", Order = 30)]
        public bool ShowLondon { get; set; } = true;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "NY + London", GroupName = "Clock & sessions", Order = 40, Description = "Alternate = one chip that swaps between them.")]
        public SessionMode SessionCountdowns { get; set; } = SessionMode.Alternate;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Clock", GroupName = "Clock & sessions", Order = 10)]
        public ClockMode Clock { get; set; } = ClockMode.Alternate;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Swap every (sec)", GroupName = "Clock & sessions", Order = 50, Description = "For the alternating clock and the NY / London chip.")][Range(1, 3600)]
        public int ClockSwapSeconds { get; set; } = 5;
        [Browsable(false)][Tab(TabName = "Data", TabOrder = 0)][Display(Name = "News chip (old - now in the alerts ticker)", GroupName = F, Order = 23)]
        public bool ShowNews { get; set; } = false;
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Buttons (Trail / BE / Cancel / Flatten)", GroupName = "Bar chips", Order = 22)]
        public bool ShowButtons { get; set; } = true;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Cooldown after a loss (min)", GroupName = "Discipline", Order = 10, Description = "Shown as a timer; a re-entry inside it costs 10 points. Nothing is locked.")][Range(0, 240)]
        public int CooldownMinutes { get; set; } = 5;

        [Browsable(false)] // v1 discipline rule, replaced by the 5-min cooldown rule in v2; kept so templates load
        [Tab(TabName = "Data", TabOrder = 0)]
        [Display(Name = "Discipline: re-entry after loss counts as revenge within (s)", GroupName = "Stats", Order = 20)]
        [Range(0, 3600)] public int ReentrySeconds { get; set; } = 120;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Planned trades per day", GroupName = "Discipline", Order = 20, Description = "Each trade over this costs 5 points; each one not taken earns 2 (max +10).")][Range(1, 100)]
        public int MaxTradesPerDay { get; set; } = 10;

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Delay: amber above (ms)", GroupName = "Market", Order = 10)][Range(1, 60000)]
        public int DelayAmberMs { get; set; } = 250;

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Delay: red above (ms)", GroupName = "Market", Order = 20)][Range(1, 60000)]
        public int DelayRedMs { get; set; } = 1000;

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "ADR lookback (days)", GroupName = "Market", Order = 30, Description = "Uses the days loaded on this chart.")][Range(1, 100)]
        public int AdrDays { get; set; } = 14;

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Currencies", GroupName = "News", Order = 10, Description = "Comma separated, e.g. USD or USD,EUR.")]
        public string NewsCurrencies { get; set; } = "USD";

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Impact", GroupName = "News", Order = 20, Description = "Which ForexFactory folders to show.")]
        public NewsImpact NewsLevel { get; set; } = NewsImpact.HighMedium;

        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "Button click", GroupName = "Buttons", Order = 10, Description = "No confirm dialog. Double click = press twice within 0.4 s.")]
        public ClickMode ButtonClick { get; set; } = ClickMode.Double;

        #endregion

        #region Settings - Visualization / Alerts

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Position", GroupName = "Bar", Order = 10)] public BarPosition Position { get; set; } = BarPosition.Bottom;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Height (px)", GroupName = "Bar", Order = 20)][Range(14, 60)] public int BarHeight { get; set; } = 60;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Font", GroupName = "Bar", Order = 30)] public HudFont FontName { get; set; } = HudFont.MacSystem;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Font size", GroupName = "Bar", Order = 31)][Range(6, 20)] public int FontSize { get; set; } = 9;
        [Tab(TabName = "Visualization", TabOrder = 3)][Browsable(false)][Display(Name = "Risk bar width (px)", GroupName = "Bar", Order = 40)][Range(60, 800)] public int RiskBarWidth { get; set; } = 220;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Background", GroupName = "Colours", Order = 10)]
        public Color BackColor { get; set; } = Color.FromArgb(255, 14, 15, 19);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Text", GroupName = "Colours", Order = 20)]
        public Color TextColor { get; set; } = Color.FromArgb(255, 215, 218, 225);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Labels (dim)", GroupName = "Colours", Order = 30)]
        public Color DimColor { get; set; } = Color.FromArgb(255, 125, 130, 140);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Session open / buttons", GroupName = "Colours", Order = 70)]
        public Color GoodColor { get; set; } = Color.FromArgb(255, 60, 200, 110);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Warning", GroupName = "Colours", Order = 60)]
        public Color WarnColor { get; set; } = Color.FromArgb(255, 245, 175, 40);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Negative (- P&L, losses, sells)", GroupName = "Colours", Order = 50)]
        public Color BadColor { get; set; } = Color.FromArgb(255, 235, 70, 70);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Positive (+ P&L, wins, buys)", GroupName = "Colours", Order = 40)]
        public Color ProfitColor { get; set; } = Color.FromArgb(255, 30, 150, 245);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Show progress line", GroupName = "Progress line", Order = 10, Description = "Thin line along the bar edge: blue = progress from account size to profit target, red = loss toward max drawdown.")] public bool ShowProgressLine { get; set; } = true;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Thickness (px)", GroupName = "Progress line", Order = 20)][Range(1, 10)] public int ProgressThickness { get; set; } = 3;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Right end ($ above account size)", GroupName = "Progress line", Order = 25, Description = "Right end of the line = account size + this. Left end = liquidation level.")][Range(500, 1000000)] public int ProgressRightGain { get; set; } = 3000;
        [Tab(TabName = "Visualization", TabOrder = 3)][Browsable(false)][Display(Name = "Profit colour", GroupName = "Progress line", Order = 30)] public Color ProgressUpColor { get; set; } = Color.FromArgb(255, 40, 140, 255);
        [Tab(TabName = "Visualization", TabOrder = 3)][Browsable(false)][Display(Name = "Loss colour", GroupName = "Progress line", Order = 40)] public Color ProgressDownColor { get; set; } = Color.FromArgb(255, 235, 70, 70);
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "NY time colour (on hover)", GroupName = "Clock & sessions", Order = 15)]
        public Color NyClockColor { get; set; } = Color.FromArgb(255, 245, 175, 40);
        public enum StartMark { [Display(Name = "Right edge of the clock chip")] ClockRightEdge, [Display(Name = "Between DLL and DPT")] DllDptGap }
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Today's start mark (% from left)", GroupName = "Progress line", Order = 26, Description = "Where break-even (today's starting balance) sits on the line, as % of the bar width from the left. 0 = between the DLL and DPT values.")][Range(0, 95)]
        public decimal StartMarkPct { get; set; } = 16.8m;
        [Browsable(false)][Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Today's start mark at", GroupName = "Progress line", Order = 26, Description = "Where the break-even (today's starting balance) sits on the line. Left of it = room to the liquidation level, right = room to the pass level.")]
        public StartMark StartMarkAt { get; set; } = StartMark.ClockRightEdge;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Marker size (px)", GroupName = "Progress line", Order = 45, Description = "Size of every marker on the line: DLL, DPT, pass, max loss, high / low water. 0 = auto (line thickness + 4).")][Range(0, 40)] public int MarkerSize { get; set; } = 0;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "DLL marker shape", GroupName = "Progress line", Order = 50)] public MarkerShape DllShape { get; set; } = MarkerShape.Square;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "DPT marker shape", GroupName = "Progress line", Order = 55)] public MarkerShape DptShape { get; set; } = MarkerShape.Square;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Show pass / max loss ticks", GroupName = "Progress line", Order = 56, Description = "Pass tick at the right end (account size + right-end $), max loss tick at the left end (liquidation level).")] public bool ShowEndTicks { get; set; } = true;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Pass marker shape", GroupName = "Progress line", Order = 57)] public MarkerShape PassShape { get; set; } = MarkerShape.Tick;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Max loss marker shape", GroupName = "Progress line", Order = 58)] public MarkerShape MaxLossShape { get; set; } = MarkerShape.Tick;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Show high water mark", GroupName = "Progress line", Order = 60, Description = "Best day P&L reached today (closed + open), above break-even.")] public bool ShowHighWater { get; set; } = true;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "High water shape", GroupName = "Progress line", Order = 61)] public MarkerShape HighWaterShape { get; set; } = MarkerShape.Diamond;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "High water colour", GroupName = "Progress line", Order = 62)] public Color HighWaterColor { get; set; } = Color.FromArgb(255, 150, 215, 255);
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Show low water mark", GroupName = "Progress line", Order = 70, Description = "Worst day P&L reached today (closed + open), below break-even.")] public bool ShowLowWater { get; set; } = true;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Low water shape", GroupName = "Progress line", Order = 71)] public MarkerShape LowWaterShape { get; set; } = MarkerShape.Diamond;
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Low water colour", GroupName = "Progress line", Order = 72)] public Color LowWaterColor { get; set; } = Color.FromArgb(255, 255, 150, 140);

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Warn when day loss reaches (% of DLL)", GroupName = "Daily loss & target", Order = 10, Description = "The DLL value flashes on the bar (and the ticker warns) once today's loss reaches this % of the daily loss limit. 0 = never.")]
        [Range(0, 100)] public int FlashAtPct { get; set; } = 80;

        #endregion

        #region Account profiles (saved per account, with a per-firm template)

        public sealed class Profile
        {
            public decimal AccountSize { get; set; }
            public decimal MaxDrawdown { get; set; }
            public decimal DailyLoss { get; set; }
            public decimal ProfitTarget { get; set; }
            public decimal ConsistencyPct { get; set; }
            public decimal DailyTarget { get; set; }
        }

        private sealed class ProfileStore
        {
            public Dictionary<string, Profile> Accounts { get; set; } = new Dictionary<string, Profile>();
            public Dictionary<string, Profile> Firms { get; set; } = new Dictionary<string, Profile>();
        }

        private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "ATAS", "NQN");
        private static readonly string StorePath = Path.Combine(Dir, "HudAccounts.json");
        private static readonly string NewsCache = Path.Combine(Dir, "ff_calendar_thisweek.json");
        private ProfileStore _store;

        private void LoadStore()
        {
            try { _store = File.Exists(StorePath) ? JsonSerializer.Deserialize<ProfileStore>(File.ReadAllText(StorePath)) : null; }
            catch { _store = null; }
            _store ??= new ProfileStore();
        }

        private void SaveStore()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(StorePath, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* disk issue: keep in memory */ }
        }

        // Firm / account type from the account ID (prefixes seen in the user's ATAS history).
        private static (string key, string label) DetectFirm(string id)
        {
            var u = (id ?? "").ToUpperInvariant();
            if (u.StartsWith("TPPRO")) return ("TPT_PRO", "TPT PRO");
            if (u.StartsWith("TPT")) return ("TPT_EVAL", "TPT eval");
            if (u.StartsWith("FRTSLX")) return ("TRADEIFY_FUNDED", "Tradeify funded");
            if (u.StartsWith("RTSL")) return ("TRADEIFY_EVAL", "Tradeify eval");
            if (u.StartsWith("MFFUSF")) return ("MFFU_FUNDED", "MFFU funded");
            if (u.StartsWith("MFFU")) return ("MFFU_EVAL", "MFFU eval");
            if (u.StartsWith("LF")) return ("LUCID_FUNDED", "Lucid funded");
            if (u.StartsWith("LT") || u.StartsWith("LD")) return ("LUCID_EVAL", "Lucid eval");
            if (u.Contains("APEX") || u.StartsWith("PA-")) return ("APEX", "Apex");
            if (u.EndsWith("-PRO")) return ("PRO", "funded (-PRO)");
            if (u.Contains("DEMO") || u.Contains("SIM") || u.Contains("REPLAY")) return ("SIM", "sim");
            return ("OTHER", "");
        }

        private Profile ProfileFor(string acct, out bool fromFirm)
        {
            fromFirm = false;
            if (_store == null || string.IsNullOrEmpty(acct)) return new Profile();
            if (_store.Accounts.TryGetValue(acct, out var p)) return p;
            var firm = DetectFirm(acct).key;
            if (firm != "OTHER" && _store.Firms.TryGetValue(firm, out var fp)) { fromFirm = true; return fp; }
            return new Profile();
        }

        #endregion

        #region State

        private readonly object _sync = new object();
        private Timer _timer;
        private ITradingStatistics _statistics;
        private volatile bool _statsDirty = true;
        private DateTime _lastStats = DateTime.MinValue, _lastAdr = DateTime.MinValue, _lastNews = DateTime.MinValue;
        private string _dumpedFor;

        // Snapshot read by OnRender (replaced whole on each refresh).
        private sealed class Snap
        {
            public string Account = "", FirmLabel = "";
            public bool HasAccount;
            public decimal Balance, Equity, DayPnl;
            public decimal? Floor, DailyLoss, Target, Consistency, AccountSize;
            public decimal?[] Auto = new decimal?[6];   // values read from the broker, same order as the pop-up fields
            public string LimitSrc = "";        // "auto", "manual", "firm"
            public int Wins, Losses, Streak;    // streak > 0 wins, < 0 losses
            public DateTime? CooldownUntil;
            public int Discipline = 100, DiscClean, DiscTrades;
            public List<string> DisciplineNotes = new List<string>();
            public decimal BestDay, TotalProfit;
            public decimal? AdrPts, TodayRange;
            // 2026-12-03 additions
            public decimal DayClosed, OpenPnl;            // closed today (best source) and open P&L
            public decimal? DayTarget;                    // daily profit target $ (gain)
            public List<PosOut> Today = new List<PosOut>();
            public List<DiscEvent> DiscEvents = new List<DiscEvent>();
            public List<(DateTime day, decimal pnl)> PastDays = new List<(DateTime, decimal)>();
            public string Debug = "";
            public string Connector = "";
            public decimal HighWater, LowWater;          // best / worst day P&L reached today
        }

        private Snap _snap = new Snap();

        // Day high / low water marks (day P&L, closed + open). Seeded from today's closed-trade path so a reload
        // keeps them; peaks reached only in open P&L before a reload are lost.
        private string _wmKey;
        private decimal _hwm, _lwm;
        private void UpdateWaterMarks(Snap s)
        {
            var key = s.Account + "|" + TradingDay(DateTime.UtcNow).ToString("yyyy-MM-dd");
            if (key != _wmKey) { _wmKey = key; _hwm = 0; _lwm = 0; }
            // Closed-trade path every time (trade history can load after the first update).
            decimal run = 0;
            foreach (var t in s.Today.OrderBy(t => t.Exit)) { run += t.Pnl; _hwm = Math.Max(_hwm, run); _lwm = Math.Min(_lwm, run); }
            _hwm = Math.Max(_hwm, Math.Max(s.DayPnl, s.DayClosed));
            _lwm = Math.Min(_lwm, Math.Min(s.DayPnl, s.DayClosed));
            s.HighWater = _hwm; s.LowWater = _lwm;
        }
        private double _delayMs = double.NaN;
        private sealed class NewsEvent { public string Title, Country, Impact; public DateTime Utc; }
        private List<NewsEvent> _news;
        private bool _newsFailed;
        private NewsImpact? _newsLevelUsed;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly TimeZoneInfo NyTz = FindTz("America/New_York");
        private static readonly TimeZoneInfo LonTz = FindTz("Europe/London");
        private static readonly TimeZoneInfo MelTz = FindTz("Australia/Melbourne");

        private static TimeZoneInfo FindTz(string id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { return TimeZoneInfo.Utc; }
        }

        #endregion

        public NQNHudBar() : base(true)
        {
            DenyToChangePanel = true;
            DataSeries[0].IsHidden = true;
            EnableCustomDrawing = true;
            DrawAbovePrice = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);
        }

        #region Lifecycle

        protected override void OnInitialize()
        {
            LoadStore();
            _initAt = DateTime.UtcNow;
            try { GetType().GetProperty("AlertsEnabled")?.SetValue(this, true); } catch { } // same trick as NQN MAE MFE: lets history load
            try
            {
                TradingStatisticsProvider.RawStatisticsSourceChanged -= OnStatSource;
                TradingStatisticsProvider.StatisticsRebuilt -= OnStatRebuilt;
                TradingStatisticsProvider.RawStatisticsSourceChanged += OnStatSource;
                TradingStatisticsProvider.StatisticsRebuilt += OnStatRebuilt;
                AttachStats();
            }
            catch { /* statistics not available */ }
            _timer?.Dispose();
            _timer = new Timer(_ => TimerTick(), null, 1000, 500);
        }

        protected override void OnDispose()
        {
            _timer?.Dispose();
            _timer = null;
            try
            {
                TradingStatisticsProvider.RawStatisticsSourceChanged -= OnStatSource;
                TradingStatisticsProvider.StatisticsRebuilt -= OnStatRebuilt;
                if (_statistics != null) _statistics.HistoryMyTrades.Added -= OnHistAdded;
            }
            catch { }
        }

        private void OnStatSource(ITradingStatistics s) => AttachStats();
        private void OnStatRebuilt() => _statsDirty = true;
        private void OnHistAdded(HistoryMyTrade t) => _statsDirty = true;

        private void AttachStats()
        {
            var s = TradingStatisticsProvider.RawStatistics;
            if (ReferenceEquals(s, _statistics)) return;
            if (_statistics != null) _statistics.HistoryMyTrades.Added -= OnHistAdded;
            _statistics = s;
            if (_statistics != null) _statistics.HistoryMyTrades.Added += OnHistAdded;
            _statsDirty = true;
        }

        protected override void OnCalculate(int bar, decimal value) { }

        protected override void OnPositionChanged(ATAS.DataFeedsCore.Position position) => _statsDirty = true;
        protected override void OnPortfolioSelected(Portfolio portfolio) => _statsDirty = true;

        // Data delay: exchange timestamp (UTC) of each trade vs the system clock, lightly smoothed.
        protected override void OnNewTrade(MarketDataArg trade)
        {
            var ms = (DateTime.UtcNow - DateTime.SpecifyKind(trade.Time, DateTimeKind.Utc)).TotalMilliseconds;
            TrailOnTrade(trade);
            if (Math.Abs(ms) > 120000) return; // history / replay
            _delayMs = double.IsNaN(_delayMs) ? ms : _delayMs + 0.15 * (ms - _delayMs);
        }

        private int _tickCount;

        private void TimerTick()
        {
            // Each step on its own: one failing (e.g. no account while the broker is disconnected) must not stop
            // the others (ADR, news, ticker) from updating.
            var now = DateTime.UtcNow;
            void Step(Action a) { try { a(); } catch { } }
            Step(() =>
            {
                if (_statsDirty || now - _lastStats > TimeSpan.FromSeconds(5))
                {
                    _statsDirty = false;
                    _lastStats = now;
                    RefreshAccountAndStats(now);
                }
                else if (++_tickCount % 2 == 0) RefreshAccountAndStats(now, statsToo: false);
            });
            Step(() => ProfitLockTick(now));
            Step(() => DisciplineLiveTick(now));
            Step(() => { Snap fs; lock (_sync) fs = _snap; FeedTick(now, fs); });
            Step(() => TrailTick(now));
            Step(() => AutoFlattenTick(now));
            Step(() => ScaleFixTick(now));
            Step(() => WriteHudLive(now));
            Step(() =>
            {
                if ((ShowAdr || (ShowFeed && FeedAdr)) && (now - _lastAdr > TimeSpan.FromSeconds(30) || !_snap.AdrPts.HasValue && now - _lastAdr > TimeSpan.FromSeconds(3)))
                { _lastAdr = now; RefreshAdr(now); }
            });
            Step(() =>
            {
                if ((ShowNews || (ShowFeed && (FeedNews || FeedNextNews))) && (now - _lastNews > TimeSpan.FromMinutes(_newsFailed ? 10 : 30) || _newsLevelUsed != NewsLevel))
                { _lastNews = now; _newsLevelUsed = NewsLevel; RefreshNews(now); }
            });
            try { RedrawChart(); } catch { }
        }

        #endregion

        #region Account / risk

        private static decimal? Num(object o, string prop)
        {
            if (o == null) return null;
            try
            {
                var v = o.GetType().GetProperty(prop)?.GetValue(o);
                if (v == null) return null;
                var d = Convert.ToDecimal(v, Inv);
                return d == 0 ? (decimal?)null : d;
            }
            catch { return null; }
        }

        // Writes every account/limit field the connector gives, so the mapping can be checked.
        private void DumpAccountInfo(Portfolio pf)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "ATAS_Exports");
                Directory.CreateDirectory(dir);
                var lines = new List<string> { $"# {DateTime.Now:yyyy-MM-dd HH:mm:ss}  account {pf.AccountID}" };
                void Dump(object o, string head)
                {
                    if (o == null) { lines.Add($"## {head}: none"); return; }
                    lines.Add($"## {head}: {o.GetType().FullName}");
                    foreach (var p in o.GetType().GetProperties())
                    {
                        if (p.GetIndexParameters().Length > 0) continue;
                        var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                        if (!(t.IsPrimitive || t == typeof(decimal) || t == typeof(string) || t == typeof(DateTime) || t.IsEnum)) continue;
                        object v; try { v = p.GetValue(o); } catch { continue; }
                        lines.Add($"{p.Name} = {Convert.ToString(v, Inv)}");
                    }
                }
                Dump(pf, "Portfolio");
                Dump(pf.ExtendedInfo, "ExtendedInfo");
                File.WriteAllLines(Path.Combine(dir, "HUD_account_info.txt"), lines);
            }
            catch { }
        }

        private void RefreshAccountAndStats(DateTime now, bool statsToo = true)
        {
            var s = new Snap();
            var pf = TradingManager?.Portfolio;
            var old = _snap;
            if (pf == null) { lock (_sync) _snap = s; return; }

            s.HasAccount = true;
            s.Account = pf.AccountID ?? "";
            s.FirmLabel = DetectFirm(s.Account).label;
            if (_dumpedFor != s.Account) { _dumpedFor = s.Account; DumpAccountInfo(pf); }

            // Trades first: today's closed P&L from the trade list is the fallback when the connector
            // doesn't fill ClosedPnL (TPT on Rithmic sends ClosedPnL = 0 and Commission = 0).
            if (statsToo || old.Account != s.Account) ComputeStats(s, now);
            else
            {
                s.Wins = old.Wins; s.Losses = old.Losses; s.Streak = old.Streak; s.CooldownUntil = old.CooldownUntil;
                s.Discipline = old.Discipline; s.DiscClean = old.DiscClean; s.DiscTrades = old.DiscTrades; s.DisciplineNotes = old.DisciplineNotes; s.BestDay = old.BestDay; s.TotalProfit = old.TotalProfit;
                s.Today = old.Today; s.DiscEvents = old.DiscEvents; s.PastDays = old.PastDays;
            }
            var tradesClosed = s.Today.Sum(t => t.Pnl);

            var ext = pf.ExtendedInfo;
            var en = ext?.GetType().Name ?? "";
            s.Connector = en.Contains("Rithmic") ? "Rithmic" : en.Contains("DxFeed") ? "dxFeed" : en == "" ? "none" : en;
            var dbg = new List<string> { s.Connector + (s.FirmLabel != "" ? " " + s.FirmLabel : "") };

            // pf.Balance already includes today's closed trades and commissions (matches Chart Trader).
            s.Balance = pf.Balance;
            s.OpenPnl = pf.OpenPnL;
            string closedSrc;
            if (pf.ClosedPnL != 0 || pf.Commission != 0) { s.DayClosed = pf.ClosedPnL - pf.Commission; closedSrc = "pf.ClosedPnL-Comm"; }
            else { s.DayClosed = tradesClosed; closedSrc = s.Today.Count > 0 ? "trades (gross, no comm)" : "no trades"; }
            dbg.Add($"Bal {s.Balance:0} (pf.Balance)");

            decimal? autoFloor = null, autoDaily = null, autoTarget = null;
            string floorSrc = "", dllSrc = "", tgtSrc = "";
            if (s.Connector == "Rithmic")
            {
                var cash = Num(ext, "CashOnHand");
                if (s.Balance == 0 && cash.HasValue) s.Balance = cash.Value;
                // Trailing drawdown stops at the starting balance, so this is the account size (TPT, Apex).
                s.AccountSize = Num(ext, "AutoLiquidateMaxMinAccountBalance");
                var cur = Num(ext, "AutoLiquidateThresholdCurrentValue");
                var minBal = Num(ext, "MinAccountBalance");
                var thr = Num(ext, "AutoLiquidateThreshold");
                if (cur.HasValue) { autoFloor = cur; floorSrc = $"AutoLiqCurrentValue {cur:0}"; }
                else if (minBal.HasValue && thr.HasValue && s.AccountSize.HasValue && s.PastDays.Count > 0)
                {
                    // EOD trailing (TPT): floor = best end-of-day balance - threshold, between MinAccountBalance and account size.
                    // End-of-day balances are rebuilt backwards from today's balance with the loaded trade history.
                    var startToday = s.Balance - s.DayClosed;
                    decimal bal = startToday, maxEod = startToday;
                    foreach (var d in s.PastDays.OrderByDescending(d => d.day))
                    {
                        // bal = balance at the end of day d; step back by subtracting that day's P&L afterwards.
                        if (bal > maxEod) maxEod = bal;
                        bal -= d.pnl;
                    }
                    if (bal > maxEod) maxEod = bal;   // balance before the first loaded day
                    // Intraday trailing (Lucid Direct, MFFU / TPT funded): today's peak equity counts too. Peaks inside past days aren't known.
                    var intra = IntradayPlan(s.Account, s.Balance);
                    if (intra)
                    {
                        var todayPeak = Math.Max(s.DayClosed + s.OpenPnl, _wmKey == s.Account + "|" + TradingDay(DateTime.UtcNow).ToString("yyyy-MM-dd") ? _hwm : 0m);
                        maxEod = Math.Max(maxEod, startToday + todayPeak);
                    }
                    autoFloor = Math.Min(s.AccountSize.Value, Math.Max(minBal.Value, maxEod - thr.Value));
                    floorSrc = intra
                        ? $"est. intraday peak {maxEod:0} - {thr:0} (min {minBal:0}, cap {s.AccountSize:0}; today's peak + {s.PastDays.Count} closed days, past intraday peaks unknown)"
                        : $"est. best EOD {maxEod:0} - {thr:0} (min {minBal:0}, cap {s.AccountSize:0}; {s.PastDays.Count} days loaded)";
                }
                else if (minBal.HasValue) { autoFloor = minBal; floorSrc = $"MinAccountBalance {minBal:0} (static)"; }
                // LossLimit is often a huge placeholder (TPT sends 90000): only trust a sane value.
                var ll = Num(ext, "LossLimit");
                if (ll.HasValue && s.Balance > 0 && Math.Abs(ll.Value) < s.Balance * 0.2m) { autoDaily = Math.Abs(ll.Value); dllSrc = $"LossLimit {ll:0}"; }
                else if (ll.HasValue) dllSrc = $"LossLimit {ll:0} ignored";
            }
            else if (s.Connector == "dxFeed")
            {
                var bal = Num(ext, "Balance");
                if (bal.HasValue) s.Balance = bal.Value;
                var dpl = Num(ext, "DailyNetPl") ?? Num(ext, "DailyPl");
                if (dpl.HasValue) { s.DayClosed = dpl.Value; closedSrc = "ext.DailyNetPl"; }
                // Each "…Value" may be a balance level or an amount: treat > half the balance as a level.
                decimal? Level(decimal? v) => v.HasValue ? (Math.Abs(v.Value) > s.Balance / 2 ? v.Value : s.Balance - Math.Abs(v.Value)) : (decimal?)null;
                var ov = Num(ext, "StopDrawdownOverallValue"); var o2 = Num(ext, "StopDrawdownOverall");
                autoFloor = Level(ov ?? o2);
                if (autoFloor.HasValue) floorSrc = ov.HasValue ? $"StopDrawdownOverallValue {ov:0}" : $"StopDrawdownOverall {o2:0}";
                var iv = Num(ext, "StopDrawdownIntradayValue"); var i2 = Num(ext, "StopDrawdownIntraday");
                var intra = iv ?? i2;
                if (intra.HasValue)
                {
                    autoDaily = Math.Abs(intra.Value) > s.Balance / 2 ? Math.Max(0, s.Balance - s.DayClosed - intra.Value) : Math.Abs(intra.Value);
                    dllSrc = (iv.HasValue ? "StopDrawdownIntradayValue " : "StopDrawdownIntraday ") + $"{intra:0}";
                }
                var tv = Num(ext, "ProfitTargetValue"); var t2 = Num(ext, "ProfitTarget");
                var tgt = tv ?? t2;
                if (tgt.HasValue) { autoTarget = tgt.Value > s.Balance / 2 ? tgt.Value : (Num(ext, "StartBalance") ?? s.Balance) + tgt.Value; tgtSrc = (tv.HasValue ? "ProfitTargetValue " : "ProfitTarget ") + $"{tgt:0}"; }
                s.AccountSize = Num(ext, "StartBalance");
            }

            // Remember what the broker gave us so the pop-up can show it (no typing needed).
            s.Auto[0] = s.AccountSize;
            if (s.Connector == "Rithmic") s.Auto[1] = Num(ext, "AutoLiquidateThreshold");
            else if (s.AccountSize.HasValue && autoFloor.HasValue && autoFloor < s.AccountSize) s.Auto[1] = s.AccountSize - autoFloor;
            s.Auto[2] = autoDaily;
            if (autoTarget.HasValue && s.AccountSize.HasValue) s.Auto[3] = autoTarget - s.AccountSize;
            s.DayPnl = s.DayClosed + s.OpenPnl;
            UpdateWaterMarks(s);
            dbg.Add($"Day {s.DayClosed:0} closed [{closedSrc}] + {s.OpenPnl:0} open");

            s.Equity = s.Balance + pf.OpenPnL;
            var prof = ProfileFor(s.Account, out var fromFirm);
            prof = WithFirmRule(s, prof, ref fromFirm, dbg, out var ruleUsed);
            var manualSrc = fromFirm ? "firm" : ruleUsed ? "rules" : "manual";
            if (prof.AccountSize > 0) s.AccountSize = prof.AccountSize;
            if (autoFloor.HasValue) { s.Floor = autoFloor; s.LimitSrc = "auto"; }
            else if (prof.MaxDrawdown > 0 && s.AccountSize.HasValue) { s.Floor = s.AccountSize - prof.MaxDrawdown; s.LimitSrc = manualSrc; floorSrc = $"{manualSrc}: size {s.AccountSize:0} - DD {prof.MaxDrawdown:0}"; }
            s.DailyLoss = autoDaily ?? (prof.DailyLoss > 0 ? prof.DailyLoss : (decimal?)null);
            if (!autoDaily.HasValue && prof.DailyLoss > 0) dllSrc = (dllSrc != "" ? dllSrc + "; " : "") + $"{manualSrc} {prof.DailyLoss:0}";
            s.Target = autoTarget ?? (prof.ProfitTarget > 0 && s.AccountSize.HasValue ? s.AccountSize + prof.ProfitTarget : (decimal?)null);
            if (!autoTarget.HasValue && s.Target.HasValue) tgtSrc = $"{manualSrc} size+{prof.ProfitTarget:0}";
            if (!s.Target.HasValue && _ruleBuffer.HasValue && s.AccountSize.HasValue) { s.Target = s.AccountSize + _ruleBuffer; tgtSrc = $"rules payout buffer +{_ruleBuffer:0}"; }
            // Single profit target (user: daily and account target are the same): old DailyTarget wins if it was set.
            s.DayTarget = prof.DailyTarget > 0 ? prof.DailyTarget : prof.ProfitTarget > 0 ? prof.ProfitTarget : (decimal?)null;
            s.Consistency = prof.ConsistencyPct > 0 ? prof.ConsistencyPct : (decimal?)null;
            if (s.LimitSrc == "" && (s.DailyLoss.HasValue || s.Target.HasValue)) s.LimitSrc = autoDaily.HasValue ? "auto" : manualSrc;
            ApplyAtasRm(s, dbg);

            dbg.Add($"Size {(s.AccountSize.HasValue ? s.AccountSize.Value.ToString("0", Inv) : "?")}");
            dbg.Add($"Floor {(s.Floor.HasValue ? s.Floor.Value.ToString("0", Inv) : "none")} [{(floorSrc == "" ? "-" : floorSrc)}]");
            dbg.Add($"DLL {(s.DailyLoss.HasValue ? s.DailyLoss.Value.ToString("0", Inv) : "none")} [{(dllSrc == "" ? "-" : dllSrc)}]");
            dbg.Add($"Target {(s.Target.HasValue ? s.Target.Value.ToString("0", Inv) : "none")} [{(tgtSrc == "" ? "-" : tgtSrc)}]");
            dbg.Add($"Day target {(s.DayTarget.HasValue ? s.DayTarget.Value.ToString("0", Inv) : "none")}");
            s.Debug = string.Join("  |  ", dbg);

            // Discipline needs the limits, so it runs after them.
            if (statsToo || old.Account != s.Account) EvaluateDiscipline(s, now);
            s.AdrPts = old.AdrPts; s.TodayRange = old.TodayRange;
            lock (_sync) _snap = s;
        }

        #endregion

        #region Stats

        private static DateTime TradingDay(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), NyTz).AddHours(6).Date; // 18:00 NY roll

        private static decimal LotPnl(HistoryMyTrade h)
        {
            if (h.PnL != 0) return h.PnL;
            // Take Profit Trader rows come with PnL = 0: rebuild from prices (needs direction + point value).
            var sec = h.Security;
            if (h.EnterTrade == null || sec == null || sec.TickSize <= 0 || sec.TickCost <= 0 || h.OpenPrice <= 0 || h.ClosePrice <= 0) return 0;
            var dir = h.EnterTrade.OrderDirection == OrderDirections.Buy ? 1 : -1;
            return (h.ClosePrice - h.OpenPrice) * dir * Math.Abs(h.CloseVolume) * sec.TickCost / sec.TickSize;
        }

        private void ComputeStats(Snap s, DateTime now)
        {
            List<HistoryMyTrade> lots;
            try { lots = _statistics?.HistoryMyTrades?.Where(h => h != null && h.AccountID == s.Account).ToList() ?? new List<HistoryMyTrade>(); }
            catch { lots = new List<HistoryMyTrade>(); }

            var ins = lots.Select(h => new LotIn
            {
                Open = DateTime.SpecifyKind(h.OpenTime, DateTimeKind.Utc),
                Close = DateTime.SpecifyKind(h.CloseTime, DateTimeKind.Utc),
                OpenPrice = h.OpenPrice,
                Volume = Math.Abs(h.OpenVolume),
                Dir = h.EnterTrade != null && h.EnterTrade.OrderDirection == OrderDirections.Sell ? -1 : 1,
                Pnl = LotPnl(h)
            }).ToList();
            var trades = Positions.Build(ins);

            // Consistency: best day vs total profit across the history ATAS has loaded for this account.
            var today = TradingDay(now);
            var byDay = trades.GroupBy(t => TradingDay(t.Exit)).Select(g => (day: g.Key, pnl: g.Sum(t => t.Pnl))).ToList();
            s.TotalProfit = byDay.Sum(d => d.pnl);
            s.BestDay = byDay.Count > 0 ? byDay.Max(d => d.pnl) : 0;
            s.PastDays = byDay.Where(d => d.day < today).ToList();

            // A position that is still open after a scale-out is one trade in progress, not a finished trade:
            // it doesn't count as a win/loss and doesn't start the cooldown until it goes flat.
            var td = Positions.MarkOpen(Positions.Build(ins.Where(l => TradingDay(l.Close) == today)), LiveDir(s.Account, now), _liveOpenSince);
            s.Today = td;
            s.Wins = td.Count(t => !t.Open && t.Pnl > 0);
            s.Losses = td.Count(t => !t.Open && t.Pnl < 0);
            for (var i = td.Count - 1; i >= 0; i--)
            {
                if (td[i].Open) continue;
                var sign = Math.Sign(td[i].Pnl);
                if (sign == 0) continue;
                if (s.Streak == 0) s.Streak = sign;
                else if (Math.Sign(s.Streak) == sign) s.Streak += sign;
                else break;
            }
            s.CooldownUntil = DisciplineRules.CooldownUntil(td, CooldownMinutes);
        }

        // When the HUD saw the live position open (flat -> in, or a flip). Null until it has seen it flat first,
        // i.e. after loading mid-trade, so MarkOpen falls back to the last same-direction piece.
        private int _liveDir = int.MinValue;
        private DateTime? _liveOpenSince;

        private int LiveDir(string account, DateTime now)
        {
            var pos = TradingManager?.Position;
            var dir = pos != null && (string.IsNullOrEmpty(pos.AccountID) || pos.AccountID == account) ? Math.Sign(pos.Volume) : 0;
            if (dir != _liveDir)
            {
                _liveOpenSince = dir != 0 && _liveDir != int.MinValue ? now : (DateTime?)null;
                _liveDir = dir;
            }
            return dir;
        }

        #endregion

        #region Market

        private void RefreshAdr(DateTime now)
        {
            if (CurrentBar <= 0) return;
            var ranges = new SortedDictionary<DateTime, (decimal hi, decimal lo)>();
            for (var i = 0; i < CurrentBar; i++)
            {
                var c = GetCandle(i);
                var d = TradingDay(c.Time);
                if (ranges.TryGetValue(d, out var r)) ranges[d] = (Math.Max(r.hi, c.High), Math.Min(r.lo, c.Low));
                else ranges[d] = (c.High, c.Low);
            }
            var today = TradingDay(now);
            decimal? todayRange = ranges.TryGetValue(today, out var t) ? t.hi - t.lo : (decimal?)null;
            var past = ranges.Where(kv => kv.Key < today && kv.Value.hi > kv.Value.lo).Reverse().Take(AdrDays).Select(kv => kv.Value.hi - kv.Value.lo).ToList();
            lock (_sync)
            {
                _snap.AdrPts = past.Count > 0 ? past.Average() : (decimal?)null;
                _snap.TodayRange = todayRange;
            }
        }

        private void RefreshNews(DateTime now)
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    string json = null;
                    if (File.Exists(NewsCache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(NewsCache) < TimeSpan.FromHours(3))
                        json = File.ReadAllText(NewsCache);
                    if (json == null)
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://nfs.faireconomy.media/ff_calendar_thisweek.json");
                        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (ATAS indicator)");
                        var resp = await Http.SendAsync(req);
                        resp.EnsureSuccessStatusCode();
                        json = await resp.Content.ReadAsStringAsync();
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(NewsCache, json);
                    }
                    var cur = new HashSet<string>((NewsCurrencies ?? "USD").Split(',').Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length > 0));
                    var allowed = NewsLevel == NewsImpact.High ? new[] { "High" } : NewsLevel == NewsImpact.HighMedium ? new[] { "High", "Medium" } : new[] { "High", "Medium", "Low" };
                    var events = new List<NewsEvent>();
                    using (var doc = JsonDocument.Parse(json))
                        foreach (var e in doc.RootElement.EnumerateArray())
                        {
                            if (!e.TryGetProperty("impact", out var imp) || !allowed.Contains(imp.GetString())) continue;
                            if (!e.TryGetProperty("country", out var c) || !cur.Contains((c.GetString() ?? "").ToUpperInvariant())) continue;
                            if (!e.TryGetProperty("date", out var d) || !DateTimeOffset.TryParse(d.GetString(), Inv, DateTimeStyles.None, out var dto)) continue;
                            events.Add(new NewsEvent
                            {
                                Title = e.TryGetProperty("title", out var ti) ? ti.GetString() : "News",
                                Country = (c.GetString() ?? "").ToUpperInvariant(),
                                Impact = imp.GetString(),
                                Utc = dto.UtcDateTime
                            });
                        }
                    _news = events.OrderBy(e => e.Utc).ToList();
                    _newsFailed = false;
                }
                catch { _newsFailed = true; }
            });
        }

        // Next weekday open at hh:mm local in tz; returns (time to open, isOpenNow).
        private static (TimeSpan until, bool open) Countdown(DateTime utc, TimeZoneInfo tz, int h, int m, int closeH, int closeM)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
            var openToday = local.Date.AddHours(h).AddMinutes(m);
            var closeToday = local.Date.AddHours(closeH).AddMinutes(closeM);
            var weekday = local.DayOfWeek != DayOfWeek.Saturday && local.DayOfWeek != DayOfWeek.Sunday;
            if (weekday && local >= openToday && local < closeToday) return (closeToday - local, true); // open: time to close
            var next = local < openToday ? openToday : openToday.AddDays(1);
            while (next.DayOfWeek == DayOfWeek.Saturday || next.DayOfWeek == DayOfWeek.Sunday) next = next.AddDays(1);
            return (next - local, false);
        }

        private static string Fmt(TimeSpan t)
        {
            if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d{t.Hours}h";
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h{t.Minutes:00}m";
            return $"{t.Minutes}m{t.Seconds:00}s";
        }

        private static string Money(decimal v, bool sign = false) =>
            (sign && v > 0 ? "+" : v < 0 ? "-" : "") + "$" + Math.Abs(v).ToString("N0", Inv);

        #endregion

        #region Rendering

        private Rectangle _bar, _acctRect, _discRect, _newsRect, _riskRect, _nyRect, _ldnRect;
        private readonly List<(Rectangle r, string id)> _buttons = new List<(Rectangle, string)>();
        private string _armed; private DateTime _armedAt;
        private Point _mouse = new Point(-1, -1);

        protected override void OnRender(RenderContext ctx, DrawingLayouts layout)
        {
            if (ChartInfo == null) return;
            Snap s;
            lock (_sync) s = _snap;
            var region = ChartInfo.Region;
            var font = new RenderFont(FontFamily, FontSize);
            var now = DateTime.UtcNow;
            var h = BarHeight;
            var y = Position == BarPosition.Bottom ? region.Bottom - h : region.Top;
            _bar = new Rectangle(region.Left, y, region.Width, h);
            DrawCooldownTint(ctx, s, now);
            DrawRiskLine(ctx, font);
            DrawBarBackground(ctx, y, h);

            var flashOn = (now.Millisecond / 500) % 2 == 0;
            var bold = font;   // no bold anywhere (user, 2026-12-03); values still use the "bold" slot
            var x = _bar.Left + 3 + ChipPad;   // hard left
            var ty = y + (h - ctx.MeasureString("Ag", font).Height) / 2;

            // Text and section "chips" are queued and drawn after the loop so each chip sits under its text.
            // Labels (dim colour) use the regular font, values the bold one.
            var texts = new List<(string t, Color c, int x, bool b)>();
            var chips = new List<Rectangle>();
            var chipStart = -1;
            var full = false;
            // MeasureString drops leading/trailing spaces, so add them back ("Day " + value kept running together).
            var spaceW = Math.Max(2, ctx.MeasureString("a a", font).Width - ctx.MeasureString("aa", font).Width);
            int W(string t, bool b)
            {
                if (string.IsNullOrEmpty(t)) return 0;
                var core = t.Trim(' ');
                var spaces = t.Length - core.Length;
                return (core.Length > 0 ? ctx.MeasureString(core, b ? bold : font).Width : 0) + spaces * spaceW;
            }
            int lead(string t) => (t.Length - t.TrimStart(' ').Length) * spaceW;

            // Buttons first (right-aligned) so the info stops before them. Lag sits at the far right, beside Flatten.
            _buttons.Clear();
            var rightLimit = _bar.Right - 6;
            if (ShowDelay)
            {
                string lbl = "", val; Color vc;
                if (double.IsNaN(_delayMs)) { val = "–"; vc = DimColor; }
                else
                {
                    var d = _delayMs;
                    val = Math.Abs(d) >= 1000 ? $"{d / 1000:0.0}s" : $"{d:0}ms";
                    vc = d > DelayRedMs ? BadColor : d > DelayAmberMs ? WarnColor : TextColor;
                }
                // Fixed width (fits "Lag 9999ms") so a changing value never moves the buttons.
                var lw = W(lbl, false); var vw = W(val, true);
                var boxW = Math.Max(lw + vw, lw + W("9999ms", true));
                var lx = rightLimit - ChipPad - boxW;
                if (lbl != "") texts.Add((lbl, DimColor, lx, false));
                texts.Add((val, vc, lx + boxW - vw, true));
                chips.Add(new Rectangle(lx - ChipPad, y + 3, boxW + 2 * ChipPad, h - 6));
                rightLimit = lx - ChipPad - ChipGap;
            }
            if (ShowButtons && s.HasAccount)
            {
                var hover = HoverButton();
                foreach (var (id, label) in new[] { ("flat", "Flatten"), ("cancel", "Cancel"), ("scale", ShowScaleOutButton ? ScaleButtonLabel() : null), ("be", "BE"), ("trail", TrailButtonLabel()) }.Where(b => b.Item2 != null))
                {
                    var tw = ctx.MeasureString(label, bold);
                    var w = tw.Width + 2 * ChipPad + 4;
                    var r = new Rectangle(rightLimit - w, y + 3, w, h - 6);
                    var armed = _armed == id && (now - _armedAt).TotalMilliseconds < 400;
                    var col = id == "flat" ? BadColor : id == "cancel" ? WarnColor : id == "scale" ? ProfitColor : id == "trail" ? Color.FromArgb(255, 135, 206, 250) : GoodColor;
                    if (id == "trail" && TrailActive) armed = true;
                    DrawButton(ctx, r, col, armed, hover == id, id == "flat");
                    ctx.DrawString(label, bold, armed ? Color.FromArgb(255, 15, 16, 20) : Color.FromArgb(255, 240, 242, 246),
                        r.X + (r.Width - tw.Width) / 2, r.Y + (r.Height - tw.Height) / 2);
                    _buttons.Add((r, id));
                    rightLimit = r.X - ChipGap;
                }
                rightLimit -= ChipGap;
            }

            var chipFirstText = 0;
            void Text(string t, Color c, bool? boldOverride = null)
            {
                if (string.IsNullOrEmpty(t) || full) return;
                var b = boldOverride ?? c != DimColor;
                var tw = W(t, b);
                if (x + tw > rightLimit - ChipPad)
                {
                    // Out of room: drop this whole section (no half chips like a lone "LDN") and stop.
                    full = true;
                    if (chipStart >= 0) { texts.RemoveRange(chipFirstText, texts.Count - chipFirstText); x = chipStart; chipStart = -1; }
                    return;
                }
                if (chipStart < 0) { chipStart = x; chipFirstText = texts.Count; }
                texts.Add((t.TrimStart(' '), c, x + lead(t), b));
                x += tw;
            }
            void Tip(int x0, params string[] lines) { if (x > x0) _tips.Add((new Rectangle(x0, y, x - x0, h), lines)); }
            // key/tmpl: each section keeps the widest width it has shown (and at least the template's width),
            // so changing numbers (P&L, balance, timers) never shift the sections after it.
            void Sep(string key = null, string tmpl = null)
            {
                if (chipStart >= 0)
                {
                    if (key != null)
                    {
                        var res = Math.Max(x - chipStart, tmpl != null ? W(tmpl, true) : 0);
                        // Remember the widest recent width so digits changing don't shift things, but never trust a
                        // remembered width far above the current one (a bad first-frame measure stuck NY at ~400 px).
                        if (_secW.TryGetValue(key, out var seen) && seen <= res + W("$0,000", true)) res = Math.Max(res, seen);
                        _secW[key] = res;
                        x = chipStart + res;
                    }
                    var right = Math.Min(x, rightLimit);
                    if (right > chipStart) chips.Add(new Rectangle(chipStart - ChipPad, y + 3, right - chipStart + 2 * ChipPad, h - 6));
                    chipStart = -1;
                    x += 2 * ChipPad + ChipGap;
                }
                else x += ChipGap;
            }

            if (!s.HasAccount) Text("No account selected in Chart Trader", DimColor);

            // Chips in the order from the "Chip order" setting (unknown names ignored, missing ones added at the end).
            _tips.Clear();
            _riskRect = Rectangle.Empty; _nyRect = Rectangle.Empty; _ldnRect = Rectangle.Empty;
            _splitX = -1; _clockRect = Rectangle.Empty; _wlRect = Rectangle.Empty; _acctRect = Rectangle.Empty; _discRect = Rectangle.Empty; _feedRect = Rectangle.Empty; _newsRect = Rectangle.Empty;
            var draw = new Dictionary<string, Action>();
            var tickX0 = -1;   // where the ticker chip starts (it takes the spare room)
            var tickChip = -1; List<(string t, Color c)> marquee = null;   // Scroll style
            var chipFill = new Dictionary<int, Color>();   // chip index -> solid colour (cooldown clock)
            var strongTexts = new HashSet<int>();          // text index -> bold font
            draw["Account"] = () =>
            {
                if (ShowAccount && s.HasAccount)
                {
                    var x0 = x;
                    Text(s.Account, TextColor);
                    if (s.FirmLabel != "") Text($"  {s.FirmLabel}", DimColor);
                    if (s.LimitSrc == "") Text("  set limits", WarnColor);
                    _acctRect = new Rectangle(x0 - 3, y, x - x0 + 6, h);
                    Sep("acct");
                }
            };
            draw["Balance"] = () =>
            {
                // Balance and today's P&L share one chip (no labels). Hover the balance for account / max drawdown /
                // liquidation; hover the P&L for the best-day (consistency) figure.
                if ((ShowBalance || ShowDayPnl) && s.HasAccount && !(BalanceInDllChip && ShowRiskBar))
                {
                    if (ShowBalance)
                    {
                        var bx = x;
                        Text(Money(s.Balance), TextColor);
                        var dd = s.Auto[1] ?? (ProfileFor(s.Account, out _).MaxDrawdown is var m && m > 0 ? m : (decimal?)null);
                        Tip(bx, $"{s.Account}  {s.FirmLabel}".Trim(),
                            $"Max drawdown {(dd.HasValue ? Money(dd.Value) : "not set")}",
                            $"Liquidation at {(s.Floor.HasValue ? Money(s.Floor.Value) : "not set")}" + (s.Floor.HasValue ? $"  ({Money(s.Equity - s.Floor.Value)} away)" : ""));
                    }
                    if (ShowDayPnl)
                    {
                        if (ShowBalance) Text("   ", DimColor);
                        var dx = x;
                        Text(Money(s.DayPnl, true), s.DayPnl > 0 ? ProfitColor : s.DayPnl < 0 ? BadColor : TextColor);
                        if (ShowConsistency && s.TotalProfit > 0)
                        {
                            var pct = s.BestDay / s.TotalProfit * 100;
                            Tip(dx, $"Best day {pct:0}% of total profit" + (s.Consistency.HasValue ? $" (limit {s.Consistency.Value:0}%)" : ""),
                                $"Best day {Money(s.BestDay)} / total {Money(s.TotalProfit)}");
                        }
                        else Tip(dx, "Today's P&L (closed + open)");
                    }
                    Sep("balday", "$00,000   -$0,000");
                }
            };
            draw["Lock"] = () =>
            {
                if (ProfitLockEnabled && s.HasAccount && !(CompactAccount && !_lockCalled && !_lockFloor.HasValue))
                {
                    var (tag, col) = ProfitLockTag(s);
                    if (tag != null) { Text(tag, col); Sep("lock", "Lock at +$0,000"); }
                }
            };
            draw["DLL/DPT"] = () =>
            {
                // "Risk bar" setting now shows two plain amounts (the bar graphic was removed 2026-12-03):
                // $ left to the daily loss limit and $ left to the daily profit target. Click either to edit limits.
                if (ShowRiskBar && s.HasAccount)
                {
                    var pnl = s.DayPnl;
                    var loss = Math.Max(0, -pnl);
                    var rx0 = x;
                    if (BalanceInDllChip && SwapHover(_riskPrev))
                    {
                        // Hovered: the same chip shows balance + today's P&L (and the details in the box).
                        if (ShowBalance) Text(Money(s.Balance), TextColor);
                        if (ShowBalance && ShowDayPnl) Text("   ", DimColor);
                        if (ShowDayPnl) Text(Money(s.DayPnl, true), s.DayPnl > 0 ? ProfitColor : s.DayPnl < 0 ? BadColor : TextColor);
                        if (_splitOff > 0) _splitX = rx0 + _splitOff;
                        var dd = s.Auto[1] ?? (ProfileFor(s.Account, out _).MaxDrawdown is var m && m > 0 ? m : (decimal?)null);
                        var lines = new List<string> { $"{s.Account}  {s.FirmLabel}".Trim(),
                            $"Balance {Money(s.Balance)}   today {Money(s.DayPnl, true)}",
                            $"Max drawdown {(dd.HasValue ? Money(dd.Value) : "not set")}",
                            $"Liquidation at {(s.Floor.HasValue ? Money(s.Floor.Value) : "not set")}" + (s.Floor.HasValue ? $"  ({Money(s.Equity - s.Floor.Value)} away)" : "") };
                        if (ShowConsistency && s.TotalProfit > 0)
                            lines.Add($"Best day {s.BestDay / s.TotalProfit * 100:0}% of total profit" + (s.Consistency.HasValue ? $" (limit {s.Consistency.Value:0}%)" : ""));
                        lines.Add("");
                        lines.AddRange(RiskTipLines(s));
                        x = rx0 + Math.Max(x - rx0, _riskNormW);   // keep the chip the same width as the DLL / DPT view
                        Tip(rx0, lines.ToArray());
                        Sep("dlldpt");
                        _riskRect = new Rectangle(rx0 - ChipPad, y, x - rx0, h);
                        return;
                    }
                    if (AutoFlatTag() is string af) { Text(af, af.StartsWith("DLL") ? BadColor : ProfitColor); Text("   ", DimColor); }
                    Text("DLL ", DimColor);
                    if (s.Floor.HasValue && s.Equity - s.Floor.Value <= 0) Text("MAX LOSS", BadColor);
                    else if (!s.DailyLoss.HasValue) Text("set", WarnColor);
                    else if (s.DailyLoss.Value + pnl <= 0) Text("HIT", flashOn ? BadColor : TextColor);
                    else
                    {
                        // Distance from current P&L down to the loss limit: grows when you're up, shrinks when down.
                        var left = s.DailyLoss.Value + pnl;
                        var near = FlashAtPct > 0 && loss >= s.DailyLoss.Value * FlashAtPct / 100m;
                        Text(Money(left), near ? (flashOn ? BadColor : WarnColor) : left <= s.DailyLoss.Value * 0.5m ? WarnColor : TextColor);
                    }
                    Text("   ", DimColor);
                    _splitX = x - spaceW * 3 / 2;   // middle of the space between DLL and DPT = zero point of the account line
                    _splitOff = _splitX - rx0;
                    Text("DPT ", DimColor);
                    if (!s.DayTarget.HasValue) Text("set", WarnColor);
                    else if (pnl >= s.DayTarget.Value) Text("HIT", ProfitColor);
                    else Text(Money(s.DayTarget.Value - pnl), TextColor);
                    if (BalanceInDllChip)
                    {
                        // Also fit the balance view, so hovering never changes the width.
                        var hw = (ShowBalance ? W(Money(s.Balance), true) : 0) + (ShowBalance && ShowDayPnl ? W("   ", false) : 0) + (ShowDayPnl ? W(Money(s.DayPnl, true), true) : 0);
                        x = rx0 + Math.Max(x - rx0, hw);
                    }
                    _riskNormW = x - rx0;
                    Tip(rx0, RiskTipLines(s));
                    Sep("dlldpt");
                    _riskRect = new Rectangle(rx0 - ChipPad, y, x - rx0, h);
                }
            };
            draw["W/L"] = () =>
            {
                // W/L chip: win rate on hover; the streak sits in the same chip in regular weight, "streak" on hover.
                // W/L and streak in one chip; hovering anywhere on it shows win rate and streak together.
                if ((ShowStats || ShowStreak) && s.HasAccount)
                {
                    // Normal: 3W 1L. Hover: win rate % and streak (W4 / L3) in the same chip, same width.
                    var n = s.Wins + s.Losses;
                    var sx = x;
                    var streak = s.Streak > 0 ? $"W{s.Streak}" : s.Streak < 0 ? $"L{-s.Streak}" : "W0";
                    var stCol = s.Streak > 0 ? ProfitColor : s.Streak < 0 ? BadColor : DimColor;
                    var rate = n > 0 ? $"{s.Wins * 100 / n}%" : "–%";
                    var wlSwap = SwapHover(_wlPrev);
                    if (wlSwap || !ShowStats)
                    {
                        if (ShowStats || wlSwap) Text(rate, TextColor);
                        if (ShowStreak) { if (ShowStats || wlSwap) Text("  ", DimColor); Text(streak, stCol); }
                    }
                    else { Text($"{s.Wins}W", ProfitColor); Text(" ", DimColor); Text($"{s.Losses}L", BadColor); }
                    var w1 = W($"{s.Wins}W", true) + W(" ", false) + W($"{s.Losses}L", true);
                    var w2 = W(rate, true) + (ShowStreak ? W("  ", false) + W(streak, true) : 0);
                    x = sx + Math.Max(x - sx, Math.Max(w1, w2));
                    _wlRect = new Rectangle(sx - ChipPad, y, x - sx + 2 * ChipPad, h);
                    Tip(sx, DayStatLines(s));
                    Sep("stats");
                }
            };
            draw["Cooldown"] = () =>
            {
                if (ShowCooldown && s.CooldownUntil.HasValue && s.CooldownUntil.Value > now && Clock != ClockMode.Alternate)
                {
                    Text("Cooldown ", WarnColor); Text(Fmt(s.CooldownUntil.Value - now), flashOn ? WarnColor : TextColor); Sep("cool", "Cooldown 00:00");
                }
            };
            draw["Discipline"] = () =>
            {
                if (ShowDiscipline && s.HasAccount && !CompactAccount)
                {
                    var x0 = x;
                    Text("Disc ", DimColor); Text($"{s.Discipline}", s.Discipline >= 80 ? ProfitColor : s.Discipline >= 60 ? WarnColor : BadColor);
                    _discRect = new Rectangle(x0, y, x - x0, h);
                    Sep("disc", "Disc 100");
                }
            };
            draw["ADR"] = () =>
            {
                if (ShowAdr && !s.AdrPts.HasValue) { Text("ADR ", DimColor); Text("–", DimColor); Sep("adr"); }
                if (ShowAdr && s.AdrPts.HasValue)
                {
                    Text("ADR ", DimColor); Text($"{s.AdrPts.Value:0}", TextColor);
                    if (s.TodayRange.HasValue)
                    {
                        var p = s.TodayRange.Value / s.AdrPts.Value * 100;
                        Text(" / ", DimColor); Text($"{s.TodayRange.Value:0} {p:0}%", p >= 100 ? WarnColor : TextColor);
                    }
                    Sep("adr", "ADR 000 / 000 100%");
                }
            };
            draw["Ticker"] = () =>
            {
                // Alerts feed: rotating chip (HudFeed.cs).
                if (ShowFeed)
                {
                    _feedRect = Rectangle.Empty;
                    if (FeedTransitionMode != FeedTransition.Scroll) FeedCurrent(DateTime.UtcNow);
                    if (FeedTransitionMode == FeedTransition.Scroll)
                    {
                        // Reserve the chip; the scrolling strip is drawn after layout, clipped to the chip.
                        marquee = new List<(string t, Color c)>();
                        var mx0 = x;
                        tickX0 = x;
                        Text(" ", DimColor);
                        tickChip = chips.Count;
                        Sep("feed", "News CPI m/m x3 Tue 8:30  23h59m");
                        FeedFx(1000);
                        return;
                    }
                    var fparts = FeedFrame(DateTime.UtcNow, out var fi);
                    if (fparts != null)
                    {
                        var fx0 = x;
                        tickX0 = x;
                        foreach (var (ft, fc) in fparts) Text(ft, fc);
                        _feedHoverItem = fi;
                        if (!fi.IsNews && fi.Sess == null) { if (TickerHoverOk()) Tip(fx0, FeedHoverLines(DateTime.UtcNow)); }
                        else _feedRect = new Rectangle(fx0, y, Math.Max(1, x - fx0), h);
                        Sep("feed", "News CPI m/m x3 Tue 8:30  23h59m");
                    }
                }
            };
            draw["Clock"] = () =>
            {
                // Clock: NY and/or Melbourne wall time.
                if (Clock != ClockMode.Off)
                {
                    if (Clock == ClockMode.Alternate)
                    {
                        // Melbourne time; hover = NY time in its own colour (no prefix). During a cooldown the chip turns
                        // red with the countdown in bold white; hover then shows Melbourne time. Compact, fixed width.
                        var cx0 = x;
                        var hov = SwapHover(_clockPrev);
                        var cool = ShowCooldown && s.CooldownUntil.HasValue && s.CooldownUntil.Value > now;
                        var cw = W("00:00 PM", true);
                        string val; Color vc; var strong = false;
                        if (cool && !hov)
                        {
                            var left = s.CooldownUntil.Value - now;
                            val = left.TotalHours >= 1 ? Fmt(left) : $"{(int)left.TotalMinutes}:{left.Seconds:00}";
                            vc = Color.White; strong = true;
                        }
                        else if (cool || !hov) { val = TimeZoneInfo.ConvertTimeFromUtc(now, MelTz).ToString("h:mm tt", Inv); vc = TextColor; }
                        else { val = TimeZoneInfo.ConvertTimeFromUtc(now, NyTz).ToString("h:mm tt", Inv); vc = NyClockColor; }
                        Text(" ", DimColor);   // opens the chip at its left edge
                        var vw = W(val, true);
                        x = cx0 + (cw - vw) / 2;   // centred in the fixed width
                        if (strong) strongTexts.Add(texts.Count);
                        Text(val, vc);
                        x = cx0 + cw;
                        _clockRect = new Rectangle(cx0 - ChipPad, y, x - cx0 + 2 * ChipPad, h);
                        if (cool && !hov) chipFill[chips.Count] = BadColor;
                        Sep("clock");
                        return;
                    }
                    bool showNy = Clock == ClockMode.NewYork || Clock == ClockMode.Both;
                    bool showMel = Clock == ClockMode.Melbourne || Clock == ClockMode.Both;
                    if (showNy) { Text("NY ", DimColor); Text(TimeZoneInfo.ConvertTimeFromUtc(now, NyTz).ToString("h:mm tt", Inv), TextColor); }
                    if (Clock == ClockMode.Both) Text("   ", DimColor);
                    if (showMel) { Text("MEL ", DimColor); Text(TimeZoneInfo.ConvertTimeFromUtc(now, MelTz).ToString("h:mm tt", Inv), TextColor); }
                    Sep("clock", Clock == ClockMode.Alternate ? "MEL 00:00 PM" : null);
                }
            };
            draw["Sessions"] = () =>
            {
                // Session clock: white = time until open, green = open (time until close), amber = within 15 min.
                _nyRect = _ldnRect = Rectangle.Empty;
                if (ShowFeed && (FeedSessions || FeedLondon)) return;   // NY / LDN open + close already cycle in the alerts ticker
                bool nyOn = ShowNy, ldnOn = ShowLondon;
                if (SessionCountdowns == SessionMode.Alternate && nyOn && ldnOn)
                {
                    // One chip that swaps NY <-> LDN on the clock's swap timer.
                    var (ldnTurn, el) = SwapPhase();
                    List<(string t, Color c)> Part(bool ldn)
                    {
                        var (u, open) = ldn ? Countdown(now, LonTz, 8, 0, 16, 30) : Countdown(now, NyTz, 9, 30, 16, 0);
                        return new List<(string t, Color c)> { (ldn ? "LDN " : "NY ", DimColor),
                            (Fmt(u), open ? (u.TotalMinutes <= 15 ? WarnColor : GoodColor) : u.TotalMinutes <= 15 ? WarnColor : TextColor) };
                    }
                    var sx0 = x;
                    foreach (var (pt, pc) in Transition(Part(ldnTurn), Part(!ldnTurn), el, out _)) Text(pt, pc);
                    var r = new Rectangle(sx0, y, x - sx0, h);
                    if (ldnTurn) _ldnRect = r; else _nyRect = r;
                    Sep("session", "LDN 00h00m");
                }
                else
                {
                if (nyOn)
                {
                    var (u, open) = Countdown(now, NyTz, 9, 30, 16, 0);
                    var nx0 = x;
                    Text("NY ", DimColor); Text(Fmt(u), open ? (u.TotalMinutes <= 15 ? WarnColor : GoodColor) : u.TotalMinutes <= 15 ? WarnColor : TextColor); _nyRect = new Rectangle(nx0, y, x - nx0, h); Sep("ny", "NY 00h00m");
                }
                if (ldnOn)
                {
                    var (u, open) = Countdown(now, LonTz, 8, 0, 16, 30);
                    var lx0 = x;
                    Text("LDN ", DimColor); Text(Fmt(u), open ? (u.TotalMinutes <= 15 ? WarnColor : GoodColor) : u.TotalMinutes <= 15 ? WarnColor : TextColor); _ldnRect = new Rectangle(lx0, y, x - lx0, h); Sep("ldn", "LDN 00h00m");
                }
                }
            };
            draw["News"] = () =>
            {
                _newsRect = Rectangle.Empty;
                if (ShowNews)
                {
                    var x0 = x;
                    var slot = NextNewsSlot(now);
                    if (slot.Count > 0 && TradingDay(slot[0].Utc) != TradingDay(now))
                        Text("News", DimColor);   // next event is in a later session: no countdown (hover still lists it)
                    else if (slot.Count > 0)
                    {
                        var u = slot[0].Utc - now;
                        Text("News", ImpactColor(TopImpact(slot)));
                        if (slot.Count > 1) Text($" x{slot.Count}", DimColor);
                        Text(" ", DimColor);
                        Text(u <= TimeSpan.Zero ? "NOW" : Fmt(u), u.TotalMinutes <= 5 ? (flashOn ? BadColor : WarnColor) : u.TotalMinutes <= 30 ? WarnColor : TextColor);
                    }
                    else Text(_newsFailed ? "News n/a" : "News –", DimColor);
                    _newsRect = new Rectangle(x0, y, x - x0, h);
                }
                Sep("news", "News x0 00h00m");
            };
            foreach (var key in OrderedChips()) if (draw.ContainsKey(key)) draw[key]();

            // Fill the empty space before the buttons. With the alerts ticker on, it takes all of it (other chips stay
            // tight); without it every info chip grows by the same amount. Contents are centred; hover areas move too.
            var info = chips.Where(c => c.X < rightLimit).OrderBy(c => c.X).ToList();
            if (info.Count > 0)
            {
                var slack = rightLimit - info[info.Count - 1].Right;
                var tick = tickX0 >= 0 ? info.FindIndex(c => c.X == tickX0 - ChipPad) : -1;
                if (slack > 0)
                {
                    int Idx(int ox) { for (var i = 0; i < info.Count; i++) if (ox >= info[i].X && ox < info[i].Right) return i; return -1; }
                    int Left(int ox) => info.Count(c => c.Right <= ox);
                    var per = slack / info.Count;
                    int Grow(int i) => tick >= 0 ? (i == tick ? slack : 0) : per;
                    int Before(int i) { var sum = 0; for (var j = 0; j < i; j++) sum += Grow(j); return sum; }
                    int Shift(int ox)
                    {
                        if (ox >= rightLimit) return 0;
                        var i = Idx(ox);
                        if (i >= 0) return Before(i) + Grow(i) / 2;
                        return Before(Left(ox));
                    }
                    Rectangle Mv(Rectangle r) => r.IsEmpty ? r : new Rectangle(r.X + Shift(r.X + 1), r.Y, r.Width, r.Height);
                    for (var i = 0; i < texts.Count; i++) { var t = texts[i]; t.x += Shift(t.x); texts[i] = t; }
                    _acctRect = Mv(_acctRect); _discRect = Mv(_discRect); _newsRect = Mv(_newsRect); _riskRect = Mv(_riskRect);
                    _nyRect = Mv(_nyRect); _ldnRect = Mv(_ldnRect); _feedRect = Mv(_feedRect); _clockRect = Mv(_clockRect); _wlRect = Mv(_wlRect);
                    for (var i = 0; i < _tips.Count; i++) _tips[i] = (Mv(_tips[i].r), _tips[i].lines);
                    if (_splitX > 0) _splitX += Shift(_splitX);
                    for (var i = 0; i < chips.Count; i++)
                    {
                        var k = info.IndexOf(chips[i]);
                        if (k >= 0) chips[i] = new Rectangle(chips[i].X + Before(k), chips[i].Y, chips[i].Width + Grow(k), chips[i].Height);
                    }
                    if (tick >= 0)
                    {
                        // The ticker's hover area covers its whole (grown) chip.
                        var tc = new Rectangle(info[tick].X + Before(tick), y, info[tick].Width + Grow(tick), h);
                        if (!_feedRect.IsEmpty) _feedRect = tc;
                        for (var i = 0; i < _tips.Count; i++) if (_tips[i].r.X >= tc.X && _tips[i].r.X < tc.Right) _tips[i] = (tc, _tips[i].lines);
                    }
                }
            }
            // Today's-start mark on the progress line: right edge of the clock chip (setting), else the DLL / DPT gap.
            if (StartMarkPct > 0 && _bar.Width > 0) _splitX = _bar.Left + (int)Math.Round(_bar.Width * (double)StartMarkPct / 100.0);
            else if (false)
            {
                // Stays put when the clock is hidden or dropped: remembered as a share of the bar width.
                if (_startFrac < 0) _startFrac = LoadStartFrac();
                if (!_clockRect.IsEmpty && _bar.Width > 0)
                {
                    var f = (double)(_clockRect.Right - _bar.Left) / _bar.Width;
                    if (Math.Abs(f - _startFrac) > 0.002) { _startFrac = f; SaveStartFrac(f); }
                }
                if (_startFrac > 0) _splitX = _bar.Left + (int)Math.Round(_startFrac * _bar.Width);
            }
            _riskPrev = _riskRect; _clockPrev = _clockRect; _wlPrev = _wlRect;
            _markTips.Clear();
            for (var ci = 0; ci < chips.Count; ci++)
            {
                if (chipFill.TryGetValue(ci, out var fc)) FillRound(ctx, chips[ci], chips[ci].Height / 2, fc, Shade(fc, 0.15));
                else DrawChip(ctx, chips[ci]);
            }
            var strongFont = strongTexts.Count > 0 ? new RenderFont(FontFamily, FontSize, System.Drawing.FontStyle.Bold) : font;
            for (var ti = 0; ti < texts.Count; ti++) { var t = texts[ti]; ctx.DrawString(t.t, strongTexts.Contains(ti) ? strongFont : t.b ? bold : font, t.c, t.x, ty); }
            // Scroll style: a continuous strip. Items are appended as the end of the strip comes into view, so the
            // loop has no gap and a new alert simply becomes the next item to enter (nothing already showing jumps).
            if (marquee != null && tickChip >= 0 && tickChip < chips.Count)
            {
                var r = chips[tickChip];
                var inner = new Rectangle(r.X + 4, r.Y, Math.Max(1, r.Width - 8), r.Height);
                var sep = "    \u2022    ";
                var sepW = W(sep, false);
                var rtl = ScrollDirection == ScrollDir.RightToLeft;
                var nowMs = DateTime.UtcNow;
                var overTicker = inner.Contains(_mouse) && TickerHoverOk();   // Option-gated when set
                var dx = _mqLast == DateTime.MinValue || overTicker ? 0 : Math.Min(200, (nowMs - _mqLast).TotalSeconds * ScrollSpeed);   // pauses while hovered
                _mqLast = nowMs;
                if (_mqRtl != rtl) { _strip.Clear(); _mqRtl = rtl; }   // width changes keep the strip (no jump)
                foreach (var g in _strip) g.X += rtl ? -dx : dx;
                _strip.RemoveAll(g => rtl ? g.X + g.W < 0 : g.X > inner.Width);
                int Measure(FeedItem it) => (it.Live != null ? it.Live(nowMs) : it.Parts).Sum(p => W(p.t, true)) + (it.Live != null ? W("00", true) : 0) + sepW;
                for (var guard = 0; guard < 50 && (_strip.Count == 0 || (rtl ? _strip[_strip.Count - 1].X + _strip[_strip.Count - 1].W < inner.Width : _strip[_strip.Count - 1].X > 0)); guard++)
                {
                    var it = NextMarqueeItem(nowMs);
                    var w = Math.Max(sepW + 1, Measure(it));
                    double gx;
                    if (_strip.Count == 0) gx = rtl ? 0 : inner.Width - w;   // start full, not empty
                    else { var last = _strip[_strip.Count - 1]; gx = rtl ? last.X + last.W : last.X - w; }
                    _strip.Add(new StripSeg { Item = it, X = gx, W = w });
                }
                try
                {
                    ctx.SetClip(inner);
                    foreach (var g in _strip)
                    {
                        var px = inner.X + (int)Math.Round(g.X);
                        foreach (var (pt, pc) in g.Item.Live != null ? g.Item.Live(nowMs) : g.Item.Parts)
                        {
                            if (pt.Trim().Length > 0) ctx.DrawString(pt.TrimStart(' '), font, pc, px + lead(pt), ty);
                            px += W(pt, true);
                        }
                        var sx = inner.X + (int)Math.Round(g.X) + g.W - sepW;   // separator at the end of each item's slot
                        ctx.DrawString(sep.Trim(), font, DimColor, sx + lead(sep), ty);
                    }
                }
                finally { ctx.ResetClip(); }
                _mqHover = null;
                if (overTicker)
                    foreach (var g in _strip)
                    {
                        var gx0 = inner.X + (int)Math.Round(g.X);
                        if (_mouse.X >= gx0 && _mouse.X < gx0 + g.W) { _mqHover = g.Item; _mqHoverX = Math.Max(inner.X, gx0); break; }
                    }
            }
            else { _strip.Clear(); _mqLast = DateTime.MinValue; _mqHover = null; }
            if (ShowProgressLine && s.HasAccount) DrawProgressLine(ctx, s, y, h);   // after the chips so big markers sit on top

            if (ShowLimitsDebug && s.HasAccount) DrawDebugLine(ctx, s);
            var hm = HoverMark();
            if (hm >= 0) DrawBox(ctx, font, _markTips[hm].lines.ToList(), _markTips[hm].r.X, Position == BarPosition.Bottom, ProgressT + 6);
            else foreach (var (tr, tl) in _tips) if (tr.Contains(_mouse)) { DrawBox(ctx, font, tl.ToList(), tr.X, Position == BarPosition.Bottom); break; }
            if (_discRect.Contains(_mouse) && ShowDiscipline) DrawDisciplineTip(ctx, font, s);
            if (_mqHover != null) DrawFeedItemHover(ctx, font, now, _mqHover, _mqHoverX);
            else if (_feedRect.Contains(_mouse) && _feedHoverItem != null && TickerHoverOk()) DrawFeedItemHover(ctx, font, now, _feedHoverItem, _feedRect.X);
            if (false && _newsRect.Contains(_mouse)) { DrawNewsLines(ctx, font, now); DrawNewsTip(ctx, font, now); }
            if (_nyRect.Contains(_mouse)) DrawSessionLines(ctx, font, now, NyTz, 9, 30, 16, 0, "NY");
            if (_ldnRect.Contains(_mouse)) DrawSessionLines(ctx, font, now, LonTz, 8, 0, 16, 30, "LDN");
            if (_popupOpen) DrawPopup(ctx, font, s);
            if (_trailPopupOpen) DrawTrailPopup(ctx, font, s);
        }

        #region Modern styling helpers

        private const int ChipPad = 7;   // inner padding of a section chip
        private const int ChipGap = 5;   // space between chips

        private readonly Dictionary<string, int> _secW = new Dictionary<string, int>();

        private int _splitX = -1;
        private int _splitOff = -1;
        private int _riskNormW;                    // DLL/DPT chip width (the balance view keeps it)               // where the DLL/DPT gap sits in that chip (kept while it shows the balance)
        private Rectangle _riskPrev;
        private Rectangle _clockRect, _clockPrev;
        private double _startFrac = -1;            // today's-start mark position (share of bar width), from the clock chip
        private static readonly string StartFracFile = Path.Combine(Dir, "HudStartMark.txt");
        private static double LoadStartFrac()
        {
            try { return File.Exists(StartFracFile) && double.TryParse(File.ReadAllText(StartFracFile).Trim(), NumberStyles.Float, Inv, out var f) && f > 0 && f < 1 ? f : 0; }
            catch { return 0; }
        }
        private static void SaveStartFrac(double f)
        {
            try { Directory.CreateDirectory(Dir); File.WriteAllText(StartFracFile, f.ToString("0.0000", Inv)); } catch { }
        }
        private Rectangle _wlRect, _wlPrev;
        private sealed class StripSeg { public FeedItem Item; public double X; public int W; }
        private readonly List<StripSeg> _strip = new List<StripSeg>();   // scroll ticker: items on the strip, X relative to the chip
        private DateTime _mqLast = DateTime.MinValue;
        private bool _mqRtl = true; private int _mqWidth;
        private FeedItem _mqHover; private int _mqHoverX;   // ticker item under the mouse (scroll style)        // W/L chip (hover = win % + streak)  // clock chip (hover = NY time)               // DLL/DPT chip's final rect last frame (hover = show balance)

        // Hover text for the DLL/DPT chip: $ limits, $ left, and the price where each would be hit
        // (only while a position is open; uses the last price and today's P&L).
        private string[] RiskTipLines(Snap s)
        {
            var lines = new List<string>();
            var pnl = s.DayPnl;
            var tm = TradingManager;
            var q = tm?.Position?.Volume ?? 0;
            var sec = tm?.Security;
            decimal perPt = sec != null && sec.TickSize > 0 ? sec.TickCost / sec.TickSize : 0;
            decimal px = CurrentBar > 0 ? GetCandle(CurrentBar - 1).Close : 0;
            string At(decimal dollarsFromNow)
            {
                if (q == 0 || perPt <= 0 || px <= 0) return "";
                var tick = sec.TickSize;
                var price = Math.Round((px + dollarsFromNow / (q * perPt)) / tick) * tick;
                return $"  at {price.ToString("0.00", Inv)}";
            }
            if (s.DailyLoss.HasValue)
            {
                var left = s.DailyLoss.Value + pnl;
                lines.Add($"DLL {Money(s.DailyLoss.Value)}: {Money(Math.Max(0, left))} left" + (left > 0 ? At(-left) : ""));
            }
            else lines.Add("DLL not set");
            if (s.DayTarget.HasValue)
            {
                var left = s.DayTarget.Value - pnl;
                lines.Add($"DPT {Money(s.DayTarget.Value)}: " + (left > 0 ? $"{Money(left)} left{At(left)}" : "hit"));
            }
            else lines.Add("DPT not set");
            lines.Add(q == 0 ? "Flat: prices show when a position is open" : $"Position {q:+0;-0}, last {px.ToString("0.00", Inv)}");
            return lines.ToArray();
        }

        private readonly List<(Rectangle r, string[] lines)> _tips = new List<(Rectangle, string[])>();
        private int HoverTip() { for (var i = 0; i < _tips.Count; i++) if (_tips[i].r.Contains(_mouse)) return i; return -1; }

        private int ProgressT => Math.Max(5, ProgressThickness);   // never thinner than 5 px

        private string HoverButton()
        {
            foreach (var (r, id) in _buttons) if (r.Contains(_mouse)) return id;
            return null;
        }

        private static Color Shade(Color c, double k) =>   // k > 0 lightens toward white, k < 0 darkens toward black
            k >= 0 ? Color.FromArgb(c.A, (int)(c.R + (255 - c.R) * k), (int)(c.G + (255 - c.G) * k), (int)(c.B + (255 - c.B) * k))
                   : Color.FromArgb(c.A, (int)(c.R * (1 + k)), (int)(c.G * (1 + k)), (int)(c.B * (1 + k)));

        // Rounded rectangle filled row by row (no overlapping fills, so alpha colours stay even), vertical
        // gradient top → bottom, with soft anti-aliased corner pixels.
        // Vertical gradient fill, square corners. Drawn in at most GradBands bands (was one call per pixel row,
        // ~1,000 fills a frame at 60 px bar height, which made the chart feel laggy).
        private const int GradBands = 5;
        private static void FillRound(RenderContext ctx, Rectangle r, int rad, Color top, Color bottom)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            var n = Math.Min(GradBands, r.Height);
            if (n <= 1 || top == bottom) { ctx.FillRectangle(top, r); return; }
            var y0 = r.Y;
            for (var i = 0; i < n; i++)
            {
                var y1 = r.Y + (int)Math.Round((double)r.Height * (i + 1) / n);
                ctx.FillRectangle(Mix(top, bottom, (double)i / (n - 1)), new Rectangle(r.X, y0, r.Width, y1 - y0));
                y0 = y1;
            }
        }

        // Bar: subtle vertical gradient, light top edge, darker shadow line on the chart-facing side.
        private void DrawBarBackground(RenderContext ctx, int y, int h)
        {
            var solid = Color.FromArgb(255, BackColor);   // always opaque, whatever alpha the colour setting has
            var top = Shade(solid, 0.07); var bot = Shade(solid, -0.25);
            ctx.FillRectangle(solid, new Rectangle(_bar.Left, y - 1, _bar.Width, h + 2));   // solid base so no row seams show the chart
            FillRound(ctx, new Rectangle(_bar.Left, y, _bar.Width, h), 0, top, bot);
            ctx.FillRectangle(Color.FromArgb(28, 255, 255, 255), new Rectangle(_bar.Left, y, _bar.Width, 1));
            var edge = Position == BarPosition.Bottom ? y - 1 : y + h;
            ctx.FillRectangle(Color.FromArgb(90, 0, 0, 0), new Rectangle(_bar.Left, edge, _bar.Width, 1));
            ctx.FillRectangle(Color.FromArgb(35, 0, 0, 0), new Rectangle(_bar.Left, Position == BarPosition.Bottom ? edge - 1 : edge + 1, _bar.Width, 1));
        }

        // Section chip: faint glassy pill behind a group of values.
        private static void DrawChip(RenderContext ctx, Rectangle r)
        {
            FillRound(ctx, r, r.Height / 2, Color.FromArgb(26, 255, 255, 255), Color.FromArgb(10, 255, 255, 255));
            FillRound(ctx, new Rectangle(r.X + r.Height / 3, r.Y, r.Width - 2 * (r.Height / 3), 1), 0, Color.FromArgb(22, 255, 255, 255), Color.FromArgb(22, 255, 255, 255));
        }

        // Button: rounded gradient pill in its colour; brighter on hover, solid when armed/active, glossy top line.
        private static void DrawButton(RenderContext ctx, Rectangle r, Color col, bool armed, bool hover, bool strong)
        {
            var rad = r.Height / 2;   // pill, same shape as the section chips
            if (hover && !armed)   // soft glow
                FillRound(ctx, new Rectangle(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), rad + 1, Color.FromArgb(70, col), Color.FromArgb(40, col));
            Color top, bot;
            if (armed) { top = Shade(col, 0.25); bot = Shade(col, -0.15); }
            else
            {
                var a = strong ? 150 : 105; if (hover) a += 50;
                top = Color.FromArgb(a, Shade(col, -0.05)); bot = Color.FromArgb(a, Shade(col, -0.55));
            }
            FillRound(ctx, r, rad, top, bot);
            // Gloss on the upper half + 1 px highlight.
            FillRound(ctx, new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, Math.Max(1, r.Height / 2 - 1)), rad - 1,
                Color.FromArgb(armed ? 70 : 45, 255, 255, 255), Color.FromArgb(8, 255, 255, 255));
            ctx.FillRectangle(Color.FromArgb(60, 0, 0, 0), new Rectangle(r.X + rad, r.Bottom - 1, r.Width - 2 * rad, 1));
        }

        #endregion

        // Progress line along the chart-facing edge, full width: blue = equity above account size toward the
        // target, red = equity below account size toward the max-drawdown floor.
        #region Time lines (hover News / NY / LDN)

        // Chart x for a UTC time: inside the loaded bars it interpolates within the bar; past the last bar it
        // extrapolates with the recent bar pitch (exact on time charts, approximate on Renko/tick charts).
        private int? XForTime(DateTime utc)
        {
            var pcc = ChartInfo?.PriceChartContainer;
            if (pcc == null || CurrentBar < 2) return null;
            DateTime T(int i) => DateTime.SpecifyKind(GetCandle(i).Time, DateTimeKind.Utc);
            var last = CurrentBar - 1;
            var pitch = (double)(pcc.GetXByBar(last, false) - pcc.GetXByBar(last - 1, false));
            if (pitch <= 0) pitch = Math.Max(1, (double)pcc.BarsWidth);
            if (utc >= T(last))
            {
                var dur = (T(last) - T(last - 1)).TotalSeconds;
                if (dur <= 0) return null;
                return pcc.GetXByBar(last, false) + (int)Math.Round((utc - T(last)).TotalSeconds / dur * pitch);
            }
            int l = 0, r = last, b = -1;
            while (l <= r) { var m = (l + r) / 2; if (T(m) <= utc) { b = m; l = m + 1; } else r = m - 1; }
            if (b < 0) return null;
            var span = (T(b + 1) - T(b)).TotalSeconds;
            var frac = span > 0 ? Math.Min(1, (utc - T(b)).TotalSeconds / span) : 0;
            return pcc.GetXByBar(b, false) + (int)Math.Round(frac * pitch);
        }

        private bool TimeLine(RenderContext ctx, RenderFont font, DateTime utc, Color col, string label, int labelRow)
        {
            var x = XForTime(utc);
            var reg = ChartInfo?.PriceChartContainer?.Region ?? ChartInfo.Region;
            if (x == null || x < reg.Left || x > reg.Right) return false;
            ctx.DrawLine(new RenderPen(Color.FromArgb(220, col), 2), x.Value, reg.Top, x.Value, Position == BarPosition.Bottom ? _bar.Top : reg.Bottom);
            var sz = ctx.MeasureString(label, font);
            var ly = reg.Top + 4 + labelRow * (sz.Height + 4);
            var lr = new Rectangle(Math.Min(x.Value + 3, reg.Right - sz.Width - 8), ly, sz.Width + 6, sz.Height + 2);
            ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), lr);
            ctx.FillRectangle(col, new Rectangle(lr.X, lr.Y, 2, lr.Height));
            ctx.DrawString(label, font, TextColor, lr.X + 4, lr.Y + 1);
            return true;
        }

        // One line per news release (same list as the hover box), coloured by impact folder.
        private void DrawNewsLines(RenderContext ctx, RenderFont font, DateTime now)
        {
            // A vertical line at every release this week that is on the chart (past ones too, e.g. Friday's NFP),
            // labels staggered over 4 rows; upcoming ones are drawn solid, past ones the same colour.
            var all = _news ?? new List<NewsEvent>();
            var row = 0; var anyUpcomingShown = false;
            foreach (var g in all.GroupBy(e => e.Utc).OrderBy(g => g.Key))
            {
                var ny = TimeZoneInfo.ConvertTimeFromUtc(g.Key, NyTz);
                var titles = string.Join(", ", g.Select(e => e.Title).Take(2)) + (g.Count() > 2 ? $" +{g.Count() - 2}" : "");
                var label = (ny.Date == TimeZoneInfo.ConvertTimeFromUtc(now, NyTz).Date ? "" : ny.ToString("ddd ", Inv)) + $"{ny:h:mm} {titles}";
                if (TimeLine(ctx, font, g.Key, ImpactColor(TopImpact(g.ToList())), label, row % 4))
                {
                    row++;
                    if (g.Key >= now.AddMinutes(-2)) anyUpcomingShown = true;
                }
            }
            if (anyUpcomingShown) return;
            // Say where the next one is when it isn't on screen.
            var next = all.FirstOrDefault(e => e.Utc >= now.AddMinutes(-2));
            var reg = ChartInfo?.PriceChartContainer?.Region ?? ChartInfo.Region;
            string msg;
            if (next != null)
            {
                var nny = TimeZoneInfo.ConvertTimeFromUtc(next.Utc, NyTz);
                msg = $"Next news {nny:ddd h:mm} NY: {next.Title} (off chart)";
            }
            else msg = _newsFailed ? "News feed unavailable" : "No more news this week (next week's list isn't out yet)";
            var sz = ctx.MeasureString(msg, font);
            var lr = new Rectangle(reg.Right - sz.Width - 14, reg.Top + 4 + 4 * (sz.Height + 4), sz.Width + 6, sz.Height + 2);
            ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), lr);
            ctx.DrawString(msg, font, DimColor, lr.X + 4, lr.Y + 1);
        }

        // Next open and close of a session (today's if still ahead, else the next weekday's).
        private void DrawSessionLines(RenderContext ctx, RenderFont font, DateTime now, TimeZoneInfo tz, int oh, int om, int ch, int cm, string name)
        {
            // Latest session that has opened (today's, else the last weekday's) and the next one;
            // whichever is on the chart gets drawn (the next one is often past the right edge, e.g. weekends).
            var local = TimeZoneInfo.ConvertTimeFromUtc(now, tz);
            DateTime U(DateTime l) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(l, DateTimeKind.Unspecified), tz);
            bool Weekday(DateTime d) => d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday;
            var last = local.Date;
            while (!Weekday(last) || local < last.AddHours(oh).AddMinutes(om)) last = last.AddDays(-1);
            var next = last.AddDays(1);
            while (!Weekday(next)) next = next.AddDays(1);
            var any = false;
            foreach (var d in new[] { last, next })
            {
                var o = d.AddHours(oh).AddMinutes(om); var c = d.AddHours(ch).AddMinutes(cm);
                var tag = d == last ? "" : $" {d:ddd}";
                any |= TimeLine(ctx, font, U(o), GoodColor, $"{name} open{tag}", 0);
                any |= TimeLine(ctx, font, U(c), BadColor, $"{name} close{tag}", 1);
            }
            if (!any)
            {
                // Nothing on screen: say where it is.
                var reg = ChartInfo?.PriceChartContainer?.Region ?? ChartInfo.Region;
                var msg = $"{name} open {next:ddd} {oh}:{om:00} / close {ch}:{cm:00} (off chart)";
                var sz = ctx.MeasureString(msg, font);
                var lr = new Rectangle(reg.Right - sz.Width - 14, reg.Top + 4, sz.Width + 6, sz.Height + 2);
                ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), lr);
                ctx.DrawString(msg, font, DimColor, lr.X + 4, lr.Y + 1);
            }
        }

        #endregion

        // Account line (2026-12-03 layout): left end = liquidation floor, right end = account size + "Right end".
        // Today's starting balance is the zero mark; equity left of it fills red, right of it blue.
        // Small red square = daily loss limit, small blue square = daily profit target (both from today's start).
        private readonly List<(Rectangle r, string[] lines)> _markTips = new List<(Rectangle, string[])>();
        private int HoverMark() { for (var i = _markTips.Count - 1; i >= 0; i--) if (_markTips[i].r.Contains(_mouse)) return i; return -1; }
        private void DrawProgressLine(RenderContext ctx, Snap s, int y, int h)
        {
            if (!s.Floor.HasValue || !s.AccountSize.HasValue) return;
            var lo = s.Floor.Value;
            var hi = s.AccountSize.Value + ProgressRightGain;
            if (hi <= lo) return;
            var start = s.Balance - s.DayClosed;
            // Two scales: left of the split (between the DLL and DPT chips) runs liquidation -> today's start,
            // right of it runs today's start -> right end. Without the chips the split is proportional.
            var L = _bar.Left; var R = _bar.Right;
            var split = _splitX > L && _splitX < R ? _splitX : L + (int)Math.Round(_bar.Width * (double)Math.Max(0, Math.Min(1, (start - lo) / (hi - lo))));
            int X(decimal v)
            {
                if (v <= start) return start <= lo ? split : L + (int)Math.Round((split - L) * (double)Math.Max(0, (v - lo) / (start - lo)));
                return hi <= start ? split : split + (int)Math.Round((R - split) * (double)Math.Min(1, (v - start) / (hi - start)));
            }

            var t = ProgressT;
            var ly = Position == BarPosition.Bottom ? y - t : y + h;   // just outside the bar, on the chart side
            ctx.FillRectangle(Color.FromArgb(255, 30, 32, 38), new Rectangle(_bar.Left, ly, _bar.Width, t));

            var x0 = X(start); var xe = X(s.Equity);
            if (xe != x0)
            {
                var up = xe > x0;
                var col = up ? ProfitColor : BadColor;
                FillRound(ctx, new Rectangle(Math.Min(x0, xe), ly, Math.Abs(xe - x0), t), 0, Shade(col, 0.2), col);
            }

            // Markers: a little taller than the line, centred on it; shape per setting.
            var sq = MarkerSize > 0 ? MarkerSize : t + 4;
            void Mark(int mx, Color c, MarkerShape shape, params string[] tip)
            {
                if (tip.Length > 0) { var hh = Math.Max(t + 12, sq + 6); _markTips.Add((new Rectangle(mx - sq / 2 - 3, ly + t / 2 - hh / 2, sq + 6, hh), tip)); }
                var cy = ly + t / 2; var r = sq / 2;
                var dark = Color.FromArgb(255, 10, 10, 12);
                switch (shape)
                {
                    case MarkerShape.Circle:
                        ctx.FillEllipse(dark, new Rectangle(mx - r - 1, cy - r - 1, sq + 2, sq + 2));
                        ctx.FillEllipse(c, new Rectangle(mx - r, cy - r, sq, sq));
                        break;
                    case MarkerShape.Diamond:
                        r += 1;
                        ctx.FillPolygon(dark, new[] { new Point(mx, cy - r - 1), new Point(mx + r + 1, cy), new Point(mx, cy + r + 1), new Point(mx - r - 1, cy) });
                        ctx.FillPolygon(c, new[] { new Point(mx, cy - r), new Point(mx + r, cy), new Point(mx, cy + r), new Point(mx - r, cy) });
                        break;
                    case MarkerShape.TriangleUp:
                        r += 1;
                        ctx.FillPolygon(dark, new[] { new Point(mx, cy - r - 2), new Point(mx + r + 2, cy + r + 1), new Point(mx - r - 2, cy + r + 1) });
                        ctx.FillPolygon(c, new[] { new Point(mx, cy - r), new Point(mx + r, cy + r), new Point(mx - r, cy + r) });
                        break;
                    case MarkerShape.TriangleDown:
                        r += 1;
                        ctx.FillPolygon(dark, new[] { new Point(mx, cy + r + 2), new Point(mx + r + 2, cy - r - 1), new Point(mx - r - 2, cy - r - 1) });
                        ctx.FillPolygon(c, new[] { new Point(mx, cy + r), new Point(mx + r, cy - r), new Point(mx - r, cy - r) });
                        break;
                    case MarkerShape.Tick:
                        var tw = Math.Max(2, sq / 4);
                        ctx.FillRectangle(dark, new Rectangle(mx - tw / 2 - 1, cy - r - 3, tw + 2, sq + 6));
                        ctx.FillRectangle(c, new Rectangle(mx - tw / 2, cy - r - 2, tw, sq + 4));
                        break;
                    default:
                        var rr = new Rectangle(mx - r, cy - r, sq, sq);
                        ctx.FillRectangle(dark, new Rectangle(rr.X - 1, rr.Y - 1, rr.Width + 2, rr.Height + 2));
                        ctx.FillRectangle(c, rr);
                        break;
                }
            }
            var eq = s.Equity;
            if (ShowEndTicks)
            {
                Mark(Math.Max(L + 1, X(lo)), BadColor, MaxLossShape, $"Max loss (liquidation) {Money(lo)}", $"{Money(eq - lo)} away");
                Mark(Math.Min(R - 2, X(hi)), ProfitColor, PassShape, $"Pass {Money(hi)}  (size + {Money(ProgressRightGain)})", hi > eq ? $"{Money(hi - eq)} to go" : "PASSED");
            }
            if (ShowLowWater && s.LowWater < 0) Mark(X(start + s.LowWater), LowWaterColor, LowWaterShape, $"Low water {Money(s.LowWater, true)}  (worst today)", $"balance {Money(start + s.LowWater)}");
            if (ShowHighWater && s.HighWater > 0) Mark(X(start + s.HighWater), HighWaterColor, HighWaterShape, $"High water {Money(s.HighWater, true)}  (best today)", $"balance {Money(start + s.HighWater)}", s.DayPnl < s.HighWater ? $"{Money(s.HighWater - s.DayPnl)} off the high" : "at the high");
            if (s.DailyLoss.HasValue) Mark(X(start - s.DailyLoss.Value), BadColor, DllShape, $"Daily loss limit -{Money(s.DailyLoss.Value)}", $"balance {Money(start - s.DailyLoss.Value)}", $"{Money(Math.Max(0, s.DailyLoss.Value + s.DayPnl))} left");
            if (s.DayTarget.HasValue) Mark(X(start + s.DayTarget.Value), ProfitColor, DptShape, $"Daily profit target {Money(s.DayTarget.Value, true)}", $"balance {Money(start + s.DayTarget.Value)}", s.DayPnl >= s.DayTarget.Value ? "HIT" : $"{Money(s.DayTarget.Value - s.DayPnl)} to go");
            // Zero mark: today's starting balance.
            _markTips.Add((new Rectangle(x0 - 4, ly - 6, 9, t + 12), new[] { $"Today's start {Money(start)}", $"now {Money(s.DayPnl, true)}" }));
            ctx.FillRectangle(Color.FromArgb(255, 235, 235, 235), new Rectangle(x0, ly - 2, 2, t + 4));
        }

        private static readonly string[] ImpactRank = { "Low", "Medium", "High" };
        private static string TopImpact(List<NewsEvent> ev) => ev.OrderByDescending(e => Array.IndexOf(ImpactRank, e.Impact)).First().Impact;
        private Color ImpactColor(string impact) =>
            impact == "High" ? Color.FromArgb(255, 235, 60, 60) : impact == "Medium" ? Color.FromArgb(255, 245, 145, 40) : Color.FromArgb(255, 235, 215, 60);

        // All events at the next release time (several often drop together, e.g. 8:30).
        private List<NewsEvent> NextNewsSlot(DateTime now)
        {
            var all = _news;
            var next = all?.FirstOrDefault(e => e.Utc >= now.AddMinutes(-2));
            return next == null ? new List<NewsEvent>() : all.Where(e => e.Utc == next.Utc).ToList();
        }

        // Hover list: the rest of today's (NY) events, then tomorrow's if today is done; one colour per folder.
        private void DrawNewsTip(RenderContext ctx, RenderFont font, DateTime now)
        {
            var all = _news ?? new List<NewsEvent>();
            var up = all.Where(e => e.Utc >= now.AddMinutes(-2)).ToList();
            var lines = new List<(string t, Color c)>();
            if (up.Count == 0) lines.Add((_newsFailed ? "News feed unavailable" : "No more news this week", DimColor));
            else
            {
                var day = TimeZoneInfo.ConvertTimeFromUtc(up[0].Utc, NyTz).Date;
                var nyToday = TimeZoneInfo.ConvertTimeFromUtc(now, NyTz).Date;
                lines.Add((day == nyToday ? "News today (NY time)" : $"Next news {day:ddd MMM d} (NY time)", TextColor));
                foreach (var e in up.Where(e => TimeZoneInfo.ConvertTimeFromUtc(e.Utc, NyTz).Date == day).Take(14))
                {
                    var ny = TimeZoneInfo.ConvertTimeFromUtc(e.Utc, NyTz);
                    var u = e.Utc - now;
                    lines.Add(($"{ny:h:mm tt}  {e.Country}  {e.Title}  ({(u <= TimeSpan.Zero ? "now" : Fmt(u))})", ImpactColor(e.Impact)));
                }
            }
            int w = 0, lh = 0;
            foreach (var l in lines) { var sz = ctx.MeasureString(l.t, font); w = Math.Max(w, sz.Width); lh = Math.Max(lh, sz.Height); }
            var bh = lines.Count * (lh + 3) + 8;
            var by = Position == BarPosition.Bottom ? _bar.Top - bh - 4 : _bar.Bottom + 4;
            var r = new Rectangle(Math.Max(_bar.Left + 2, Math.Min(_newsRect.X, _bar.Right - w - 14)), by, w + 12, bh);
            ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), r);
            ctx.DrawRectangle(new RenderPen(Color.FromArgb(160, 160, 160, 170), 1), r);
            for (var i = 0; i < lines.Count; i++) ctx.DrawString(lines[i].t, font, lines[i].c, r.X + 6, r.Y + 4 + i * (lh + 3));
        }

        private void DrawBox(RenderContext ctx, RenderFont font, List<string> lines, int x, bool above, int gap = 0)
        {
            int w = 0, lh = 0;
            foreach (var l in lines) { var sz = ctx.MeasureString(l, font); w = Math.Max(w, sz.Width); lh = Math.Max(lh, sz.Height); }
            var bh = lines.Count * (lh + 3) + 8;
            var by = above ? _bar.Top - bh - 4 - gap : _bar.Bottom + 4 + gap;
            var r = new Rectangle(Math.Min(x, _bar.Right - w - 14), by, w + 12, bh);
            ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), r);
            ctx.DrawRectangle(new RenderPen(Color.FromArgb(160, 160, 160, 170), 1), r);
            for (var i = 0; i < lines.Count; i++)
                ctx.DrawString(lines[i], font, i == 0 ? TextColor : DimColor, r.X + 6, r.Y + 4 + i * (lh + 3));
        }

        #endregion

        #region Account pop-up

        private bool _popupOpen;
        private int _focus = -1;
        private const int NFields = 5;
        private readonly string[] _fieldText = new string[NFields];
        private static readonly string[] FieldNames = { "Account size $", "Max drawdown $", "Daily loss limit $", "Daily profit target $", "Consistency rule %" };
        private readonly List<(Rectangle r, string id)> _popupHits = new List<(Rectangle, string)>();
        private Rectangle _popupRect;

        private void OpenPopup()
        {
            var acct = _snap.Account;
            var p = ProfileFor(acct, out _);
            var vals = new[] { p.AccountSize, p.MaxDrawdown, p.DailyLoss, p.DailyTarget > 0 ? p.DailyTarget : p.ProfitTarget, p.ConsistencyPct };
            for (var i = 0; i < NFields; i++) _fieldText[i] = vals[i] > 0 ? vals[i].ToString("0.##", Inv) : "";
            _focus = 0;
            _popupOpen = true;
        }

        private void SavePopup()
        {
            var acct = _snap.Account;
            if (string.IsNullOrEmpty(acct)) { _popupOpen = false; return; }
            decimal V(int i) => decimal.TryParse(_fieldText[i], NumberStyles.Number, Inv, out var d) ? d : 0;
            var p = new Profile { AccountSize = V(0), MaxDrawdown = V(1), DailyLoss = V(2), ProfitTarget = V(3), ConsistencyPct = V(4), DailyTarget = 0 };   // one target field (2026-12-03): ProfitTarget = daily target
            _store.Accounts[acct] = p;
            var firm = DetectFirm(acct).key;
            if (firm != "OTHER") _store.Firms[firm] = p;  // template for other accounts of this firm
            SaveStore();
            _popupOpen = false;
            _statsDirty = true;
        }

        private void DrawPopup(RenderContext ctx, RenderFont font, Snap s)
        {
            _popupHits.Clear();
            // Everything measured from the font so nothing overlaps at any font size.
            var th = ctx.MeasureString("Ag", font).Height;
            var lh = th + 10;                                   // row pitch
            var fh = th + 6;                                    // input box height
            const int pad = 10, gap = 12;
            var title = $"{s.Account}  {s.FirmLabel}";
            var hint = s.LimitSrc.StartsWith("auto") ? "Grey = read from the broker; leave blank to use it." : "Type numbers. Tab = next, Enter = save, Esc = close.";
            var labelW = FieldNames.Max(n => ctx.MeasureString(n, font).Width);
            var boxW = Math.Max(110, ctx.MeasureString("000000000.00|", font).Width + 10);
            var w = Math.Max(pad + labelW + gap + boxW + pad,
                    Math.Max(ctx.MeasureString(title, font).Width, ctx.MeasureString(hint, font).Width) + 2 * pad);
            var headH = 6 + th + 4 + th + 10;
            var bh = headH + NFields * lh + fh + 14;
            var x = Math.Max(_bar.Left + 4, Math.Min(_acctRect.X, _bar.Right - w - 4));
            var y = Position == BarPosition.Bottom ? _bar.Top - bh - 4 : _bar.Bottom + 4;
            _popupRect = new Rectangle(x, y, w, bh);
            ctx.FillRectangle(Color.FromArgb(255, 20, 21, 27), _popupRect);
            ctx.DrawRectangle(new RenderPen(Color.FromArgb(200, 160, 160, 170), 1), _popupRect);
            ctx.DrawString(title, font, TextColor, x + pad, y + 6);
            ctx.DrawString(hint, font, DimColor, x + pad, y + 6 + th + 4);

            var fy = y + headH;
            var fx = x + pad + labelW + gap;
            for (var i = 0; i < NFields; i++)
            {
                ctx.DrawString(FieldNames[i], font, DimColor, x + pad, fy + (fh - th) / 2);
                var fr = new Rectangle(fx, fy, boxW, fh);
                ctx.FillRectangle(Color.FromArgb(255, 32, 34, 42), fr);
                ctx.DrawRectangle(new RenderPen(_focus == i ? WarnColor : Color.FromArgb(120, 140, 140, 150), 1), fr);
                var caret = _focus == i && DateTime.UtcNow.Millisecond < 500 ? "|" : "";
                ctx.DrawString((_fieldText[i] ?? "") + caret, font, TextColor, fr.X + 5, fr.Y + (fh - th) / 2);
                if (string.IsNullOrEmpty(_fieldText[i]) && s.Auto[i].HasValue)   // broker value: used unless you type one
                    ctx.DrawString($"{s.Auto[i].Value.ToString("N0", Inv)}  auto", font, DimColor, fr.X + 5 + ctx.MeasureString(caret == "" ? "" : "|", font).Width, fr.Y + (fh - th) / 2);
                _popupHits.Add((fr, "f" + i));
                fy += lh;
            }
            var bx = x + pad;
            foreach (var (id, label) in new[] { ("save", "Save"), ("close", "Cancel"), ("clear", "Clear account") })
            {
                var bw = ctx.MeasureString(label, font).Width + 16;
                var br = new Rectangle(bx, fy + 4, bw, fh);
                ctx.FillRectangle(Color.FromArgb(id == "save" ? 120 : 50, id == "save" ? GoodColor : DimColor), br);
                ctx.DrawRectangle(new RenderPen(Color.FromArgb(160, 160, 160, 170), 1), br);
                ctx.DrawString(label, font, TextColor, br.X + 8, br.Y + (fh - th) / 2);
                _popupHits.Add((br, id));
                bx += bw + 8;
            }
        }

        public override bool ProcessKeyDown(Avalonia.Input.KeyEventArgs e)
        {
            if (_trailPopupOpen) return TrailKeyDown(e) || base.ProcessKeyDown(e);
            if (!_popupOpen || _focus < 0) return base.ProcessKeyDown(e);
            var k = e.Key;
            string ch = null;
            if (k >= AvKey.D0 && k <= AvKey.D9) ch = ((int)(k - AvKey.D0)).ToString(Inv);
            else if (k >= AvKey.NumPad0 && k <= AvKey.NumPad9) ch = ((int)(k - AvKey.NumPad0)).ToString(Inv);
            else if (k == AvKey.OemPeriod || k == AvKey.Decimal) ch = ".";
            if (ch != null)
            {
                var t = _fieldText[_focus] ?? "";
                if (!(ch == "." && t.Contains('.')) && t.Length < 12) _fieldText[_focus] = t + ch;
            }
            else if (k == AvKey.Back) { var t = _fieldText[_focus] ?? ""; if (t.Length > 0) _fieldText[_focus] = t.Substring(0, t.Length - 1); }
            else if (k == AvKey.Tab || k == AvKey.Down) _focus = (_focus + 1) % NFields;
            else if (k == AvKey.Up) _focus = (_focus + NFields - 1) % NFields;
            else if (k == AvKey.Enter) SavePopup();
            else if (k == AvKey.Escape) _popupOpen = false;
            else return base.ProcessKeyDown(e);
            e.Handled = true;
            try { RedrawChart(); } catch { }
            return true;
        }

        #endregion

        #region Mouse / buttons

        private bool _optWas;

        public override bool ProcessMouseMove(RenderControlMouseEventArgs e)
        {
            var was = _discRect.Contains(_mouse) || _newsRect.Contains(_mouse) || _feedRect.Contains(_mouse) || _clockPrev.Contains(_mouse) || _wlPrev.Contains(_mouse) || _nyRect.Contains(_mouse) || _ldnRect.Contains(_mouse);
            var wasBtn = HoverButton(); var wasTip = HoverTip(); var wasMark = HoverMark();
            _mouse = new Point(e.X, e.Y);
            if (RiskLineMouseMove(e)) return true;
            var opt = (TickerHoverNeedsOption || HoverSwapNeedsOption) && _bar.Contains(_mouse) && OptionHeld();
            if (opt != _optWas) { _optWas = opt; try { RedrawChart(); } catch { } }
            if (was != (_discRect.Contains(_mouse) || _newsRect.Contains(_mouse) || _feedRect.Contains(_mouse) || _clockPrev.Contains(_mouse) || _wlPrev.Contains(_mouse) || _nyRect.Contains(_mouse) || _ldnRect.Contains(_mouse)) || wasBtn != HoverButton() || wasTip != HoverTip() || wasMark != HoverMark()) { try { RedrawChart(); } catch { } }
            return base.ProcessMouseMove(e);
        }

        public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
        {
            if (e.Button != RenderControlMouseButtons.Left) return base.ProcessMouseDown(e);
            var pt = new Point(e.X, e.Y);

            if (_trailPopupOpen && TrailMouseDown(pt)) return true;
            if (!_popupOpen && RiskLineMouseDown(e)) return true;

            if (_popupOpen)
            {
                foreach (var (r, id) in _popupHits)
                {
                    if (!r.Contains(pt)) continue;
                    if (id.StartsWith("f")) _focus = id[1] - '0';
                    else if (id == "save") SavePopup();
                    else if (id == "close") _popupOpen = false;
                    else if (id == "clear")
                    {
                        _store.Accounts.Remove(_snap.Account);
                        SaveStore();
                        _popupOpen = false;
                        _statsDirty = true;
                    }
                    try { RedrawChart(); } catch { }
                    return true;
                }
                if (_popupRect.Contains(pt)) return true;
                _popupOpen = false;  // click elsewhere closes it, and still reaches the chart
                try { RedrawChart(); } catch { }
            }

            if (!_bar.Contains(pt)) return base.ProcessMouseDown(e);

            if ((ShowAccount && _acctRect.Contains(pt)) || _riskRect.Contains(pt)) { OpenPopup(); try { RedrawChart(); } catch { } return true; }

            foreach (var (r, id) in _buttons)
            {
                if (!r.Contains(pt)) continue;
                if (id == "trail") { _popupOpen = false; OpenTrailPopup(); try { RedrawChart(); } catch { } return true; }
                var now = DateTime.UtcNow;
                if (ButtonClick == ClickMode.Single || (_armed == id && (now - _armedAt).TotalMilliseconds < 400))
                {
                    _armed = null;
                    RunButton(id);
                }
                else { _armed = id; _armedAt = now; }
                try { RedrawChart(); } catch { }
                return true;
            }
            return true; // swallow clicks on the bar
        }

        private static bool IsLive(Order o) => o != null && !o.Canceled && o.State != OrderStates.Done && o.State != OrderStates.Failed;

        private bool Mine(Order o)
        {
            var tm = TradingManager;
            return tm?.Portfolio != null && o.AccountID == tm.Portfolio.AccountID &&
                   (tm.Security == null || o.SecurityId == tm.Security.SecurityId);
        }

        // Flatten = cancel this account's working orders on this instrument, then close the position.
        internal void RunButtonPublic(string id) => RunButton(id);

        private void RunButton(string id)
        {
            var tm = TradingManager;
            if (tm == null) return;
            try
            {
                if (id == "flat") EndTrailAndCancel("Trail ended: flattened, trail stop cancelled");   // first, so it can't re-place a stop
                if (id == "flat" || id == "cancel")
                    foreach (var o in tm.Orders?.Where(o => IsLive(o) && Mine(o)).ToList() ?? new List<Order>())
                        _ = tm.CancelOrderAsync(o, false, true);
                if (id == "flat" && tm.Position != null && tm.Position.Volume != 0)
                    _ = tm.ClosePositionAsync(tm.Position, false, true);
                if (id == "scale") ScaleOut();
                if (id == "be" && tm.Position != null && tm.Position.Volume != 0)
                    _ = tm.SetBreakeven();
            }
            catch { /* order layer refused; ATAS shows its own error */ }
        }

        #endregion
    }
}
