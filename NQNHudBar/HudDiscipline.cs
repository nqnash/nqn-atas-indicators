// Discipline score v2 (2026-12-03 spec). Scoring changed 2026-12-07: per trade (each trade 100 minus 2x its
// penalties, day = average of trades + bonuses), see DisciplineRules.ScoreDay. Penalty points below are per event.
//   Heavy -20: add to a losing trade · stop moved further away / no stop · trading past the loss limit
//   Medium -10: re-entry in the cooldown · sizing up after a loss · new entry in the news window
//   Light -5: each trade over the daily count
//   Bonus: +10 stopped at daily target / profit lock · up to +10 red day stopped short of the loss limit
// Trade-based rules are re-derived from today's trades on every refresh. Stop rules need live watching,
// so those events are kept in a per-day file. Every event goes to ATAS/NQN/Discipline/<account>/<date>.json
// (time, rule, points, trade) for RoninFlow.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ATAS.DataFeedsCore;
using OFT.Attributes;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        #region Settings - Discipline

        private const string DG = "Discipline";

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "News window: minutes before", GroupName = "Discipline", Order = 30, Description = "A NEW entry this long before a release costs 10 points.")][Range(0, 60)]
        public decimal NewsBeforeMinutes { get; set; } = 5;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "News window: minutes after", GroupName = "Discipline", Order = 40)][Range(0, 60)]
        public decimal NewsAfterMinutes { get; set; } = 1;

        // Planned-hours rule removed 2026-12-06 at the user's request; property kept hidden so saved templates still load.
        [Browsable(false)]
        public string PlannedHours { get; set; } = "";

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "No-stop grace (sec)", GroupName = "Discipline", Order = 50, Description = "A position with no stop for longer than this costs 20 points, once per trade.")][Range(1, 600)]
        public int NoStopGraceSeconds { get; set; } = 60;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Day ends at (NY hour)", GroupName = "Discipline", Order = 60, Description = "After this, a red day stopped short of the loss limit earns its bonus.")][Range(0, 23)]
        public int DayEndHourNy { get; set; } = 16;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Show limits debug line", GroupName = "Account", Order = 90, Description = "Thin line over the bar showing which values the HUD read and where from.")]
        public bool ShowLimitsDebug { get; set; } = false;

        #endregion

        private static readonly string DiscDir = Path.Combine(Dir, "Discipline");

        // Live (watched) events for the current account + day, persisted in the day file.
        private readonly List<DiscEvent> _liveEvents = new List<DiscEvent>();
        private string _liveKey;                       // account|day
        private string _lastWritten;

        // Position watch state.
        private int _watchDir;                         // 0 flat, +1 long, -1 short
        private DateTime _watchSince, _noStopSince;
        private decimal? _lastStop;
        private readonly Dictionary<Order, decimal> _stopPrices = new Dictionary<Order, decimal>();
        private bool _flaggedNoStop;
        private DateTime _lastAwayFlag;
        private int _watchTradeNo;

        private sealed class DayFile
        {
            public string Account { get; set; }
            public string Date { get; set; }
            public int Score { get; set; }
            public string Scoring { get; set; } = "per-trade";
            public int Clean { get; set; }
            public List<int> TradeScores { get; set; } = new List<int>();
            public decimal DayPnl { get; set; }
            public decimal DayClosed { get; set; }
            public int Trades { get; set; }
            public bool ProfitLockCalled { get; set; }
            public decimal? ProfitLockFloor { get; set; }
            public string Updated { get; set; }
            public List<EvRow> Events { get; set; } = new List<EvRow>();
            public List<EvRow> Live { get; set; } = new List<EvRow>();
        }

        private sealed class EvRow
        {
            public string Utc { get; set; }
            public string NyTime { get; set; }
            public string Rule { get; set; }
            public string Level { get; set; }
            public int Points { get; set; }
            public int Trade { get; set; }
            public string Note { get; set; }
        }

        private static EvRow Row(DiscEvent e) => new EvRow
        {
            Utc = e.Utc.ToString("o", Inv),
            NyTime = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Utc, DateTimeKind.Utc), NyTz).ToString("yyyy-MM-dd HH:mm:ss", Inv),
            Rule = e.Rule, Level = e.Level, Points = e.Points, Trade = e.Trade, Note = e.Note
        };

        private static DiscEvent FromRow(EvRow r) => new DiscEvent
        {
            Utc = DateTime.TryParse(r.Utc, Inv, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.UtcNow,
            Rule = r.Rule, Level = r.Level, Points = r.Points, Trade = r.Trade, Note = r.Note
        };

        private string DayFilePath(string acct, DateTime day)
        {
            var a = string.Concat((acct ?? "none").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return Path.Combine(DiscDir, a, day.ToString("yyyy-MM-dd", Inv) + ".json");
        }

        /// <summary>Switch the live-event list (and profit-lock state) to this account + trading day.</summary>
        private void EnsureDayState(string acct, DateTime day)
        {
            var key = acct + "|" + day.ToString("yyyy-MM-dd", Inv);
            if (key == _liveKey) return;
            _liveKey = key;
            _lastWritten = null;
            lock (_liveEvents)
            {
                _liveEvents.Clear();
                _lockCalled = false; _lockCalledAt = DateTime.MinValue;
                try
                {
                    var p = DayFilePath(acct, day);
                    if (File.Exists(p))
                    {
                        var f = JsonSerializer.Deserialize<DayFile>(File.ReadAllText(p));
                        if (f?.Live != null) _liveEvents.AddRange(f.Live.Select(FromRow));
                        _lockCalled = f?.ProfitLockCalled ?? false;
                    }
                }
                catch { /* damaged file: start clean */ }
            }
            _watchDir = 0;
        }

        private static TimeSpan? ParseHm(string t) =>
            TimeSpan.TryParseExact((t ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, Inv, out var v) ? v : (TimeSpan?)null;

        private void EvaluateDiscipline(Snap s, DateTime now)
        {
            var day = TradingDay(now);
            EnsureDayState(s.Account, day);


            var set = new DisciplineSettings
            {
                CooldownMinutes = CooldownMinutes,
                MaxTradesPerDay = RmTradesLimit(s.Account) ?? MaxTradesPerDay,
                NewsBeforeMin = (double)NewsBeforeMinutes,
                NewsAfterMin = (double)NewsAfterMinutes,
                DailyLossLimit = s.DailyLoss ?? 0,
                DailyTarget = s.DayTarget ?? 0,
                UnusedTradePts = 2, UnusedTradeCap = 10,
                PrepDone = PrepDoneFor(day)
            };
            var news = (_news ?? new List<NewsEvent>()).Where(n => TradingDay(n.Utc) == day).Select(n => n.Utc).Distinct().ToList();
            var nyNow = TimeZoneInfo.ConvertTimeFromUtc(now, NyTz);
            var dayOver = _lockCalled || (nyNow.Hour >= DayEndHourNy && nyNow.Hour < 18);
            List<DiscEvent> live;
            lock (_liveEvents) live = _liveEvents.ToList();

            var ev = DisciplineRules.Evaluate(s.Today, set, news,
                t => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), NyTz).TimeOfDay,
                dayOver, _lockCalled, s.Today.Sum(t => t.Pnl), live);
            s.DiscEvents = ev;
            var sc = DisciplineRules.ScoreDay(ev, s.Today.Count);
            s.Discipline = sc.Score; s.DiscClean = sc.Clean; s.DiscTrades = sc.Trades;
            s.DisciplineNotes = ev.Select(e => $"{(e.Points > 0 ? "+" : "")}{e.Points} {e.Note}").ToList();
            WriteDayFile(s, day, ev, live);
        }

        // ── Pre-session prep from the Dead Short journal (Diary → pre-session checklist), re-read only when the file changes ──
        private static readonly string JournalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "RoninFlow", "data", "journal.json");
        private DateTime _journalMtime;
        private HashSet<string> _prepDays = new HashSet<string>();

        private bool PrepDoneFor(DateTime day)
        {
            try
            {
                var fi = new FileInfo(JournalPath);
                if (!fi.Exists) return false;
                if (fi.LastWriteTimeUtc != _journalMtime)
                {
                    _journalMtime = fi.LastWriteTimeUtc;
                    _prepDays = DisciplineRules.ReadPrepDays(File.ReadAllBytes(JournalPath));
                }
                return _prepDays.Contains(day.ToString("yyyy-MM-dd", Inv));
            }
            catch { return false; }
        }

        private static readonly JsonSerializerOptions IndentedJson = new JsonSerializerOptions { WriteIndented = true };   // reused: building options each write cost ~170 ms of reflection

        private void WriteDayFile(Snap s, DateTime day, List<DiscEvent> ev, List<DiscEvent> live)
        {
            try
            {
                var f = new DayFile
                {
                    Account = s.Account,
                    Date = day.ToString("yyyy-MM-dd", Inv),
                    Score = s.Discipline,
                    Clean = s.DiscClean,
                    TradeScores = DisciplineRules.ScoreDay(ev, s.Today.Count).TradeScores.ToList(),
                    DayPnl = s.DayPnl == 0 ? s.Today.Sum(t => t.Pnl) : s.DayPnl,
                    DayClosed = s.Today.Sum(t => t.Pnl),
                    Trades = s.Today.Count,
                    ProfitLockCalled = _lockCalled,
                    ProfitLockFloor = _lockFloor,
                    Events = ev.Select(Row).ToList(),
                    Live = live.Select(Row).ToList()
                };
                // Only write when something other than the timestamp changed.
                var body = JsonSerializer.Serialize(f);
                if (body == _lastWritten) return;
                _lastWritten = body;
                f.Updated = DateTime.UtcNow.ToString("o", Inv);
                var p = DayFilePath(s.Account, day);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                var tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(f, IndentedJson));
                File.Move(tmp, p, true);
            }
            catch { /* disk issue: try again next refresh */ }
        }

        private void AddLive(DiscEvent e)
        {
            lock (_liveEvents) _liveEvents.Add(e);
            _statsDirty = true;   // re-score and write the file on the next tick
        }

        private static bool IsStopOrder(Order o) => o.Type == OrderTypes.Stop || o.Type.ToString() == "StopLimit";

        /// <summary>Stop price protecting the open position (closest to price), or null if none is working.</summary>
        private decimal? CurrentStopPrice(int dir)
        {
            var tm = TradingManager;
            var exit = dir > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            var stops = tm?.Orders?.Where(o => IsLive(o) && Mine(o) && IsStopOrder(o) && o.Direction == exit).Select(o => o.TriggerPrice).ToList();
            if (stops == null || stops.Count == 0) return null;
            return dir > 0 ? stops.Max() : stops.Min();
        }

        /// <summary>Watches the open position for "no stop" and "stop moved further away" (each -20).</summary>
        private void DisciplineLiveTick(DateTime now)
        {
            var tm = TradingManager;
            var acct = tm?.Portfolio?.AccountID;
            if (tm == null || string.IsNullOrEmpty(acct)) return;
            EnsureDayState(acct, TradingDay(now));
            var vol = tm.Position?.Volume ?? 0;
            var dir = Math.Sign(vol);
            if (dir == 0) { _watchDir = 0; return; }

            if (dir != _watchDir)
            {
                _watchDir = dir; _watchSince = now; _noStopSince = now;
                _lastStop = null; _flaggedNoStop = false; _lastAwayFlag = DateTime.MinValue; _stopPrices.Clear();
                _watchTradeNo = _snap.Today.Count + 1;
            }

            var stop = CurrentStopPrice(dir);
            if (stop == null)
            {
                if (_lastStop != null) _noStopSince = now;   // stop just disappeared
                _lastStop = null;
                if (!_flaggedNoStop && (now - _noStopSince).TotalSeconds >= NoStopGraceSeconds)
                {
                    _flaggedNoStop = true;
                    AddLive(new DiscEvent { Utc = now, Rule = "no_stop", Level = "Heavy", Points = DisciplineRules.Heavy, Trade = _watchTradeNo, Note = $"no stop for {NoStopGraceSeconds}s" });
                }
                return;
            }

            // "Stop moved away" = the SAME stop order was modified to a worse price. Watching the closest stop
            // gave false hits when a tighter stop on part of the position was filled or cancelled.
            var tick = tm.Security?.TickSize ?? 0.25m;
            var exit = dir > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            var live = tm.Orders?.Where(o => IsLive(o) && Mine(o) && IsStopOrder(o) && o.Direction == exit).ToList() ?? new List<Order>();
            foreach (var o in live)
            {
                if (_stopPrices.TryGetValue(o, out var prev) && (o.TriggerPrice - prev) * dir < -tick / 2 && (now - _lastAwayFlag).TotalSeconds > 10)
                {
                    _lastAwayFlag = now;
                    AddLive(new DiscEvent { Utc = now, Rule = "stop_moved_away", Level = "Heavy", Points = DisciplineRules.Heavy, Trade = _watchTradeNo, Note = $"stop moved {prev:0.##} -> {o.TriggerPrice:0.##} (further away)" });
                }
                _stopPrices[o] = o.TriggerPrice;
            }
            foreach (var gone in _stopPrices.Keys.Where(k => !live.Contains(k)).ToList()) _stopPrices.Remove(gone);
            _lastStop = stop;
        }

        // ── Live HUD state for RoninFlow (ATAS/NQN/HudLive.json, every 2 s) ──
        private static readonly string LivePath = Path.Combine(Dir, "HudLive.json");
        private DateTime _lastLiveWrite;

        private void WriteHudLive(DateTime now)
        {
            if ((now - _lastLiveWrite).TotalSeconds < 2) return;
            _lastLiveWrite = now;
            try
            {
                Snap s;
                lock (_sync) s = _snap;
                var tm = TradingManager;
                var pos = tm?.Position;
                var vol = pos?.Volume ?? 0;
                var dir = Math.Sign(vol);
                object position = null;
                if (vol != 0)
                    position = new
                    {
                        security = tm.Security?.ToString() ?? "",
                        side = dir > 0 ? "Long" : "Short",
                        qty = Math.Abs(vol),
                        avg = pos.AveragePrice,
                        openPnl = s.OpenPnl,
                        stop = CurrentStopPrice(dir),
                        last = _lastPrice
                    };
                var t = _trail;
                var live = new
                {
                    updated = now.ToString("o", Inv),
                    account = s.Account, firm = s.FirmLabel, connector = s.Connector, hasAccount = s.HasAccount,
                    balance = s.Balance, equity = s.Equity, dayPnl = s.DayPnl, dayClosed = s.DayClosed, openPnl = s.OpenPnl,
                    accountSize = s.AccountSize, floor = s.Floor, dailyLoss = s.DailyLoss, target = s.Target, dayTarget = s.DayTarget,
                    wins = s.Wins, losses = s.Losses, streak = s.Streak,
                    cooldownUntil = s.CooldownUntil?.ToString("o", Inv),
                    discipline = s.Discipline, disciplineClean = s.DiscClean, disciplineTrades = s.DiscTrades,
                    events = s.DiscEvents.Select(Row).ToList(),
                    position,
                    trail = t == null ? null : new { active = true, status = t.Status, best = t.Best },
                    profitLock = new { enabled = ProfitLockEnabled, start = ProfitLockStart, pct = ProfitLockPct, floor = _lockFloor, called = _lockCalled },
                    adr = s.AdrPts, todayRange = s.TodayRange,
                    debug = s.Debug
                };
                Directory.CreateDirectory(Dir);
                var tmp = LivePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(live));
                File.Move(tmp, LivePath, true);
            }
            catch { /* next tick */ }
        }

        private void DrawDisciplineTip(RenderContext ctx, RenderFont font, Snap s)
        {
            var lines = new List<string> { $"Discipline {s.Discipline}  ·  {s.DiscClean}/{s.DiscTrades} trades clean  ·  each trade scored 0-100, day = average" };
            if (s.DiscEvents.Count == 0) lines.Add("no penalties today");
            foreach (var e in s.DiscEvents.Take(14))
            {
                var ny = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Utc, DateTimeKind.Utc), NyTz);
                lines.Add($"{ny:HH:mm}  {(e.Points > 0 ? "+" : "")}{e.Points,3}  {e.Level,-6} {(e.Trade > 0 ? "#" + e.Trade + " " : "")}{e.Note}");
            }
            if (s.DiscEvents.Count > 14) lines.Add($"… {s.DiscEvents.Count - 14} more");
            DrawBox(ctx, font, lines, _discRect.X, Position == BarPosition.Bottom);
        }

        /// <summary>Small strip on the chart side of the bar: what the HUD read and from where.</summary>
        private void DrawDebugLine(RenderContext ctx, Snap s)
        {
            var small = new RenderFont(FontFamily, Math.Max(6, FontSize - 2));
            var parts = s.Debug.Split(new[] { "  |  " }, StringSplitOptions.None);
            var lines = new List<string>();
            var cur = "";
            foreach (var p in parts)
            {
                var next = cur == "" ? p : cur + "  |  " + p;
                if (cur != "" && ctx.MeasureString(next, small).Width > _bar.Width - 20) { lines.Add(cur); cur = p; }
                else cur = next;
            }
            if (cur != "") lines.Add(cur);
            var lh = ctx.MeasureString("Ag", small).Height + 1;
            var hgt = lines.Count * lh + 2;
            var y = Position == BarPosition.Bottom ? _bar.Top - hgt - (ShowProgressLine ? ProgressT : 0) : _bar.Bottom + (ShowProgressLine ? ProgressT : 0);
            ctx.FillRectangle(Color.FromArgb(170, 10, 10, 14), new Rectangle(_bar.Left, y, _bar.Width, hgt));
            for (var i = 0; i < lines.Count; i++)
                ctx.DrawString(lines[i], small, Color.FromArgb(255, 170, 200, 230), _bar.Left + 8, y + 1 + i * lh);
        }
    }
}
