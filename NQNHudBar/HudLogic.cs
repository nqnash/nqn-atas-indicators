// Pure logic for the HUD Bar (no ATAS references) so it can be unit-tested:
//   - Positions: lots (fills pairs) -> positions, with scale-ins kept
//   - DisciplineRules v2: start at 100, heavy/medium/light penalties, bonuses, event log
//   - ProfitLock: trailing floor on closed P&L that only ratchets up
//   - TrailCalc: candidate stop prices for the trailing stop; the stop only moves tighter
//   - RollCalendar: CME quarterly equity-index expiry (3rd Friday Mar/Jun/Sep/Dec) and roll date (Thursday 8 days before)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace JakeIndicators
{
    public sealed class LotIn
    {
        public DateTime Open, Close;      // UTC
        public decimal OpenPrice;
        public decimal Volume;            // contracts, positive
        public int Dir;                   // +1 long, -1 short
        public decimal Pnl;               // $ for this lot
    }

    public sealed class PosOut
    {
        public int Number;                // 1-based trade number today
        public DateTime Entry, Exit;
        public int Dir;
        public decimal Size;              // largest open size reached
        public decimal FirstSize;         // size of the first entry
        public decimal Pnl;
        public List<LotIn> Lots = new List<LotIn>();
        public bool Open;                 // still open: only its scale-outs are closed so far (not a finished trade)
    }

    public sealed class DiscEvent
    {
        public DateTime Utc;
        public string Rule;               // short id, e.g. "add_to_loser"
        public string Level;              // Heavy / Medium / Light / Bonus
        public int Points;                // negative = penalty
        public int Trade;                 // trade number, 0 = day-level
        public string Note;
    }

    public static class Positions
    {
        /// <summary>Lots that overlap in time form one position. Size = most contracts open at once.</summary>
        public static List<PosOut> Build(IEnumerable<LotIn> lots)
        {
            var res = new List<PosOut>();
            foreach (var l in lots.OrderBy(l => l.Open))
            {
                var last = res.Count > 0 ? res[res.Count - 1] : null;
                if (last != null && l.Open <= last.Exit && l.Dir == last.Dir)
                {
                    if (l.Close > last.Exit) last.Exit = l.Close;
                    last.Pnl += l.Pnl;
                    last.Lots.Add(l);
                }
                else
                {
                    last = new PosOut { Entry = l.Open, Exit = l.Close, Dir = l.Dir, FirstSize = l.Volume, Pnl = l.Pnl };
                    last.Lots.Add(l);
                    res.Add(last);
                }
                last.Size = MaxOpen(last.Lots);
            }
            for (var i = 0; i < res.Count; i++) res[i].Number = i + 1;
            return res;
        }

        /// <summary>
        /// History only has closed lots, so while a position is still open its scale-outs look like finished trades
        /// (and a scale-out followed by an add can split into two). Folds every trailing same-direction piece that
        /// closed after the live position opened into one trade marked Open. openSince = when the HUD saw the position
        /// open; null (HUD loaded mid-trade) = only the last same-direction piece is taken as part of it.
        /// </summary>
        public static List<PosOut> MarkOpen(List<PosOut> list, int liveDir, DateTime? openSince)
        {
            if (liveDir == 0 || list.Count == 0) return list;
            var first = list.Count;
            if (openSince.HasValue)
            {
                var from = openSince.Value.AddSeconds(-2);   // our clock vs the fill time
                while (first > 0 && list[first - 1].Dir == liveDir && list[first - 1].Exit >= from) first--;
            }
            else if (list[list.Count - 1].Dir == liveDir) first = list.Count - 1;
            if (first >= list.Count) return list;

            var m = new PosOut { Number = first + 1, Entry = list[first].Entry, Exit = list[first].Exit, Dir = liveDir, FirstSize = list[first].FirstSize, Open = true };
            for (var i = first; i < list.Count; i++)
            {
                if (list[i].Exit > m.Exit) m.Exit = list[i].Exit;
                m.Pnl += list[i].Pnl;
                m.Lots.AddRange(list[i].Lots);
            }
            m.Size = MaxOpen(m.Lots);
            var res = list.Take(first).ToList();
            res.Add(m);
            return res;
        }

        private static decimal MaxOpen(List<LotIn> lots)
        {
            decimal best = 0;
            foreach (var l in lots)
            {
                var open = lots.Where(o => o.Open <= l.Open && o.Close > l.Open).Sum(o => o.Volume);
                if (open > best) best = open;
            }
            return best;
        }
    }

    public sealed class DisciplineSettings
    {
        public int CooldownMinutes = 5;
        public int MaxTradesPerDay = 3;
        public double NewsBeforeMin = 2, NewsAfterMin = 1;
        public TimeSpan? PlannedStart, PlannedEnd;    // NY wall clock; null = off
        public decimal DailyLossLimit;                // $ (0 = unknown)
        public decimal DailyTarget;                   // $ (0 = none)
        public decimal AddLoserMinPts = 5;            // a scale-in only counts as "adding to a loser" this far past the average
        public int UnusedTradePts = 0, UnusedTradeCap = 0;  // bonus per planned trade not taken, and its cap (0 = off)
        public bool PrepDone;                         // Dead Short Diary pre-session checklist fully ticked today
        public int PrepPts = 10;
    }

    public static class DisciplineRules
    {
        public const int Heavy = -20, Medium = -10, Light = -5;

        /// <summary>Cooldown runs from the exit of the last losing trade that went flat; scale-outs of a still-open trade never start it.</summary>
        public static DateTime? CooldownUntil(IEnumerable<PosOut> today, int minutes)
        {
            if (minutes <= 0) return null;
            var lastLoss = today.LastOrDefault(t => !t.Open && t.Pnl < 0);
            return lastLoss?.Exit.AddMinutes(minutes);
        }

        /// <summary>
        /// Events from today's closed positions (re-derived on every refresh, so they never double-count),
        /// plus live events the HUD saw itself (no stop, stop moved away, profit lock) passed in.
        /// </summary>
        public static List<DiscEvent> Evaluate(List<PosOut> today, DisciplineSettings s, IList<DateTime> newsUtc,
            Func<DateTime, TimeSpan> nyTimeOfDay, bool dayOver, bool lockCalled, decimal dayClosedPnl,
            IEnumerable<DiscEvent> live)
        {
            var ev = new List<DiscEvent>();
            void Add(DateTime t, string rule, string level, int pts, int trade, string note) =>
                ev.Add(new DiscEvent { Utc = t, Rule = rule, Level = level, Points = pts, Trade = trade, Note = note });

            decimal closed = 0;
            for (var i = 0; i < today.Count; i++)
            {
                var p = today[i];
                var n = p.Number;

                // Heavy: adding to a losing trade (scale-in at a worse price than the average so far).
                decimal qty = 0, cost = 0;
                foreach (var l in p.Lots.OrderBy(l => l.Open))
                {
                    if (qty > 0)
                    {
                        var avg = cost / qty;
                        var worse = (avg - l.OpenPrice) * p.Dir >= s.AddLoserMinPts;   // small ladder fills near the average are fine
                        if (worse) { Add(l.Open, "add_to_loser", "Heavy", Heavy, n, $"added {l.Volume:0} at {l.OpenPrice} vs avg {avg:0.##}"); break; }
                    }
                    qty += l.Volume; cost += l.Volume * l.OpenPrice;
                }

                // Heavy: entry after the day was already at/past the loss limit.
                if (s.DailyLossLimit > 0 && closed <= -s.DailyLossLimit)
                    Add(p.Entry, "past_loss_limit", "Heavy", Heavy, n, $"entered at day {closed:0} (limit -{s.DailyLossLimit:0})");

                if (i > 0)
                {
                    var prev = today[i - 1];
                    if (prev.Pnl < 0 && !prev.Open)   // only a trade that went flat on a loss
                    {
                        var gap = (p.Entry - prev.Exit).TotalMinutes;
                        if (s.CooldownMinutes > 0 && gap < s.CooldownMinutes)
                            Add(p.Entry, "cooldown_reentry", "Medium", Medium, n, $"re-entry {gap:0.#}m after a loss (cooldown {s.CooldownMinutes}m)");
                        if (p.FirstSize > prev.Size || p.Size > prev.Size)
                            Add(p.Entry, "size_up_after_loss", "Medium", Medium, n, $"size {prev.Size:0} -> {Math.Max(p.FirstSize, p.Size):0} after a loss");
                    }
                }

                // Medium: new entry inside a news window (being in a trade already is fine: only entries count).
                foreach (var nt in newsUtc)
                    if (p.Entry >= nt.AddMinutes(-s.NewsBeforeMin) && p.Entry <= nt.AddMinutes(s.NewsAfterMin))
                    { Add(p.Entry, "news_entry", "Medium", Medium, n, $"entry {(p.Entry - nt).TotalSeconds:+0;-0}s from news"); break; }

                // Light: each trade over the daily count.
                if (n > s.MaxTradesPerDay)
                    Add(p.Entry, "over_trade_count", "Light", Light, n, $"trade #{n} (plan {s.MaxTradesPerDay}/day)");

                // Light: outside planned hours.
                if (s.PlannedStart.HasValue && s.PlannedEnd.HasValue)
                {
                    var tod = nyTimeOfDay(p.Entry);
                    var inside = s.PlannedStart <= s.PlannedEnd
                        ? tod >= s.PlannedStart && tod <= s.PlannedEnd
                        : tod >= s.PlannedStart || tod <= s.PlannedEnd;
                    if (!inside) Add(p.Entry, "outside_hours", "Light", Light, n, $"entry {tod:hh\\:mm} NY outside plan");
                }

                closed += p.Pnl;
            }

            // Live events (no stop / stop moved away): each rule counts once per trade, so one messy trade
            // can't wipe out the whole day by itself.
            if (live != null)
                foreach (var e in live)
                    if (e.Points >= 0 || !ev.Any(x => x.Rule == e.Rule && x.Trade == e.Trade && e.Trade > 0)) ev.Add(e);

            // Bonus +10: stopped at the profit target or profit lock (no entry after reaching it).
            var stoppedAtTarget = false;
            if (s.DailyTarget > 0)
            {
                decimal run = 0; DateTime? hitAt = null;
                foreach (var p in today) { run += p.Pnl; if (hitAt == null && run >= s.DailyTarget) hitAt = p.Exit; }
                stoppedAtTarget = hitAt.HasValue && !today.Any(p => p.Entry > hitAt.Value);
            }
            if (lockCalled || stoppedAtTarget)
                Add(today.Count > 0 ? today[today.Count - 1].Exit : DateTime.UtcNow, "stopped_at_target", "Bonus", 10, 0,
                    lockCalled ? "stopped at profit lock" : "stopped at daily target");

            // Bonus up to +10: red day stopped short of the loss limit, scaled by distance (only once the day is over).
            if (dayOver && dayClosedPnl < 0 && s.DailyLossLimit > 0 && -dayClosedPnl < s.DailyLossLimit)
            {
                var pts = (int)Math.Round(10 * (double)(1 - (-dayClosedPnl) / s.DailyLossLimit));
                if (pts > 0)
                    Add(today.Count > 0 ? today[today.Count - 1].Exit : DateTime.UtcNow, "red_day_stopped", "Bonus", pts, 0,
                        $"red day {dayClosedPnl:0} stopped short of -{s.DailyLossLimit:0}");
            }

            // Bonus: +UnusedTradePts for each planned trade not taken (capped), on a day with at least one trade.
            if (s.UnusedTradePts > 0 && today.Count > 0 && today.Count < s.MaxTradesPerDay)
            {
                var left = s.MaxTradesPerDay - today.Count;
                Add(today[today.Count - 1].Exit, "unused_trades", "Bonus", Math.Min(s.UnusedTradeCap > 0 ? s.UnusedTradeCap : int.MaxValue, s.UnusedTradePts * left), 0,
                    $"{left} of {s.MaxTradesPerDay} planned trades not taken");
            }
            // Bonus: pre-session prep done (Dead Short Diary checklist).
            if (s.PrepDone && s.PrepPts > 0)
                Add(today.Count > 0 ? today[0].Entry : DateTime.UtcNow, "prep_done", "Bonus", s.PrepPts, 0, "pre-session checklist done");

            return ev.OrderBy(e => e.Utc).ToList();
        }

        /// <summary>Per-trade penalties are doubled: a trade with no stop scores 60, two Heavy breaks score 20.</summary>
        public const int TradeWeight = 2;

        /// <summary>
        /// Per-trade score (2026-12-07): each trade starts at 100 and loses TradeWeight x its own penalties (floor 0).
        /// Day = average of its trades + bonuses + any penalty not tied to a trade, clamped 0..100.
        /// A day with no trades = 100 (+/- day-level events). Weekly/longer = trade-weighted average of day scores.
        /// </summary>
        public static DiscScore ScoreDay(IEnumerable<DiscEvent> ev, int trades)
        {
            var list = ev.ToList();
            var n = Math.Max(trades, list.Where(e => e.Points < 0 && e.Trade > 0).Select(e => e.Trade).DefaultIfEmpty(0).Max());
            var per = new int[n];
            for (var i = 0; i < n; i++)
                per[i] = Math.Max(0, 100 + TradeWeight * list.Where(e => e.Trade == i + 1 && e.Points < 0).Sum(e => e.Points));
            var extra = list.Where(e => e.Points > 0 || e.Trade <= 0 || e.Trade > n).Sum(e => e.Points);
            double baseScore = n > 0 ? per.Average() : 100;
            var score = (int)Math.Round(Math.Max(0, Math.Min(100, baseScore + extra)));
            return new DiscScore { Score = score, Trades = n, Clean = per.Count(x => x == 100), TradeScores = per };
        }

        public static int Score(IEnumerable<DiscEvent> ev, int trades) => ScoreDay(ev, trades).Score;

        /// <summary>Dates whose pre-session checklist has every playbook item ticked (default items if the playbook has none).</summary>
        public static HashSet<string> ReadPrepDays(byte[] json)
        {
            var days = new HashSet<string>();
            using var doc = JsonDocument.Parse(json);
            var st = doc.RootElement.TryGetProperty("state", out var s) ? s : doc.RootElement;
            var ids = new List<string>();
            if (st.TryGetProperty("settings", out var set) && set.TryGetProperty("playbook", out var pb) && pb.TryGetProperty("preRoutine", out var pr) && pr.ValueKind == JsonValueKind.Array)
                foreach (var r in pr.EnumerateArray())
                    if (r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) ids.Add(id.GetString());
            if (ids.Count == 0) ids.AddRange(new[] { "system", "mental", "levels", "observe" });
            if (!st.TryGetProperty("diary", out var diary) || diary.ValueKind != JsonValueKind.Object) return days;
            foreach (var d in diary.EnumerateObject())
            {
                if (!d.Value.TryGetProperty("pre", out var pre) || !pre.TryGetProperty("routine", out var rt) || rt.ValueKind != JsonValueKind.Object) continue;
                if (ids.All(i => rt.TryGetProperty(i, out var v) && v.ValueKind == JsonValueKind.True)) days.Add(d.Name);
            }
            return days;
        }
    }

    public sealed class DiscScore
    {
        public int Score = 100, Trades, Clean;
        public int[] TradeScores = new int[0];
    }

    /// <summary>Trailing daily profit lock on closed-trade P&L.</summary>
    public static class ProfitLock
    {
        /// <summary>
        /// Floor after each close: once the best closed day P&L reaches startAt, floor = best x pct/100.
        /// The best only changes on a winning close, so the floor ratchets up and never down. Null = not armed.
        /// </summary>
        public static decimal? Floor(IEnumerable<decimal> closedPnlInOrder, decimal startAt, decimal pct)
        {
            decimal run = 0, best = 0;
            foreach (var p in closedPnlInOrder) { run += p; if (run > best) best = run; }
            if (startAt <= 0 || best < startAt) return null;
            return Math.Round(best * pct / 100m, 2);
        }
    }

    public sealed class TrailSettings
    {
        public decimal Offset = 10, Step = 1;              // points
        // Advanced
        public bool TightenNearTp; public decimal TpPct = 90; public decimal TightOffset = 4;
        public bool SwingAfterTrigger; public int SwingBars = 3; public decimal SwingPast = 0.5m;
        public bool DeltaFlip; public decimal DeltaFlipMin = 300;
        public bool DefendLevels; public decimal DefendDeltaMin = 150; public int DefendLookbackBars = 10;
        public bool BigTrade; public decimal BigTradeSize = 30; public decimal BigTradeOffset = 2;
        public decimal MinGap = 1;                          // never put the stop closer than this to price
    }

    public sealed class TrailInputs
    {
        public int Dir;                        // +1 long, -1 short
        public decimal Entry, Price, Best;     // Best = best price since the trail started
        public decimal? CurrentStop, Tp;
        public decimal? SwingLevel;            // nearest swing low (long) / high (short) behind price
        public decimal? LastBarDelta;          // last closed bar
        public decimal? DefendLevel;           // strongest defending-delta level behind price
        public decimal? BigTradePrice;         // latest big trade in our direction since start
        public decimal Tick = 0.25m;
    }

    public static class TrailCalc
    {
        /// <summary>
        /// Returns the new stop, or null to leave it. Each enabled rule proposes a stop; the tightest wins.
        /// The stop only moves tighter, by at least Step, and never within MinGap of price.
        /// </summary>
        public static decimal? Next(TrailSettings s, TrailInputs x, out string why)
        {
            why = null;
            var d = x.Dir;
            var offset = s.Offset;
            var reason = "offset";

            var triggered = false;
            if (x.Tp.HasValue && (x.Tp.Value - x.Entry) * d > 0)
            {
                var prog = (x.Price - x.Entry) / (x.Tp.Value - x.Entry);
                triggered = prog * 100 >= s.TpPct;
            }
            if (s.TightenNearTp && triggered) { offset = Math.Min(offset, s.TightOffset); reason = $"{s.TpPct:0}% to TP"; }
            if (s.DeltaFlip && x.LastBarDelta.HasValue && x.LastBarDelta.Value * d <= -s.DeltaFlipMin)
            { offset = Math.Min(offset, s.TightOffset); reason = "delta flip"; }

            var cands = new List<(decimal p, string r)> { (x.Best - d * offset, reason) };
            if (s.SwingAfterTrigger && triggered && x.SwingLevel.HasValue) cands.Add((x.SwingLevel.Value - d * s.SwingPast, "swing"));
            if (s.DefendLevels && x.DefendLevel.HasValue) cands.Add((x.DefendLevel.Value - d * x.Tick, "defended level"));
            if (s.BigTrade && x.BigTradePrice.HasValue) cands.Add((x.BigTradePrice.Value - d * s.BigTradeOffset, "big trade"));

            // Tightest = highest for a long, lowest for a short, but never within MinGap of price.
            var limit = x.Price - d * s.MinGap;
            decimal? best = null; string bestWhy = null;
            foreach (var (p, r) in cands)
            {
                var q = (p - limit) * d > 0 ? limit : p;
                if (best == null || (q - best.Value) * d > 0) { best = q; bestWhy = r; }
            }
            if (best == null) return null;
            var stop = RoundAway(best.Value, x.Tick, d);
            if (x.CurrentStop.HasValue && (stop - x.CurrentStop.Value) * d < Math.Max(x.Tick, s.Step)) return null; // only tighter, by a step
            why = bestWhy;
            return stop;
        }

        /// <summary>Round to tick, away from price (down for a long's stop, up for a short's).</summary>
        public static decimal RoundAway(decimal p, decimal tick, int dir)
        {
            if (tick <= 0) return p;
            var n = p / tick;
            return (dir > 0 ? Math.Floor(n) : Math.Ceiling(n)) * tick;
        }
    }

    // CME quarterly equity index futures (NQ, ES, YM, RTY...): expire the 3rd Friday of Mar / Jun / Sep / Dec at 9:30 NY;
    // volume rolls to the next contract on the Thursday 8 days before (CME's roll date). Dates are NY calendar dates.
    public static class RollCalendar
    {
        public static readonly char[] MonthCodes = { 'F', 'G', 'H', 'J', 'K', 'M', 'N', 'Q', 'U', 'V', 'X', 'Z' };

        public static DateTime Expiry(int year, int month)
        {
            var d = new DateTime(year, month, 1);
            while (d.DayOfWeek != DayOfWeek.Friday) d = d.AddDays(1);
            return d.AddDays(14);
        }

        public static DateTime RollDate(int year, int month) => Expiry(year, month).AddDays(-8);

        // The front contract on this NY date: the first quarterly whose expiry is today or later.
        public static (int year, int month) Front(DateTime nyDate)
        {
            var y = nyDate.Year; var m = (nyDate.Month + 2) / 3 * 3;
            if (nyDate.Date > Expiry(y, m)) { m += 3; if (m > 12) { m = 3; y++; } }
            return (y, m);
        }

        public static (int year, int month) Next(int year, int month) => month == 12 ? (year + 1, 3) : (year, month + 3);

        // "NQZ26" (yearDigits 2) or "NQZ6" (1).
        public static string Code(string root, int year, int month, int yearDigits = 2) =>
            root + MonthCodes[month - 1] + (yearDigits == 1 ? (year % 10).ToString() : (year % 100).ToString("00"));

        // Parse "NQZ6", "NQZ26", "MNQH27"; false for continuous names like "NQ".
        public static bool TryParse(string name, int refYear, out string root, out int year, out int month, out int yearDigits)
        {
            root = ""; year = month = yearDigits = 0;
            var m = System.Text.RegularExpressions.Regex.Match(name ?? "", @"^([A-Z0-9]*?[A-Z])([FGHJKMNQUVXZ])(\d{1,2})$");
            if (!m.Success) return false;
            root = m.Groups[1].Value; month = Array.IndexOf(MonthCodes, m.Groups[2].Value[0]) + 1;
            var yy = int.Parse(m.Groups[3].Value); yearDigits = m.Groups[3].Value.Length;
            if (yearDigits == 2) year = 2000 + yy;
            else { year = refYear - refYear % 10 + yy; if (year < refYear - 1) year += 10; }
            return true;
        }
    }
}
