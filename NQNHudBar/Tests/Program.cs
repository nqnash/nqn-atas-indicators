using System;
using System.Collections.Generic;
using System.Linq;
using JakeIndicators;

static class Program
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) _fail++; }
    static readonly DateTime D = new DateTime(2026, 12, 3, 14, 30, 0, DateTimeKind.Utc); // 9:30 NY
    static LotIn L(int openMin, int closeMin, decimal px, decimal vol, int dir, decimal pnl) =>
        new LotIn { Open = D.AddMinutes(openMin), Close = D.AddMinutes(closeMin), OpenPrice = px, Volume = vol, Dir = dir, Pnl = pnl };
    static TimeSpan Ny(DateTime t) => t.AddHours(-5).TimeOfDay;

    static List<DiscEvent> Eval(List<LotIn> lots, DisciplineSettings s = null, IList<DateTime> news = null, bool dayOver = false, bool lockCalled = false)
    {
        var pos = Positions.Build(lots);
        return DisciplineRules.Evaluate(pos, s ?? new DisciplineSettings { DailyLossLimit = 1000 }, news ?? new List<DateTime>(), Ny, dayOver, lockCalled, pos.Sum(p => p.Pnl), null);
    }

    static int Main()
    {
        // Positions: overlapping same-direction lots merge; size = most open at once.
        var p = Positions.Build(new[] { L(0, 10, 100, 1, 1, 50), L(2, 10, 99, 2, 1, 80), L(20, 25, 105, 1, -1, -30) }.ToList());
        Check(p.Count == 2 && p[0].Size == 3 && p[0].FirstSize == 1 && p[1].Dir == -1, "positions merge scale-ins, keep sizes");

        // Clean day: no events, score 100.
        var ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, 200) });
        Check(ev.Count == 0 && DisciplineRules.Score(ev, 1) == 100, "clean day = 100");

        // Add to loser (long, added lower) = -20; add to winner = fine.
        ev = Eval(new List<LotIn> { L(0, 10, 100, 1, 1, -50), L(3, 10, 94, 1, 1, -10) });
        Check(ev.Any(e => e.Rule == "add_to_loser" && e.Points == -20), "adding to a loser (6 pts worse) -20");
        ev = Eval(new List<LotIn> { L(0, 10, 100, 1, 1, -50), L(3, 10, 98, 1, 1, -10) });
        Check(!ev.Any(e => e.Rule == "add_to_loser"), "ladder fill 2 pts worse is fine (< 5 pts)");
        ev = Eval(new List<LotIn> { L(0, 10, 100, 1, 1, 90), L(3, 10, 103, 1, 1, 60) });
        Check(!ev.Any(e => e.Rule == "add_to_loser"), "adding to a winner is fine");

        // Past the loss limit: closed -1000 then another entry = -20.
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, -1000), L(30, 35, 100, 1, 1, 50) });
        Check(ev.Any(e => e.Rule == "past_loss_limit"), "entry after hitting the loss limit -20");

        // Cooldown re-entry (2 min after a loss) -10, sizing up after loss -10; 6 min later is fine.
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, -100), L(7, 9, 100, 2, 1, 10) });
        Check(ev.Count(e => e.Points == -10) == 2, "cooldown re-entry and size-up each -10");
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, -100), L(11, 12, 100, 1, 1, 10) });
        Check(ev.Count == 0, "re-entry after the cooldown is fine");

        // Scale-outs: only a position that went flat starts the cooldown, judged on the whole trade's P&L.
        var cs = new DisciplineSettings { DailyLossLimit = 1000 };
        List<PosOut> Live(List<LotIn> lots, int dir, DateTime? since) => Positions.MarkOpen(Positions.Build(lots), dir, since);
        List<DiscEvent> EvalP(List<PosOut> pos) => DisciplineRules.Evaluate(pos, cs, new List<DateTime>(), Ny, false, false, pos.Sum(x => x.Pnl), null);
        //   2 long @0, scale out 1 at a loss @5, still long 1: no cooldown, not a finished loss.
        var lp = Live(new List<LotIn> { L(0, 5, 100, 1, 1, -50) }, 1, D);
        Check(lp.Count == 1 && lp[0].Open && DisciplineRules.CooldownUntil(lp, 5) == null, "scale-out at a loss while still open: no cooldown");
        //   ... then the rest exits @10 for +120: whole trade +70, no cooldown.
        var fp = Positions.Build(new List<LotIn> { L(0, 5, 100, 1, 1, -50), L(0, 10, 100, 1, 1, 120) });
        Check(fp.Count == 1 && fp[0].Pnl == 70 && DisciplineRules.CooldownUntil(fp, 5) == null, "scale-out then full exit, trade green: no cooldown");
        //   ... or the rest exits @10 for -30: whole trade -80, cooldown from the final exit.
        fp = Positions.Build(new List<LotIn> { L(0, 5, 100, 1, 1, -50), L(0, 10, 100, 1, 1, -30) });
        Check(fp.Count == 1 && DisciplineRules.CooldownUntil(fp, 5) == D.AddMinutes(15), "scale-out then full exit on a loss: cooldown from the flat exit");
        //   Scale out @5 (loss), add 1 @7, that add closes @8 while the first contract is still open.
        lp = Live(new List<LotIn> { L(0, 5, 100, 1, 1, -50), L(7, 8, 99, 1, 1, -25) }, 1, D);
        ev = EvalP(lp);
        Check(lp.Count == 1 && lp[0].Open && !ev.Any(e => e.Rule == "cooldown_reentry") && DisciplineRules.CooldownUntil(lp, 5) == null,
            "scale-out then add while still open: not a re-entry, no cooldown");
        //   Old behaviour (no live info) split it into two trades with a re-entry hit: that's what MarkOpen fixes.
        Check(Positions.Build(new List<LotIn> { L(0, 5, 100, 1, 1, -50), L(7, 8, 99, 1, 1, -25) }).Count == 2, "(without the live position the pieces look like 2 trades)");
        //   ... then the original contract exits @12: one trade, no re-entry penalty.
        fp = Positions.Build(new List<LotIn> { L(0, 5, 100, 1, 1, -50), L(0, 12, 100, 1, 1, 40), L(7, 8, 99, 1, 1, -25) });
        ev = EvalP(fp);
        Check(fp.Count == 1 && !ev.Any(e => e.Rule == "cooldown_reentry"), "scale-out, add, full exit = one trade, no re-entry penalty");
        //   A real loss that went flat @5, then a new long @7 that scaled out @8: the first loss keeps its cooldown.
        lp = Live(new List<LotIn> { L(0, 5, 100, 1, 1, -100), L(7, 8, 100, 1, 1, 20) }, 1, D.AddMinutes(7));
        ev = EvalP(lp);
        Check(lp.Count == 2 && !lp[0].Open && lp[1].Open && DisciplineRules.CooldownUntil(lp, 5) == D.AddMinutes(10)
            && ev.Any(e => e.Rule == "cooldown_reentry"), "flat loss then new entry: cooldown and re-entry still count");
        //   Loaded mid-trade (open time unknown): last same-direction piece is the open trade; a flip isn't.
        lp = Live(new List<LotIn> { L(0, 5, 100, 1, 1, -100), L(7, 8, 100, 1, 1, -20) }, 1, null);
        Check(lp.Count == 2 && lp[1].Open && DisciplineRules.CooldownUntil(lp, 5) == D.AddMinutes(10), "unknown open time: only the last piece is open");
        lp = Live(new List<LotIn> { L(0, 5, 100, 1, 1, -100) }, -1, null);
        Check(lp.Count == 1 && !lp[0].Open, "live short after a closed long: the long stays finished");

        // News: entry 1 min before = -10; in a trade before news = fine.
        var news = new List<DateTime> { D.AddMinutes(60) };
        ev = Eval(new List<LotIn> { L(59, 70, 100, 1, 1, 10) }, news: news);
        Check(ev.Any(e => e.Rule == "news_entry"), "new entry in news window -10");
        ev = Eval(new List<LotIn> { L(50, 70, 100, 1, 1, 10) }, news: news);
        Check(!ev.Any(e => e.Rule == "news_entry"), "already in a trade through news is fine");

        // Over trade count: trades 4 and 5 each -5.
        var many = Enumerable.Range(0, 5).Select(i => L(i * 10, i * 10 + 2, 100, 1, 1, 10)).ToList();
        ev = Eval(many);
        Check(ev.Count(e => e.Rule == "over_trade_count") == 2 && DisciplineRules.Score(ev, 5) == 96, "each trade over 3/day -5 (2 of 5 trades at 90 -> 96)");

        // 10-trade plan with the unused-trade bonus (+2 each, max +10) and the prep bonus (2026-12-10).
        var plan = new DisciplineSettings { MaxTradesPerDay = 10, UnusedTradePts = 2, UnusedTradeCap = 10 };
        ev = Eval(many, plan);
        Check(!ev.Any(e => e.Rule == "over_trade_count") && ev.Single(e => e.Rule == "unused_trades").Points == 10, "5 of 10 trades: no over-count, +10 unused (capped)");
        var nine = Enumerable.Range(0, 9).Select(i => L(i * 10, i * 10 + 2, 100, 1, 1, 10)).ToList();
        ev = Eval(nine, plan);
        Check(ev.Single(e => e.Rule == "unused_trades").Points == 2, "9 of 10 trades: +2");
        ev = Eval(new List<LotIn>(), plan);
        Check(!ev.Any(e => e.Rule == "unused_trades"), "no trades: no unused bonus");
        ev = Eval(many, new DisciplineSettings { MaxTradesPerDay = 10, PrepDone = true });
        Check(ev.Single(e => e.Rule == "prep_done").Points == 10, "prep done +10");
        var noStop = new List<DiscEvent> { new DiscEvent { Rule = "no_stop", Points = -20, Trade = 1 }, new DiscEvent { Rule = "unused_trades", Points = 10, Trade = 0 } };
        Check(DisciplineRules.Score(noStop, 2) == 90, "no stop on 1 of 2 trades (80) + 10 unused = 90");
        var pj = System.Text.Encoding.UTF8.GetBytes("{\"state\":{\"settings\":{\"playbook\":{}},\"diary\":{\"2026-12-09\":{\"pre\":{\"routine\":{\"system\":true,\"mental\":true,\"levels\":true,\"observe\":true}}},\"2026-12-10\":{\"pre\":{\"routine\":{\"system\":true}}}}}}");
        var pd = DisciplineRules.ReadPrepDays(pj);
        Check(pd.Count == 1 && pd.Contains("2026-12-09"), "prep day only when every checklist item is ticked");

        // Per-trade scoring: one awful trade doesn't zero the day; 21 bad trades don't all read 0.
        var pe = new List<DiscEvent> {
            new DiscEvent { Rule = "no_stop", Points = -20, Trade = 1 }, new DiscEvent { Rule = "stop_moved_away", Points = -20, Trade = 1 },
            new DiscEvent { Rule = "add_to_loser", Points = -20, Trade = 1 }, new DiscEvent { Rule = "cooldown_reentry", Points = -10, Trade = 2 } };
        var sc = DisciplineRules.ScoreDay(pe, 4);
        Check(sc.TradeScores[0] == 0 && sc.TradeScores[1] == 80 && sc.Clean == 2 && sc.Score == 70, "per-trade: [0,80,100,100] -> 70, 2 clean");
        pe.Add(new DiscEvent { Rule = "stopped_at_target", Points = 10, Trade = 0 });
        Check(DisciplineRules.Score(pe, 4) == 80, "bonus adds to the day average");
        Check(DisciplineRules.Score(new List<DiscEvent> { new DiscEvent { Rule = "no_stop", Points = -20, Trade = 2 } }, 1) == 80, "live event on a trade not closed yet counts that trade");
        Check(DisciplineRules.Score(new List<DiscEvent>(), 0) == 100, "no trades = 100");

        // Planned hours 09:30-11:30: 12:00 entry -5.
        var s = new DisciplineSettings { DailyLossLimit = 1000, PlannedStart = new TimeSpan(9, 30, 0), PlannedEnd = new TimeSpan(11, 30, 0) };
        ev = Eval(new List<LotIn> { L(150, 155, 100, 1, 1, 10) }, s);
        Check(ev.Any(e => e.Rule == "outside_hours" && e.Points == -5), "outside planned hours -5");

        // Bonuses: stopped at daily target +10; trading on after target = no bonus. Red day bonus scaled.
        s = new DisciplineSettings { DailyLossLimit = 1000, DailyTarget = 500 };
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, 600) }, s);
        Check(ev.Any(e => e.Rule == "stopped_at_target" && e.Points == 10), "stopped at daily target +10");
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, 600), L(20, 25, 100, 1, 1, -50) }, s);
        Check(!ev.Any(e => e.Rule == "stopped_at_target"), "kept trading after target: no bonus");
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, -300) }, dayOver: true);
        Check(ev.Any(e => e.Rule == "red_day_stopped" && e.Points == 7), "red day -300 of 1000 limit: +7");
        ev = Eval(new List<LotIn> { L(0, 5, 100, 1, 1, -300) }, dayOver: false);
        Check(!ev.Any(e => e.Rule == "red_day_stopped"), "red-day bonus waits for day end");

        // Profit lock: not armed below start; floor ratchets only up on winning closes.
        Check(ProfitLock.Floor(new decimal[] { 200, 100 }, 500, 50) == null, "lock not armed below start");
        Check(ProfitLock.Floor(new decimal[] { 400, 200 }, 500, 50) == 300, "armed at 600 closed: floor 300");
        Check(ProfitLock.Floor(new decimal[] { 400, 200, -150 }, 500, 50) == 300, "losing close doesn't lower the floor");
        Check(ProfitLock.Floor(new decimal[] { 400, 200, -150, 450 }, 500, 50) == 450, "new high close ratchets floor to 450");

        // Trail: long, offset 10 from best; only tighter, by a step; never within MinGap.
        var set = new TrailSettings { Offset = 10, Step = 1, MinGap = 1 };
        var x = new TrailInputs { Dir = 1, Entry = 100, Price = 120, Best = 120, CurrentStop = 105 };
        Check(TrailCalc.Next(set, x, out _) == 110, "long: stop to best - offset");
        x.CurrentStop = 109.5m;
        Check(TrailCalc.Next(set, x, out _) == null, "move smaller than step: no change");
        x.CurrentStop = 112;
        Check(TrailCalc.Next(set, x, out _) == null, "never loosens");
        var sx = new TrailInputs { Dir = -1, Entry = 100, Price = 80, Best = 80, CurrentStop = 95 };
        Check(TrailCalc.Next(set, sx, out _) == 90, "short: stop to best + offset");

        // Advanced: 90% to TP -> tight offset; swing after trigger; big trade; delta flip; MinGap cap.
        set = new TrailSettings { Offset = 10, Step = 0.25m, TightenNearTp = true, TpPct = 90, TightOffset = 4, SwingAfterTrigger = true, SwingPast = 0.5m, MinGap = 1 };
        x = new TrailInputs { Dir = 1, Entry = 100, Price = 118, Best = 118, Tp = 120, CurrentStop = 100, SwingLevel = 116 };
        Check(TrailCalc.Next(set, x, out var why) == 115.5m && why == "swing", $"after trigger: swing 116 - 0.5 beats tight offset 114 ({why})");
        set = new TrailSettings { Offset = 10, Step = 0.25m, DeltaFlip = true, DeltaFlipMin = 300, TightOffset = 4 };
        x = new TrailInputs { Dir = 1, Entry = 100, Price = 110, Best = 110, CurrentStop = 95, LastBarDelta = -400 };
        Check(TrailCalc.Next(set, x, out _) == 106, "delta flip against long -> tight offset");
        set = new TrailSettings { Offset = 10, Step = 0.25m, BigTrade = true, BigTradeOffset = 2, MinGap = 1 };
        x = new TrailInputs { Dir = 1, Entry = 100, Price = 110, Best = 110, CurrentStop = 95, BigTradePrice = 109.5m };
        Check(TrailCalc.Next(set, x, out _) == 107.5m, "behind big trade");
        x.BigTradePrice = 110.5m;   // would put stop at 108.5, fine; then a crazy level above price is capped by MinGap
        set.DefendLevels = true; x.DefendLevel = 111;
        Check(TrailCalc.Next(set, x, out _) == 109, "capped at MinGap from price");

        // Roll calendar.
        Check(RollCalendar.Expiry(2026, 12) == new DateTime(2026, 12, 18) && RollCalendar.RollDate(2026, 12) == new DateTime(2026, 12, 10), "Dec 2026: expiry Fri 18, roll Thu 10");
        Check(RollCalendar.Expiry(2027, 3) == new DateTime(2027, 3, 19) && RollCalendar.RollDate(2027, 3) == new DateTime(2027, 3, 11), "Mar 2027: expiry Fri 19, roll Thu 11");
        Check(RollCalendar.Front(new DateTime(2026, 12, 18)) == (2026, 12) && RollCalendar.Front(new DateTime(2026, 12, 19)) == (2027, 3), "front contract flips after expiry");
        Check(RollCalendar.Front(new DateTime(2026, 10, 1)) == (2026, 12) && RollCalendar.Next(2026, 12) == (2027, 3), "front in Oct = Dec; next after Dec = Mar");
        Check(RollCalendar.Code("NQ", 2027, 3) == "NQH27" && RollCalendar.Code("NQ", 2026, 12, 1) == "NQZ6", "contract codes");
        Check(RollCalendar.TryParse("NQZ6", 2026, out var rr, out var ry, out var rm, out var rd) && rr == "NQ" && ry == 2026 && rm == 12 && rd == 1, "parse NQZ6");
        Check(RollCalendar.TryParse("MNQH27", 2026, out rr, out ry, out rm, out _) && rr == "MNQ" && ry == 2027 && rm == 3, "parse MNQH27");
        Check(!RollCalendar.TryParse("NQ", 2026, out _, out _, out _, out _), "continuous NQ isn't a contract");

        Console.WriteLine(_fail == 0 ? "ALL PASSED" : $"{_fail} FAILED");
        return _fail == 0 ? 0 : 1;
    }
}
