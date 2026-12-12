// Contract roll on the alerts ticker (2026-12-07). CME quarterly roll: volume moves to the next contract on the Thursday
// 8 days before the 3rd-Friday expiry. A countdown sits in the rotation from N days before the roll until expiry;
// alerts on roll day and expiry day; and a warning when the chart is on an old contract after the roll.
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
        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Contract roll", GroupName = "Contract roll", Order = 60, Description = "Countdown to the quarterly roll (Thursday 8 days before the 3rd-Friday expiry), alerts on roll day and expiry day. Hover it for the dates.")]
        public bool FeedRoll { get; set; } = true;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Show from (days before the roll)", GroupName = "Contract roll", Order = 61)][Range(1, 30)]
        public int RollWarnDays { get; set; } = 7;

        [Tab(TabName = "Ticker", TabOrder = 2)][Display(Name = "Warn if the chart is on an old contract", GroupName = "Contract roll", Order = 62, Description = "Once a day, when this chart's contract (e.g. NQZ6) is older than the one you should be trading. Continuous charts (NQ) are fine.")]
        public bool RollChartWarn { get; set; } = true;

        private FeedItem _feedRoll;

        private sealed class RollInfo
        {
            public DateTime Ny, RollDate, Expiry;
            public string Cur, Nxt;
            public int DaysToRoll => (int)(RollDate - Ny).TotalDays;
        }

        private (string root, int digits, int y, int m, bool parsed) ChartContract(int refYear)
        {
            var name = "";
            try { name = (InstrumentInfo?.Instrument ?? "").Trim().ToUpperInvariant(); } catch { }
            if (RollCalendar.TryParse(name, refYear, out var root, out var y, out var m, out var dg)) return (root, dg, y, m, true);
            var letters = new string(name.TakeWhile(char.IsLetter).ToArray());
            return (letters.Length is >= 1 and <= 4 ? letters : "NQ", 2, 0, 0, false);
        }

        private RollInfo Roll(DateTime nowUtc)
        {
            var ny = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, NyTz).Date;
            var (fy, fm) = RollCalendar.Front(ny);
            var (ny2, nm) = RollCalendar.Next(fy, fm);
            var (root, dg, _, _, _) = ChartContract(ny.Year);
            return new RollInfo { Ny = ny, RollDate = RollCalendar.RollDate(fy, fm), Expiry = RollCalendar.Expiry(fy, fm),
                Cur = RollCalendar.Code(root, fy, fm, dg), Nxt = RollCalendar.Code(root, ny2, nm, dg) };
        }

        private bool RollInWindow(DateTime now)
        {
            var r = Roll(now);
            return r.Ny >= r.RollDate.AddDays(-RollWarnDays) && r.Ny <= r.Expiry;
        }

        private static string Day(DateTime d) => d.ToString("ddd MMM d", Inv);

        private FeedItem RollItem() => new FeedItem
        {
            Utc = DateTime.MaxValue,
            Hover = "Contract roll",
            Live = t =>
            {
                var r = Roll(t);
                _feedRoll.Hover = $"Roll: volume moves from {r.Cur} to {r.Nxt} on {Day(r.RollDate)}; {r.Cur} expires {Day(r.Expiry)} at 9:30 NY.";
                if (r.Ny < r.RollDate)
                    return new List<(string, Color)> { ("Roll ", DimColor), (Day(r.RollDate), TextColor), ($" → {r.Nxt}", WarnColor),
                        ($"  in {r.DaysToRoll}d", DimColor) };
                if (r.Ny == r.RollDate)
                    return new List<(string, Color)> { ("Roll ", DimColor), ("TODAY", WarnColor), ($" → trade {r.Nxt}", TextColor) };
                return new List<(string, Color)> { ("Rolled ", DimColor), ($"→ {r.Nxt}", GoodColor),
                    ($"  {r.Cur} expires {(r.Ny == r.Expiry ? "today 9:30" : Day(r.Expiry))}", DimColor) };
            }
        };

        // Called from FeedExtras.
        private void RollAlerts(DateTime now, bool first)
        {
            if (!FeedRoll) return;
            var r = Roll(now);
            if (r.Ny == r.RollDate && _feedSeen.Add("roll|" + r.RollDate.Ticks) && !first)
                FeedPush(Item(now, $"Roll day: volume moves from {r.Cur} to {r.Nxt}", ("Roll ", DimColor), ("TODAY", WarnColor), ($" → trade {r.Nxt}", TextColor)));
            if (r.Ny == r.Expiry && _feedSeen.Add("exp|" + r.Expiry.Ticks) && !first)
                FeedPush(Item(now, $"{r.Cur} expires today at 9:30 NY", (r.Cur + " ", DimColor), ("EXPIRES TODAY", WarnColor), (" 9:30 NY", TextColor)));

            // Chart on an old contract: pushed even on the first look, once a day.
            if (!RollChartWarn) return;
            var (root, dg, cy, cm, parsed) = ChartContract(r.Ny.Year);
            if (!parsed) return;
            var (fy, fm) = RollCalendar.Front(r.Ny);
            var should = r.Ny >= r.RollDate ? RollCalendar.Next(fy, fm) : (fy, fm);
            if (cy * 12 + cm < should.Item1 * 12 + should.Item2 && _feedSeen.Add("rollchart|" + r.Ny.Ticks))
            {
                var chart = RollCalendar.Code(root, cy, cm, dg); var want = RollCalendar.Code(root, should.Item1, should.Item2, dg);
                FeedPush(Item(now, $"This chart is on {chart}; the active contract is {want}", ("Chart ", BadColor), ($"on {chart}", BadColor), ($" → switch to {want}", WarnColor)));
            }
        }
    }
}
