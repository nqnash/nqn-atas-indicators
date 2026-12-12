// Ticker tab (2026-12-06): every alerts-ticker option on its own settings tab, plus extra items.
// New items: position entries / adds / scale-outs, day summary, cooldown start + end, DLL warning / hit,
// DPT hit, profit lock armed / hit, London and Asia sessions split from NY, news "out now",
// big sells split from big buys, ADR reached, data delay.
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Linq;
using OFT.Attributes;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        private static readonly TimeZoneInfo TkyTz = FindTz("Asia/Tokyo");

        // ---- Your trading ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Entries, adds and scale-outs", GroupName = "Your trading", Order = 11, Description = "\"LONG 2 @ 21,450.25\" when you get in, \"+1 → long 3\" when you add, \"-1 → long 1\" when you scale out. Closing is the last-trade item.")]
        public bool FeedEntries { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Day summary (P&L, W / L)", GroupName = "Your trading", Order = 12, Description = "Stays in the rotation: \"Today +$780  3W 1L\".")]
        public bool FeedDaySummary { get; set; } = false;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Cooldown started / over", GroupName = "Your trading", Order = 14)]
        public bool FeedCooldown { get; set; } = true;

        // ---- Risk ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Daily loss warning + hit", GroupName = "Risk", Order = 20, Description = "Warning when the day loss reaches the 'flash at %' of the limit (Alerts tab), and again when the limit is hit.")]
        public bool FeedDllWarn { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Daily profit target hit", GroupName = "Risk", Order = 21)]
        public bool FeedDptHit { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Profit lock armed / hit", GroupName = "Risk", Order = 22, Description = "Only when the trailing profit lock is on (Data tab).")]
        public bool FeedProfitLock { get; set; } = true;

        // ---- Sessions ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "London open + close", GroupName = "Sessions", Order = 31, Description = "08:00-16:30 London time.")]
        public bool FeedLondon { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Asia (Tokyo) open + close", GroupName = "Sessions", Order = 32, Description = "09:00-15:00 Tokyo time.")]
        public bool FeedAsia { get; set; } = false;

        // ---- News ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Release out now", GroupName = "News", Order = 42, Description = "\"CPI m/m OUT NOW\" at the release time.")]
        public bool FeedNewsNow { get; set; } = true;

        // ---- Market ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Big sells", GroupName = "Market", Order = 51)]
        public bool FeedBigSells { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "ADR reached", GroupName = "Market", Order = 53, Description = "Once a day, when today's range reaches the % below of the average daily range.")]
        public bool FeedAdr { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "ADR alert at (%)", GroupName = "Market", Order = 54)][Range(10, 300)]
        public int AdrAlertPct { get; set; } = 100;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Data delay (red for 3 s)", GroupName = "Market", Order = 55, Description = "When the data delay stays above 'Delay: red above' (Data tab) for 3 seconds. At most every 5 minutes.")]
        public bool FeedLag { get; set; } = true;

        private FeedItem _feedAsia, _feedDay;
        private readonly SessState _asSt = new SessState();
        private decimal? _feedPosQ;
        private DateTime? _lagSince;
        private DateTime _lagAlertAt = DateTime.MinValue;

        private FeedItem DaySummaryItem() => new FeedItem
        {
            Utc = DateTime.MaxValue, Hover = "Today's P&L and wins / losses",
            Live = t =>
            {
                var s = _snap;
                var p = s?.DayPnl ?? 0;
                return new List<(string, Color)> { ("Today ", DimColor), (Money(p, true), p > 0 ? ProfitColor : p < 0 ? BadColor : TextColor),
                    ($"  {s?.Wins ?? 0}W", ProfitColor), ($" {s?.Losses ?? 0}L", BadColor) };
            }
        };

        // Called from FeedTick. 'first' = first look this day: mark what's already true, don't alert it.
        private void FeedExtras(DateTime now, Snap s, bool first)
        {
            void Once(string key, Func<FeedItem> make) { if (_feedSeen.Add(key) && !first) FeedPush(make()); }

            // Position: entries, adds, scale-outs.
            var pos = TradingManager?.Position;
            decimal q = pos?.Volume ?? 0;
            if (_feedPosQ.HasValue && q != _feedPosQ.Value && FeedEntries && q != 0)
            {
                var prev = _feedPosQ.Value;
                var side = q > 0 ? "long" : "short";
                var col = q > 0 ? ProfitColor : BadColor;
                var px = pos != null ? pos.AveragePrice.ToString("N2", Inv) : "";
                if (prev == 0 || Math.Sign(prev) != Math.Sign(q))
                    FeedPush(Item(now, $"Entered {side} {Math.Abs(q):0.##} @ {px}", ($"{side.ToUpper()} {Math.Abs(q):0.##}", col), ($" @ {px}", TextColor)));
                else
                {
                    var d = Math.Abs(q) - Math.Abs(prev);
                    FeedPush(Item(now, $"{(d > 0 ? "Added" : "Scaled out")} {Math.Abs(d):0.##}, now {side} {Math.Abs(q):0.##}, avg {px}",
                        ($"{(d > 0 ? "+" : "-")}{Math.Abs(d):0.##} ", d > 0 ? col : DimColor), ($"→ {side} {Math.Abs(q):0.##}", TextColor), ($" avg {px}", DimColor)));
                }
            }
            _feedPosQ = q;

            // Cooldown.
            if (FeedCooldown && s.CooldownUntil.HasValue)
            {
                var until = s.CooldownUntil.Value;
                if (until > now)
                    Once("cd|" + until.Ticks, () => Item(now, $"Cooldown until {TimeZoneInfo.ConvertTimeFromUtc(until, MelTz):h:mm tt} Melbourne",
                        ("Cooldown ", BadColor), (Fmt(until - now), TextColor)));
                else if (now - until < TimeSpan.FromMinutes(2))
                    Once("cdx|" + until.Ticks, () => Item(now, "Cooldown over", ("Cooldown ", DimColor), ("over", GoodColor)));
            }

            // Daily loss.
            if (FeedDllWarn && s.DailyLoss.HasValue && s.DailyLoss.Value > 0)
            {
                var lim = s.DailyLoss.Value; var left = lim + s.DayPnl;
                if (left <= 0) Once("dllh", () => Item(now, $"Daily loss limit hit ({Money(s.DayPnl, true)})", ("DLL ", BadColor), ("HIT", BadColor), ($"  {Money(s.DayPnl, true)}", BadColor)));
                else if (FlashAtPct > 0 && -s.DayPnl >= lim * FlashAtPct / 100m)
                    Once("dllw", () => Item(now, $"{FlashAtPct}% of the daily loss limit used, {Money(left)} left", ("DLL ", BadColor), ($"{FlashAtPct}% used, {Money(left)} left", WarnColor)));
            }

            // Daily profit target.
            if (FeedDptHit && s.DayTarget.HasValue && s.DayPnl >= s.DayTarget.Value)
                Once("dpt", () => Item(now, $"Daily profit target hit ({Money(s.DayPnl, true)})", ("DPT ", DimColor), ("HIT ", ProfitColor), (Money(s.DayPnl, true), ProfitColor)));

            // Profit lock.
            if (FeedProfitLock && ProfitLockEnabled)
            {
                var fl = _lockFloor;
                if (fl.HasValue) Once("lock", () => Item(now, $"Profit lock armed, floor {Money(fl.Value, true)}", ("Lock ", DimColor), ($"armed {Money(fl.Value, true)}", ProfitColor)));
                if (_lockCalled) Once("lockhit", () => Item(now, "Profit lock hit: flattened, day called", ("Lock ", BadColor), ("HIT, day called", BadColor)));
            }

            // News out now.
            var news = _news;
            if (FeedNewsNow && news != null)
                foreach (var g in news.Where(n => n.Utc <= now && now - n.Utc < TimeSpan.FromMinutes(2)).GroupBy(n => n.Utc))
                {
                    var names = string.Join(", ", g.Select(n => n.Title).Distinct());
                    var col = ImpactColor(TopImpact(g.ToList()));
                    Once("r|" + g.Key.Ticks, () => { var it = Item(now, $"Released: {names}", ("News ", col), (names + " ", TextColor), ("OUT NOW", WarnColor)); it.IsNews = true; return it; });
                }

            // ADR reached.
            if (FeedAdr && s.AdrPts.HasValue && s.AdrPts.Value > 0 && s.TodayRange.HasValue)
            {
                var pct = s.TodayRange.Value / s.AdrPts.Value * 100m;
                if (pct >= AdrAlertPct)
                    Once("adr|" + AdrAlertPct, () => Item(now, $"Today's range {s.TodayRange.Value:0.##} pts = {pct:0}% of ADR {s.AdrPts.Value:0.##}",
                        ("ADR ", DimColor), ($"{pct:0}% reached", WarnColor), ($"  {s.TodayRange.Value:0.##} / {s.AdrPts.Value:0.##} pts", TextColor)));
            }

            // Data delay.
            var lag = _delayMs;
            if (FeedLag && !double.IsNaN(lag) && lag > DelayRedMs)
            {
                if (_lagSince == null) _lagSince = now;
                else if (now - _lagSince.Value >= TimeSpan.FromSeconds(3) && now - _lagAlertAt >= TimeSpan.FromMinutes(5))
                {
                    _lagAlertAt = now;
                    FeedPush(Item(now, $"Data delay {lag:0} ms (red above {DelayRedMs} ms)", ("Delay ", BadColor), ($"{lag:0} ms", BadColor)));
                }
            }
            else _lagSince = null;

            RollAlerts(now, first);
            MoreAlerts(now, s, first);
        }
    }
}
