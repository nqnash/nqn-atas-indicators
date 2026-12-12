// Alerts feed (2026-12-06): one chip that rotates every FeedSeconds through recent alerts.
// New alerts jump to the front (interrupt a rotating item); several at once queue in arrival order.
// Sources: big trades (cumulative trade >= BigTradeSize), discipline hits, news warnings, last closed trade.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Linq;
using System.Threading;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using ATAS.Indicators;
using OFT.Attributes;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        private const string FG = "Alerts feed";

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Show alerts ticker", GroupName = "Ticker", Order = 1, Description = "One chip that takes all the spare room on the bar. Everything ticked below scrolls or rotates through it; new alerts jump to the front.")]
        public bool ShowFeed { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Rotate every (sec)", GroupName = "Ticker", Order = 2, Description = "For the Fade / Typewriter / None styles. Scroll runs continuously.")][Range(1, 60)]
        public int FeedSeconds { get; set; } = 5;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Keep alerts for (min)", GroupName = "Ticker", Order = 3, Description = "How long a one-off alert stays in the rotation. Countdowns, your last trade and the next news always stay.")][Range(1, 240)]
        public int FeedKeepMinutes { get; set; } = 5;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Big buys", GroupName = "Market", Order = 50)]
        public bool BigTradeAlerts { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Big trade size (contracts)", GroupName = "Market", Order = 52)][Range(1, 100000)]
        public int BigTradeSize { get; set; } = 50;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Discipline hits", GroupName = "Your trading", Order = 13)]
        public bool FeedDiscipline { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "News warnings", GroupName = "News", Order = 41, Description = "Inside the discipline 'news window: minutes before'.")]
        public bool FeedNews { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Last trade ($, time, points)", GroupName = "Your trading", Order = 10)]
        public bool FeedLastTrade { get; set; } = true;

        public enum FeedTransition { None, Fade, [Display(Name = "Typewriter")] Typewriter, [Display(Name = "Scroll (ticker scrolls right to left)")] Scroll }

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Style", GroupName = "Transitions", Order = 10, Description = "One style for everything that changes: alerts ticker, alternating clock, NY / London chip. Fade = old fades out, new fades in. Typewriter = new text types in.")]
        public FeedTransition FeedTransitionMode { get; set; } = FeedTransition.Scroll;

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Time (ms)", GroupName = "Transitions", Order = 20)][Range(100, 3000)]
        public int FeedTransitionMs { get; set; } = 500;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Next news release", GroupName = "News", Order = 40, Description = "With countdown; hover it for the news lines and list.")]
        public bool FeedNextNews { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "NY open + close", GroupName = "Sessions", Order = 30, Description = "Countdown in the rotation, plus alerts before and at the open and close. Hover it for the lines.")]
        public bool FeedSessions { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Globex open + close", GroupName = "Sessions", Order = 33, Description = "CME Globex: opens 18:00 NY (Sunday-Thursday), daily halt 17:00-18:00, closes Friday 17:00.")]
        public bool FeedGlobex { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Session warning (min before)", GroupName = "Sessions", Order = 34, Description = "0 = no warning, only the open / close itself.")][Range(0, 120)]
        public int SessionWarnMinutes { get; set; } = 15;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Scroll speed (px/sec)", GroupName = "Ticker", Order = 4, Description = "Scrolling redraws the chart ~25 times a second all the time; if ATAS gets laggy, use the Fade style (Visualization tab).")][Range(10, 400)]
        public int ScrollSpeed { get; set; } = 60;

        public enum ScrollDir { [Display(Name = "Right to left (TV news style)")] RightToLeft, [Display(Name = "Left to right")] LeftToRight }
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Scroll direction", GroupName = "Ticker", Order = 5)]
        public ScrollDir ScrollDirection { get; set; } = ScrollDir.RightToLeft;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Hold Option to hover", GroupName = "Ticker", Order = 6, Description = "On: the ticker only stops and shows its lines / details while you hold the Option (Alt) key over it. Off: plain hover does it.")]
        public bool TickerHoverNeedsOption { get; set; } = true;

        // Option key state straight from macOS (works without the chart having keyboard focus).
        [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
        private static extern ulong CGEventSourceFlagsState(int stateId);
        private static bool OptionHeld()
        {
            try { return (CGEventSourceFlagsState(0) & 0x80000UL) != 0; }   // combined session state, alternate mask
            catch { return true; }   // can't read it: behave like plain hover
        }
        private bool TickerHoverOk() => !TickerHoverNeedsOption || OptionHeld();

        private sealed class FeedItem
        {
            public Func<DateTime, List<(string t, Color c)>> Live;   // parts rebuilt each frame (countdowns)
            public bool IsNews;
            public string Sess;                                      // "NY" / "LDN" / "Globex": hover draws its open + close lines
            public DateTime Utc;
            public List<(string t, Color c)> Parts = new List<(string, Color)>();
            public string Hover;
            public bool Fresh;   // came from the pending queue (not rotation)
        }

        private readonly object _feedLock = new object();
        private readonly Queue<FeedItem> _feedPending = new Queue<FeedItem>();
        private readonly List<FeedItem> _feedRecent = new List<FeedItem>();
        private FeedItem _feedCur, _feedPrev, _feedLastTrade, _feedNextNews;
        private Rectangle _feedRect;
        private FeedItem _feedHoverItem;
        private FeedItem _feedIdle, _feedNextSession, _feedNy, _feedLdn, _feedGx;
        private sealed class SessState { public bool? Open; public bool Warned; }
        private readonly SessState _nySt = new SessState(), _ldnSt = new SessState();

        private readonly SessState _gxSt = new SessState();

        // CME Globex (NY time): open Sun 18:00 -> Fri 17:00, daily halt 17:00-18:00 Mon-Thu.
        private static (TimeSpan until, bool open) GlobexCountdown(DateTime utc)
        {
            var l = TimeZoneInfo.ConvertTimeFromUtc(utc, NyTz);
            var t = l.TimeOfDay; var d = l.DayOfWeek;
            var h17 = TimeSpan.FromHours(17); var h18 = TimeSpan.FromHours(18);
            var open = (d == DayOfWeek.Sunday && t >= h18)
                || (d >= DayOfWeek.Monday && d <= DayOfWeek.Thursday && (t < h17 || t >= h18))
                || (d == DayOfWeek.Friday && t < h17);
            if (open)
            {
                var close = l.Date.Add(h17); if (t >= h17) close = close.AddDays(1);
                return (close - l, true);
            }
            if (d >= DayOfWeek.Monday && d <= DayOfWeek.Thursday) return (l.Date.Add(h18) - l, false);   // daily halt
            var sun = l.Date; while (sun.DayOfWeek != DayOfWeek.Sunday) sun = sun.AddDays(1);
            return (sun.Add(h18) - l, false);
        }

        private void SessionAlerts(DateTime now, string name, TimeZoneInfo tz, int oh, int om, int ch, int cm, SessState st)
            => SessionAlerts(now, name, Countdown(now, tz, oh, om, ch, cm), st);

        private void SessionAlerts(DateTime now, string name, (TimeSpan until, bool open) cd, SessState st)
        {
            var (u, open) = cd;
            var warnIn = u.TotalMinutes <= SessionWarnMinutes && SessionWarnMinutes > 0;
            if (st.Open == null) { st.Open = open; st.Warned = warnIn; return; }   // first look: no alert for the current state
            if (open != st.Open)
            {
                st.Open = open; st.Warned = false;
                var it = Item(now, $"{name} {(open ? "open" : "closed")}", ($"{name} ", DimColor), (open ? "OPEN" : "CLOSED", open ? GoodColor : BadColor));
                it.Sess = name; FeedPush(it);
            }
            else if (!st.Warned && warnIn)
            {
                st.Warned = true;
                var mins = Math.Max(1, (int)Math.Ceiling(u.TotalMinutes));
                var it = Item(now, $"{name} {(open ? "closes" : "opens")} in {mins}m", ($"{name} ", DimColor), ($"{(open ? "closes" : "opens")} in {mins}m", WarnColor));
                it.Sess = name; FeedPush(it);
            }
        }

        // Sticky, one per session: "NY opens 3h12m" / "LDN closes 45m" / "Globex opens 1d1h", live countdown.
        private FeedItem SessionItem(string name, Func<DateTime, (TimeSpan until, bool open)> cd) => new FeedItem
        {
            Sess = name,
            Utc = DateTime.MaxValue, Hover = name + " open / close",
            Live = t =>
            {
                var (u, open) = cd(t);
                var col = u.TotalMinutes <= Math.Max(1, SessionWarnMinutes) ? WarnColor : open ? GoodColor : TextColor;
                return new List<(string, Color)> { (name + " ", DimColor), (open ? "closes " : "opens ", TextColor), (Fmt(u), col) };
            }
        };

        // (old) Sticky: whichever of NY / London changes next, with a live countdown.
        private FeedItem NextSessionItem() => new FeedItem
        {
            Utc = DateTime.MaxValue, Hover = "Next session open / close",
            Live = t =>
            {
                var list = new List<(string name, (TimeSpan until, bool open) cd)>();
                if (FeedSessions) { list.Add(("NY", Countdown(t, NyTz, 9, 30, 16, 0))); list.Add(("LDN", Countdown(t, LonTz, 8, 0, 16, 30))); }
                if (FeedGlobex) list.Add(("Globex", GlobexCountdown(t)));
                var nx = list.OrderBy(e => e.cd.until).First();
                var (u, open) = nx.cd;
                var col = u.TotalMinutes <= Math.Max(1, SessionWarnMinutes) ? WarnColor : open ? GoodColor : TextColor;
                return new List<(string, Color)> { (nx.name + " ", DimColor), (open ? "closes " : "opens ", TextColor), (Fmt(u), col) };
            }
        };
        // Shown when there is nothing else: why there is no next news event.
        private FeedItem IdleItem() => new FeedItem
        {
            Utc = DateTime.MaxValue, IsNews = true, Hover = "No alerts",
            Live = t => new List<(string, Color)> { ("News ", DimColor),
                (_newsFailed ? "feed unavailable" : _news == null ? "loading..." : "none left this week", DimColor) }
        };
        private Timer _fxTimer;
        private DateTime _feedShownAt;
        private string _feedDayKey;
        private int _feedTradeCount = -1;
        private readonly HashSet<string> _feedSeen = new HashSet<string>();
        private readonly Dictionary<(DateTime, decimal, bool), bool> _bigSeen = new Dictionary<(DateTime, decimal, bool), bool>();

        private void FeedPush(FeedItem it)
        {
            lock (_feedLock)
            {
                _feedPending.Enqueue(it);
                _feedRecent.Insert(0, it);
                if (_feedRecent.Count > 20) _feedRecent.RemoveAt(_feedRecent.Count - 1);
            }
        }

        private static FeedItem Item(DateTime utc, string hover, params (string, Color)[] parts) =>
            new FeedItem { Utc = utc, Hover = hover, Parts = parts.ToList() };

        // Called from the timer with the latest snapshot.
        private void FeedTick(DateTime now, Snap s)
        {
            if (!ShowFeed || s == null) return;
            var key = s.Account + "|" + TradingDay(now).ToString("yyyy-MM-dd");
            var first = key != _feedDayKey;
            if (first)
            {
                _feedDayKey = key; _feedTradeCount = -1; _feedSeen.Clear();
                lock (_feedLock) { _feedLastTrade = null; }
            }

            // Last closed trade: + or - $, duration, points (one flash).
            // Finished trades only: a scale-out of a still-open position isn't a closed trade yet.
            var done = s.Today.Where(p => !p.Open).ToList();
            if (FeedLastTrade && done.Count != _feedTradeCount && done.Count > 0)
            {
                var t = done.OrderBy(p => p.Exit).Last();
                var it = TradeItem(t);
                lock (_feedLock) _feedLastTrade = it;
                if (_feedTradeCount >= 0 && done.Count > _feedTradeCount) FeedPush(it);
            }
            _feedTradeCount = done.Count;

            // Discipline hits (penalties only). First pass just marks what's already there.
            if (FeedDiscipline)
                foreach (var e in s.DiscEvents.Where(e => e.Points < 0))
                {
                    var k = "d|" + e.Rule + "|" + e.Trade + "|" + e.Note;
                    if (_feedSeen.Add(k) && !first)
                        FeedPush(Item(now, $"Discipline {e.Points} ({e.Level}) {e.Note}",
                            ($"Disc {e.Points} ", BadColor), (e.Note ?? e.Rule, TextColor)));
                }

            FeedExtras(now, s, first);

            if (FeedSessions) SessionAlerts(now, "NY", NyTz, 9, 30, 16, 0, _nySt);
            if (FeedLondon) SessionAlerts(now, "LDN", LonTz, 8, 0, 16, 30, _ldnSt);
            if (FeedAsia) SessionAlerts(now, "Asia", TkyTz, 9, 0, 15, 0, _asSt);
            if (FeedGlobex) SessionAlerts(now, "Globex", GlobexCountdown(now), _gxSt);
            var news = _news;
            // Next release (sticky, live countdown) - replaces the News chip.
            if (FeedNextNews && news != null)
            {
                var nxt = news.FirstOrDefault(n => n.Utc >= now.AddMinutes(-2));
                lock (_feedLock)
                {
                    if (nxt == null) _feedNextNews = null;
                    else if (_feedNextNews == null || _feedNextNews.Utc != nxt.Utc)
                    {
                        var slot = news.Where(n => n.Utc == nxt.Utc).ToList();
                        var at = nxt.Utc;
                        var title = slot.Count > 1 ? $"{slot[0].Title} x{slot.Count}" : slot[0].Title;
                        var col = ImpactColor(TopImpact(slot));
                        var ny = TimeZoneInfo.ConvertTimeFromUtc(at, NyTz);
                        var day = ny.Date == TimeZoneInfo.ConvertTimeFromUtc(now, NyTz).Date ? "" : ny.ToString("ddd ", Inv);
                        _feedNextNews = new FeedItem
                        {
                            Utc = at, IsNews = true, Hover = $"Next news {day}{ny:h:mm} NY: {title}",
                            Live = t2 => new List<(string, Color)> { ("News ", col), ($"{title} {day}{ny:h:mm}", TextColor),
                                ("  " + (at > t2 ? Fmt(at - t2) : "NOW"), at - t2 <= TimeSpan.FromMinutes(5) ? WarnColor : DimColor) }
                        };
                    }
                }
            }
            else lock (_feedLock) _feedNextNews = null;

            // News warnings: inside the 'minutes before' window, once per release.
            if (FeedNews && news != null)
            {
                var before = TimeSpan.FromMinutes((double)Math.Max(1, NewsBeforeMinutes));
                foreach (var g in news.Where(n => n.Utc > now && n.Utc - now <= before).GroupBy(n => n.Utc))
                {
                    var k = "n|" + g.Key.Ticks;
                    if (!_feedSeen.Add(k)) continue;
                    var names = string.Join(", ", g.Select(n => n.Title).Distinct());
                    var mins = Math.Max(1, (int)Math.Ceiling((g.Key - now).TotalMinutes));
                    var ny = TimeZoneInfo.ConvertTimeFromUtc(g.Key, NyTz);
                    var w = Item(now, $"News {ny:h:mm} NY: {names}",
                        ("News ", ImpactColor(TopImpact(g.ToList()))), ($"{names} in {mins}m", WarnColor));
                    w.IsNews = true; FeedPush(w);
                }
            }
        }

        private FeedItem TradeItem(PosOut t)
        {
            var sec = TradingManager?.Security;
            decimal perPt = sec != null && sec.TickSize > 0 ? sec.TickCost / sec.TickSize : 0;
            var vol = t.Lots.Sum(l => l.Volume);
            var dur = t.Exit - t.Entry; if (dur < TimeSpan.Zero) dur = TimeSpan.Zero;
            var col = t.Pnl > 0 ? ProfitColor : t.Pnl < 0 ? BadColor : TextColor;
            var parts = new List<(string, Color)> { ($"#{t.Number} ", DimColor), (Money(t.Pnl, true), col), ("  " + Dur(dur), TextColor) };
            string hover = $"Last trade #{t.Number} {(t.Dir > 0 ? "long" : "short")} {t.Size:0.##} lot, {Money(t.Pnl, true)}, {Dur(dur)}";
            if (perPt > 0 && vol > 0)
            {
                var pts = t.Pnl / perPt / vol;              // average points per contract
                var total = t.Pnl / perPt;                  // points x contracts
                parts.Add(($"  {(pts > 0 ? "+" : "")}{pts:0.##} pts", col));
                hover += $", {(pts > 0 ? "+" : "")}{pts:0.##} pts/contract ({(total > 0 ? "+" : "")}{total:0.##} total)";
            }
            return new FeedItem { Utc = t.Exit, Hover = hover, Parts = parts };
        }

        private static string Dur(TimeSpan d) =>
            d.TotalHours >= 1 ? $"{(int)d.TotalHours}h{d.Minutes:00}m" : d.TotalMinutes >= 1 ? $"{d.Minutes}m{d.Seconds:00}s" : $"{d.Seconds}s";

        // Big trades: ATAS cumulative trades grow as fills come in; alert once when one crosses the size.
        protected override void OnCumulativeTrade(CumulativeTrade trade) => FeedBigTrade(trade);
        protected override void OnUpdateCumulativeTrade(CumulativeTrade trade) => FeedBigTrade(trade);

        private void FeedBigTrade(CumulativeTrade t)
        {
            if (!ShowFeed || t == null || t.Volume < BigTradeSize) return;
            if (t.Direction == TradeDirection.Buy ? !BigTradeAlerts : !FeedBigSells) return;
            var utc = DateTime.SpecifyKind(t.Time, DateTimeKind.Utc);
            if ((DateTime.UtcNow - utc).TotalSeconds > 120) return;   // history / replay
            var buy = t.Direction == TradeDirection.Buy;
            var key = (t.Time, t.FirstPrice, buy);
            lock (_bigSeen)
            {
                if (_bigSeen.ContainsKey(key)) return;
                _bigSeen[key] = true;
                if (_bigSeen.Count > 2000) _bigSeen.Clear();
            }
            var col = buy ? ProfitColor : BadColor;
            var px = t.Lastprice.ToString("N2", Inv);
            FeedPush(Item(utc, $"Big {(buy ? "BUY" : "SELL")} {t.Volume:0} @ {px}",
                ($"{(buy ? "+" : "-")}{t.Volume:0} ", col), (buy ? "BUY" : "SELL", col), ($" @ {px}", TextColor)));
        }

        // What the chip shows right now.
        private FeedItem FeedCurrent(DateTime now)
        {
            lock (_feedLock)
            {
                var keep = TimeSpan.FromMinutes(FeedKeepMinutes);
                _feedRecent.RemoveAll(i => now - i.Utc > keep && i != _feedLastTrade);
                var due = _feedCur == null || now - _feedShownAt >= TimeSpan.FromSeconds(FeedSeconds);
                // New alerts jump to the front: they interrupt a rotating item, but wait behind another fresh one.
                if (_feedPending.Count > 0 && (due || !_feedCur.Fresh))
                {
                    _feedPrev = _feedCur;
                    _feedCur = _feedPending.Dequeue(); _feedCur.Fresh = true; _feedShownAt = now;
                    return _feedCur;
                }
                if (!due) return _feedCur;
                var rot = RotationLocked(now);
                var idx = _feedCur == null ? -1 : rot.IndexOf(_feedCur);
                var nextItem = rot[(idx + 1) % rot.Count];
                if (nextItem == _feedCur) { _feedShownAt = now.AddMilliseconds(-FeedTransitionMs); return _feedCur; }   // only one item: stay, no transition
                _feedPrev = _feedCur;
                _feedCur = nextItem;
                _feedCur.Fresh = false;
                _feedShownAt = now;
                return _feedCur;
            }
        }

        // Parts to draw this frame, with the transition applied.
        private List<(string t, Color c)> FeedFrame(DateTime now, out FeedItem shown)
        {
            FeedItem cur, prev; DateTime at;
            lock (_feedLock) { cur = _feedCur; prev = _feedPrev; at = _feedShownAt; }
            shown = cur;
            if (cur == null) return null;
            List<(string t, Color c)> P(FeedItem i) => i.Live != null ? i.Live(now) : i.Parts;
            return Transition(P(cur), prev != null ? P(prev) : null, (now - at).TotalMilliseconds, out var showPrev) is var r && showPrev ? SetShown(r, prev, ref shown) : r;
        }
        private static List<(string t, Color c)> SetShown(List<(string t, Color c)> r, FeedItem prev, ref FeedItem shown) { shown = prev; return r; }

        // Global transition: given the new content, the old content and ms since the change, what to draw now.
        private List<(string t, Color c)> Transition(List<(string t, Color c)> cur, List<(string t, Color c)> prev, double elapsedMs, out bool showingPrev)
        {
            showingPrev = false;
            var dur = (double)FeedTransitionMs;
            if (FeedTransitionMode == FeedTransition.None || elapsedMs >= dur || elapsedMs < 0) return cur;   // Scroll = Fade for the clock / sessions
            FeedFx();
            var k = elapsedMs / dur;
            if (FeedTransitionMode == FeedTransition.Typewriter)
            {
                var total = cur.Sum(p => p.t.Length);
                var n = (int)Math.Ceiling(total * k); var outp = new List<(string, Color)>();
                foreach (var (t, c) in cur) { if (n <= 0) break; outp.Add((t.Substring(0, Math.Min(n, t.Length)), c)); n -= t.Length; }
                return outp;
            }
            // Fade: first half the old content fades out, second half the new fades in.
            if (prev != null && k < 0.5)
            {
                showingPrev = true;
                var a = (int)(255 * (1 - k * 2));
                return prev.Select(p => (p.t, Color.FromArgb(Math.Max(0, a), p.c))).ToList();
            }
            var b = (int)(255 * (prev != null ? (k - 0.5) * 2 : k));
            return cur.Select(p => (p.t, Color.FromArgb(Math.Min(255, Math.Max(0, b)), p.c))).ToList();
        }

        // Alternating chips (clock, NY / London): which side is up, and ms since the last swap.
        private (bool second, double elapsedMs) SwapPhase()
        {
            var period = Math.Max(1, ClockSwapSeconds) * 1000L;
            var ms = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            return ((ms / period) % 2 == 1, ms % period);
        }

        // Smooth transitions: redraw every 40 ms only while one is running (the normal timer is 500 ms).
        private DateTime _fxUntil;
        private volatile bool _fxRunning;
        private void FeedFx(int holdMs = 80)
        {
            _fxUntil = DateTime.UtcNow.AddMilliseconds(holdMs);
            if (_fxTimer == null)
                _fxTimer = new Timer(_ =>
                {
                    if (DateTime.UtcNow > _fxUntil) { _fxRunning = false; _fxTimer?.Change(Timeout.Infinite, Timeout.Infinite); return; }
                    try { RedrawChart(); } catch { }
                }, null, 40, 40);
            else if (!_fxRunning) _fxTimer.Change(40, 40);
            _fxRunning = true;
        }

        // Everything that rotates (caller holds _feedLock): recent alerts newest first, last trade, next session, next news.
        private List<FeedItem> RotationLocked(DateTime now)
        {
            var keep = TimeSpan.FromMinutes(FeedKeepMinutes);
            var rot = _feedRecent.Where(i => now - i.Utc <= keep).ToList();
            if (_feedLastTrade != null && !rot.Contains(_feedLastTrade)) rot.Add(_feedLastTrade);
            if (FeedSessions) rot.Add(_feedNy ?? (_feedNy = SessionItem("NY", t => Countdown(t, NyTz, 9, 30, 16, 0))));
            if (FeedLondon) rot.Add(_feedLdn ?? (_feedLdn = SessionItem("LDN", t => Countdown(t, LonTz, 8, 0, 16, 30))));
            if (FeedAsia) rot.Add(_feedAsia ?? (_feedAsia = SessionItem("Asia", t => Countdown(t, TkyTz, 9, 0, 15, 0))));
            if (FeedDaySummary) rot.Add(_feedDay ?? (_feedDay = DaySummaryItem()));
            if (FeedGlobex) rot.Add(_feedGx ?? (_feedGx = SessionItem("Globex", GlobexCountdown)));
            if (_feedNextNews != null) rot.Add(_feedNextNews);
            if (FeedHolidays && NextHoliday(now) != null) rot.Add(_feedHol ?? (_feedHol = HolidayItem()));
            if (FeedRoll && RollInWindow(now)) rot.Add(_feedRoll ?? (_feedRoll = RollItem()));
            if (rot.Count == 0) rot.Add(_feedIdle ?? (_feedIdle = IdleItem()));   // always something: the chip never disappears
            return rot;
        }

        // Scroll style: the next item to put on the strip. New alerts first (in arrival order), then the rotation in turn.
        private FeedItem _mqPrevRot;
        private FeedItem NextMarqueeItem(DateTime now)
        {
            lock (_feedLock)
            {
                if (_feedPending.Count > 0) return _feedPending.Dequeue();
                var rot = RotationLocked(now);
                var i = _mqPrevRot == null ? -1 : rot.IndexOf(_mqPrevRot);
                _mqPrevRot = rot[(i + 1) % rot.Count];
                return _mqPrevRot;
            }
        }

        // (old) Scroll style: all items in one line, separated by a dot.
        private List<(string t, Color c)> MarqueeParts(DateTime now)
        {
            List<FeedItem> rot;
            lock (_feedLock) { _feedPending.Clear(); rot = RotationLocked(now); }
            var parts = new List<(string t, Color c)>();
            foreach (var i in rot)
            {
                if (parts.Count > 0) parts.Add(("      \u2022      ", DimColor));
                parts.AddRange(i.Live != null ? i.Live(now) : i.Parts);
            }
            return parts;
        }

        // What hovering one ticker item shows: session lines, news lines + list, or that item's details.
        private void DrawFeedItemHover(RenderContext ctx, RenderFont font, DateTime now, FeedItem it, int boxX)
        {
            if (it == null) return;
            if (it.Sess == "NY") DrawSessionLines(ctx, font, now, NyTz, 9, 30, 16, 0, "NY");
            else if (it.Sess == "LDN") DrawSessionLines(ctx, font, now, LonTz, 8, 0, 16, 30, "LDN");
            else if (it.Sess == "Asia") DrawSessionLines(ctx, font, now, TkyTz, 9, 0, 15, 0, "Asia");
            else if (it.Sess == "Globex") DrawGlobexLines(ctx, font, now);
            else if (it.IsNews) { DrawNewsLines(ctx, font, now); DrawNewsTip(ctx, font, now); }
            else if (!string.IsNullOrEmpty(it.Hover)) DrawBox(ctx, font, new List<string> { it.Hover }, boxX, Position == BarPosition.Bottom);
        }

        // Globex: the latest open (18:00 NY) and the close after it (17:00 NY), plus the next open if it's on the chart.
        private void DrawGlobexLines(RenderContext ctx, RenderFont font, DateTime now)
        {
            var l = TimeZoneInfo.ConvertTimeFromUtc(now, NyTz);
            DateTime U(DateTime x) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(x, DateTimeKind.Unspecified), NyTz);
            bool OpenDay(DateTime d) => d.DayOfWeek == DayOfWeek.Sunday || (d.DayOfWeek >= DayOfWeek.Monday && d.DayOfWeek <= DayOfWeek.Thursday);
            var lastOpen = l.Date.AddHours(18);
            while (lastOpen > l || !OpenDay(lastOpen)) lastOpen = lastOpen.AddDays(-1);
            var close = lastOpen.Date.AddDays(1).AddHours(17);
            var nextOpen = lastOpen.AddDays(1);
            while (!OpenDay(nextOpen)) nextOpen = nextOpen.AddDays(1);
            var any = TimeLine(ctx, font, U(lastOpen), GoodColor, "Globex open", 0);
            any |= TimeLine(ctx, font, U(close), BadColor, "Globex close", 1);
            any |= TimeLine(ctx, font, U(nextOpen), GoodColor, $"Globex open {nextOpen:ddd}", 0);
            if (!any)
            {
                var reg = ChartInfo?.PriceChartContainer?.Region ?? ChartInfo.Region;
                var msg = $"Globex open {nextOpen:ddd} 18:00 NY (off chart)";
                var sz = ctx.MeasureString(msg, font);
                var lr = new Rectangle(reg.Right - sz.Width - 14, reg.Top + 4, sz.Width + 6, sz.Height + 2);
                ctx.FillRectangle(Color.FromArgb(255, 18, 19, 24), lr);
                ctx.DrawString(msg, font, DimColor, lr.X + 4, lr.Y + 1);
            }
        }

        private string[] FeedHoverLines(DateTime now)
        {
            lock (_feedLock)
            {
                var lines = _feedRecent.Where(i => i != _feedLastTrade).Take(8)
                    .Select(i => $"{TimeZoneInfo.ConvertTimeFromUtc(i.Utc, NyTz):HH:mm:ss}  {i.Hover}").ToList();
                if (_feedLastTrade != null) lines.Insert(0, _feedLastTrade.Hover);
                if (lines.Count == 0) lines.Add("No alerts");
                return lines.ToArray();
            }
        }
    }
}
