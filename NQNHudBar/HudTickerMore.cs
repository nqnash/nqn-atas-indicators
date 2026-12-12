// More ticker items (2026-12-07):
//   - Flat-by warning: firm's "be flat by" time (FirmRules.json FlatBy, NY) while you hold a position; earlier on early-close days
//   - Floor distance: equity within $X (and half of it) of the drawdown floor
//   - Consistency: today's share of total profit nearing / over the plan's limit; eval target reached
//   - Prep levels: price at yesterday's VAH / VAL / POC / high / low, overnight high / low, naked POCs (MP Core prep file)
//   - CME holidays and early closes (Holidays.json, editable)
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using OFT.Attributes;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        // ---- Risk ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Flat-by-close warning", GroupName = "Risk", Order = 23, Description = "While you're in a position: warnings before your firm's 'be flat by' time (FlatBy in FirmRules.json, NY time), and if you're still in after it. Earlier on early-close days.")]
        public bool FeedFlatBy { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Flat-by: first warning (min before)", GroupName = "Risk", Order = 24, Description = "A second warning comes 2 minutes before.")][Range(1, 120)]
        public int FlatByWarnMinutes { get; set; } = 10;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Close to the drawdown floor", GroupName = "Risk", Order = 25, Description = "When equity gets within the $ below of the floor, and again at half of it. Once a day each.")]
        public bool FeedFloor { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Floor warning at ($ away)", GroupName = "Risk", Order = 26)][Range(0, 100000)]
        public decimal FloorWarnDollars { get; set; } = 500;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Consistency at risk", GroupName = "Risk", Order = 27, Description = "When today's profit nears the plan's consistency limit as a share of total profit, and when it goes over.")]
        public bool FeedConsistency { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Consistency: warn this many % before", GroupName = "Risk", Order = 28)][Range(0, 50)]
        public int ConsistencyWarnPts { get; set; } = 5;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Eval target reached", GroupName = "Risk", Order = 29)]
        public bool FeedPassTarget { get; set; } = true;

        // ---- Sessions ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "CME holidays + early closes", GroupName = "Sessions", Order = 35, Description = "In the rotation from the days below ahead; alerts on the day and before an early close. Dates in ATAS/NQN/Holidays.json (editable).")]
        public bool FeedHolidays { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Holidays: show days ahead", GroupName = "Sessions", Order = 36)][Range(0, 30)]
        public int HolidayDaysAhead { get; set; } = 3;

        // ---- Levels ----
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Prep levels touched", GroupName = "Levels", Order = 70, Description = "Price at yesterday's VAH / VAL / POC / high / low, from the MP Core prep file (ATAS/NQN/Prep). Once per level until price moves away again.")]
        public bool FeedPrepLevels { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Include overnight high / low", GroupName = "Levels", Order = 71, Description = "Only during the NY session (they're still forming overnight).")]
        public bool FeedPrepOvernight { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Include naked POCs", GroupName = "Levels", Order = 72)]
        public bool FeedPrepNpoc { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Touch distance (points)", GroupName = "Levels", Order = 73)][Range(0, 50)]
        public decimal PrepTouchPts { get; set; } = 1;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Re-arm after moving away (points)", GroupName = "Levels", Order = 74)][Range(1, 500)]
        public decimal PrepRearmPts { get; set; } = 15;

        private DateTime NyNow(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, NyTz);

        private void MoreAlerts(DateTime now, Snap s, bool first)
        {
            // Safety items push even on the first look of the day (once each).
            void Safe(string key, Func<FeedItem> make) { if (_feedSeen.Add(key)) FeedPush(make()); }
            var ny = NyNow(now);
            var day = ny.ToString("yyyy-MM-dd", Inv);

            // Flat by.
            decimal q = 0;
            try { q = TradingManager?.Position?.Volume ?? 0; } catch { }
            if (FeedFlatBy && q != 0 && s.HasAccount && ny.DayOfWeek != DayOfWeek.Saturday && ny.DayOfWeek != DayOfWeek.Sunday)
            {
                var flat = FlatByToday(s, ny, out var why);
                if (flat.HasValue)
                {
                    var left = flat.Value - ny;
                    var at = flat.Value.ToString("h:mm", Inv);
                    if (left <= TimeSpan.Zero && left > TimeSpan.FromMinutes(-60))
                        Safe("flatpast|" + day, () => Item(now, $"Past your flat-by time ({at} NY, {why}) and still in a position", ("FLAT BY ", BadColor), ($"{at} PASSED", BadColor), (" - close it", WarnColor)));
                    else if (left > TimeSpan.Zero && left <= TimeSpan.FromMinutes(2))
                        Safe("flat2|" + day, () => Item(now, $"Be flat by {at} NY ({why}): {Fmt(left)} left", ("FLAT BY ", BadColor), ($"{at} in {Fmt(left)}", BadColor)));
                    else if (left > TimeSpan.Zero && left <= TimeSpan.FromMinutes(FlatByWarnMinutes))
                        Safe("flat1|" + day, () => Item(now, $"Be flat by {at} NY ({why}): {Fmt(left)} left", ("Flat by ", WarnColor), ($"{at} in {Fmt(left)}", WarnColor)));
                }
            }

            // Floor distance.
            if (FeedFloor && FloorWarnDollars > 0 && s.HasAccount && s.Floor.HasValue && s.Equity > 0)
            {
                var away = s.Equity - s.Floor.Value;
                if (away <= FloorWarnDollars / 2)
                    Safe("floor2|" + day, () => Item(now, $"Equity {Money(away)} above the drawdown floor {Money(s.Floor.Value)}", ("Floor ", BadColor), ($"{Money(away)} away", BadColor)));
                else if (away <= FloorWarnDollars)
                    Safe("floor1|" + day, () => Item(now, $"Equity {Money(away)} above the drawdown floor {Money(s.Floor.Value)}", ("Floor ", WarnColor), ($"{Money(away)} away", WarnColor)));
            }

            // Consistency: today's share of total profit (loaded history + today live).
            if (FeedConsistency && s.Consistency.HasValue && s.Consistency.Value > 0 && s.DayPnl > 0)
            {
                var total = s.PastDays.Sum(d => d.pnl) + s.DayPnl;
                if (total > 0)
                {
                    var share = s.DayPnl / total * 100m; var lim = s.Consistency.Value;
                    if (share >= lim)
                        Safe("cons2|" + day, () => Item(now, $"Today {Money(s.DayPnl, true)} = {share:0}% of total profit {Money(total)} (limit {lim:0}%)", ("Consistency ", BadColor), ($"{share:0}% over {lim:0}%", BadColor)));
                    else if (share >= lim - ConsistencyWarnPts)
                        Safe("cons1|" + day, () => Item(now, $"Today {Money(s.DayPnl, true)} = {share:0}% of total profit {Money(total)} (limit {lim:0}%)", ("Consistency ", WarnColor), ($"{share:0}% of {lim:0}%", WarnColor)));
                }
            }

            // Eval target.
            if (FeedPassTarget && s.Target.HasValue && s.Equity > 0 && s.Equity >= s.Target.Value)
                Safe("pass|" + s.Account, () => Item(now, $"Account target {Money(s.Target.Value)} reached (equity {Money(s.Equity)})", ("Target ", DimColor), ("REACHED ", ProfitColor), (Money(s.Equity), ProfitColor)));

            // Holidays: on the day + before an early close.
            if (FeedHolidays)
            {
                var h = HolidayOn(ny.Date);
                if (h != null)
                {
                    if (h.Closed) Once2("hol|" + day, first, () => Item(now, $"CME closed today: {h.Name}", ("Holiday ", WarnColor), ($"{h.Name}: closed", TextColor)));
                    else if (h.CloseAt.HasValue)
                    {
                        var close = ny.Date + h.CloseAt.Value; var left = close - ny;
                        var at = DateTime.Today.Add(h.CloseAt.Value).ToString("h:mm", Inv);
                        Once2("hol|" + day, first, () => Item(now, $"Early close today {at} NY ({h.Name})", ("Early close ", WarnColor), ($"{at} NY", TextColor), ($"  {h.Name}", DimColor)));
                        if (left > TimeSpan.Zero && left <= TimeSpan.FromMinutes(Math.Max(SessionWarnMinutes, 1)))
                            Safe("holc|" + day, () => Item(now, $"Early close at {at} NY in {Fmt(left)}", ("Early close ", WarnColor), ($"in {Fmt(left)}", WarnColor)));
                    }
                }
            }

            PrepLevelAlerts(now, ny);
        }

        private void Once2(string key, bool first, Func<FeedItem> make) { if (_feedSeen.Add(key) && !first) FeedPush(make()); }

        private DateTime? FlatByToday(Snap s, DateTime ny, out string why)
        {
            why = "";
            DateTime? flat = null;
            var p = FirmRuleFor(s.Account, null, s.Balance).plan;
            if (p != null && TimeSpan.TryParse(p.FlatBy ?? "", CultureInfo.InvariantCulture, out var fb)) { flat = ny.Date + fb; why = p.Label; }
            var h = HolidayOn(ny.Date);
            if (h?.CloseAt != null && (flat == null || ny.Date + h.CloseAt.Value < flat)) { flat = ny.Date + h.CloseAt.Value; why = "early close, " + h.Name; }
            return flat;
        }

        // ================= Holidays =================
        public sealed class HolidayRow
        {
            public string Date { get; set; } = "";    // yyyy-MM-dd (NY)
            public string Name { get; set; } = "";
            public string Close { get; set; } = "";   // "13:00" NY = early close / halt; "closed"
        }
        private sealed class Hol { public DateTime Date; public string Name; public bool Closed; public TimeSpan? CloseAt; }

        private static string HolPath => Path.Combine(Dir, "Holidays.json");
        private List<Hol> _hols; private DateTime _holMtime, _holChecked;
        private readonly object _holLock = new object();
        private FeedItem _feedHol;

        // CME equity index futures (NQ / ES), NY times. Early closes are the 12:00 / 12:15 CT halts. Check against CME's holiday calendar.
        private static List<HolidayRow> DefaultHolidays() => new List<HolidayRow>
        {
            new HolidayRow { Date = "2026-12-24", Name = "Christmas Eve", Close = "13:15" },
            new HolidayRow { Date = "2026-12-25", Name = "Christmas", Close = "closed" },
            new HolidayRow { Date = "2027-01-01", Name = "New Year's Day", Close = "closed" },
            new HolidayRow { Date = "2027-01-18", Name = "Martin Luther King Jr. Day", Close = "13:00" },
            new HolidayRow { Date = "2027-02-15", Name = "Presidents Day", Close = "13:00" },
            new HolidayRow { Date = "2027-03-26", Name = "Good Friday", Close = "closed" },
            new HolidayRow { Date = "2027-05-31", Name = "Memorial Day", Close = "13:00" },
            new HolidayRow { Date = "2027-06-18", Name = "Juneteenth (observed)", Close = "13:00" },
            new HolidayRow { Date = "2027-07-05", Name = "Independence Day (observed)", Close = "13:00" },
            new HolidayRow { Date = "2027-09-06", Name = "Labor Day", Close = "13:00" },
            new HolidayRow { Date = "2027-11-25", Name = "Thanksgiving", Close = "13:00" },
            new HolidayRow { Date = "2027-11-26", Name = "Day after Thanksgiving", Close = "13:15" },
            new HolidayRow { Date = "2027-12-24", Name = "Christmas (observed)", Close = "closed" },
        };

        private List<Hol> Holidays()
        {
            lock (_holLock)
            {
                var now = DateTime.UtcNow;
                if (_hols != null && now - _holChecked < TimeSpan.FromSeconds(30)) return _hols;
                _holChecked = now;
                try
                {
                    if (!File.Exists(HolPath))
                    {
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(HolPath, JsonSerializer.Serialize(DefaultHolidays(), new JsonSerializerOptions { WriteIndented = true }));
                    }
                    var mt = File.GetLastWriteTimeUtc(HolPath);
                    if (_hols == null || mt != _holMtime)
                    {
                        _hols = Parse(JsonSerializer.Deserialize<List<HolidayRow>>(File.ReadAllText(HolPath)) ?? new List<HolidayRow>());
                        _holMtime = mt;
                    }
                }
                catch { _hols ??= Parse(DefaultHolidays()); }
                return _hols;
            }

            static List<Hol> Parse(List<HolidayRow> rows) => rows.Select(r =>
            {
                if (!DateTime.TryParseExact(r.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return null;
                var closed = (r.Close ?? "").Trim().Equals("closed", StringComparison.OrdinalIgnoreCase);
                TimeSpan? at = !closed && TimeSpan.TryParse(r.Close ?? "", CultureInfo.InvariantCulture, out var t) ? t : (TimeSpan?)null;
                return new Hol { Date = d.Date, Name = r.Name, Closed = closed, CloseAt = at };
            }).Where(h => h != null && (h.Closed || h.CloseAt.HasValue)).OrderBy(h => h.Date).ToList();
        }

        private Hol HolidayOn(DateTime nyDate) => Holidays().FirstOrDefault(h => h.Date == nyDate.Date);

        private Hol NextHoliday(DateTime utc)
        {
            var d = NyNow(utc).Date;
            return Holidays().FirstOrDefault(h => h.Date >= d && h.Date <= d.AddDays(HolidayDaysAhead));
        }

        private FeedItem HolidayItem() => new FeedItem
        {
            Utc = DateTime.MaxValue, Hover = "CME holiday",
            Live = t =>
            {
                var h = NextHoliday(t);
                if (h == null) return new List<(string, Color)> { ("No holiday", DimColor) };
                var today = h.Date == NyNow(t).Date;
                var when = today ? "today" : h.Date.ToString("ddd MMM d", Inv);
                _feedHol.Hover = $"{h.Name}: {(h.Closed ? "CME equity futures closed" : $"early close {DateTime.Today.Add(h.CloseAt.Value):h:mm} NY")} ({h.Date:ddd MMM d}). Dates in Holidays.json.";
                return h.Closed
                    ? new List<(string, Color)> { ("Closed ", WarnColor), (when, TextColor), ($"  {h.Name}", DimColor) }
                    : new List<(string, Color)> { ("Early close ", WarnColor), ($"{when} {DateTime.Today.Add(h.CloseAt.Value):h:mm}", TextColor), ($"  {h.Name}", DimColor) };
            }
        };

        // ================= Prep levels =================
        private sealed class PrepLevel { public string Name; public decimal Price; public bool Overnight; public bool Armed = true; }
        private List<PrepLevel> _prep; private string _prepFile, _prepDay; private DateTime _prepMtime, _prepChecked;
        private decimal _prepLastPx;

        private void PrepLevelAlerts(DateTime now, DateTime ny)
        {
            if (!FeedPrepLevels) return;
            var px = _lastPrice;
            if (px <= 0) return;
            LoadPrep(now, ny);
            var levels = _prep;
            if (levels == null || levels.Count == 0) { _prepLastPx = px; return; }
            var prev = _prepLastPx > 0 ? _prepLastPx : px;
            _prepLastPx = px;
            var rth = ny.TimeOfDay >= new TimeSpan(9, 30, 0) && ny.TimeOfDay < new TimeSpan(16, 0, 0);
            var lo = Math.Min(prev, px) - PrepTouchPts; var hi = Math.Max(prev, px) + PrepTouchPts;
            foreach (var l in levels)
            {
                if (l.Overnight && (!FeedPrepOvernight || !rth)) continue;
                if (!l.Armed) { if (Math.Abs(px - l.Price) >= PrepRearmPts) l.Armed = true; continue; }
                if (l.Price < lo || l.Price > hi) continue;
                l.Armed = false;
                var fromAbove = prev > l.Price;
                FeedPush(Item(now, $"Price {px.ToString("N2", Inv)} at {l.Name} {l.Price.ToString("N2", Inv)} (from {(fromAbove ? "above" : "below")})",
                    ("At ", DimColor), (l.Name + " ", WarnColor), (l.Price.ToString("N2", Inv), TextColor), (fromAbove ? "  from above" : "  from below", DimColor)));
            }
        }

        private void LoadPrep(DateTime now, DateTime ny)
        {
            // Trading day: after 18:00 NY the session just closed is "previous day".
            var day = (ny.Hour >= 18 ? ny.Date.AddDays(1) : ny.Date).ToString("yyyy-MM-dd", Inv);
            if (_prep != null && now - _prepChecked < TimeSpan.FromSeconds(30) && _prepDay == day) return;
            _prepChecked = now;
            try
            {
                var dir = Path.Combine(Dir, "Prep");
                if (!Directory.Exists(dir)) { _prep = null; return; }
                var root = ChartContract(ny.Year).root;
                var files = new DirectoryInfo(dir).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                var file = files.FirstOrDefault(f => f.Name.StartsWith(root + "_", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
                if (file == null) { _prep = null; return; }
                if (_prep != null && file.FullName == _prepFile && file.LastWriteTimeUtc == _prepMtime && _prepDay == day) return;

                using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
                var r = doc.RootElement;
                var list = new List<PrepLevel>();
                decimal? Num(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : (decimal?)null;
                void Add(string name, decimal? p, bool on = false) { if (p.HasValue && p.Value > 0) list.Add(new PrepLevel { Name = name, Price = p.Value, Overnight = on }); }

                if (r.TryGetProperty("sessions", out var ss) && ss.ValueKind == JsonValueKind.Array)
                {
                    var prev = ss.EnumerateArray().Where(e => e.TryGetProperty("date", out var d) && string.CompareOrdinal(d.GetString(), day) < 0)
                        .LastOrDefault();
                    if (prev.ValueKind == JsonValueKind.Object)
                    {
                        Add("PD VAH", Num(prev, "vah")); Add("PD POC", Num(prev, "poc")); Add("PD VAL", Num(prev, "val"));
                        Add("PD high", Num(prev, "high")); Add("PD low", Num(prev, "low"));
                    }
                }
                if (r.TryGetProperty("overnight", out var on) && on.ValueKind == JsonValueKind.Object)
                { Add("ON high", Num(on, "high"), true); Add("ON low", Num(on, "low"), true); }
                if (FeedPrepNpoc && r.TryGetProperty("openRefs", out var refs) && refs.ValueKind == JsonValueKind.Array)
                    foreach (var e in refs.EnumerateArray())
                        if (e.TryGetProperty("kind", out var k) && k.GetString() == "NakedPoc" && !(e.TryGetProperty("touched", out var t) && t.ValueKind == JsonValueKind.True))
                            Add("nPOC " + (e.TryGetProperty("date", out var d) ? d.GetString()?.Substring(5) : ""), Num(e, "lo"));

                // Merge levels within a tick or two: "PD VAH + nPOC 12-04".
                var merged = new List<PrepLevel>();
                foreach (var l in list.OrderBy(l => l.Price))
                {
                    var m = merged.LastOrDefault();
                    if (m != null && Math.Abs(m.Price - l.Price) <= 0.5m && m.Overnight == l.Overnight) m.Name += " + " + l.Name;
                    else merged.Add(l);
                }
                // Keep "armed" state for levels that didn't change.
                if (_prep != null)
                    foreach (var l in merged) { var o = _prep.FirstOrDefault(x => x.Price == l.Price); if (o != null) l.Armed = o.Armed; }
                _prep = merged; _prepFile = file.FullName; _prepMtime = file.LastWriteTimeUtc; _prepDay = day;
            }
            catch { }
        }
    }
}
