// 2026-12-12 drive-call additions:
//  - Auto-flatten at the daily loss limit / daily profit target (ATAS's risk manager only alerts).
//  - Fixed-dollar risk line: draggable stop line, contracts sized from entry-to-line distance (micros, $2/pt).
//  - Percentage-close button ("25% (2)"): market order closing a share of the position, rounds up, min 1.
//  - Chip order as a list of slot drop-downs (Slot 1..11) instead of the text box.
//  - Hover swaps (clock -> NY, DLL/DPT -> balance, W/L -> win %) only while Option is held.
//  - Tidy account side: Lock only when armed, Discipline score moved into the W/L hover box.
//  - Day stats in the W/L hover box: win %, streak, average trade, longs vs shorts.
//  - Cooldown tint: red wash over the chart that fades out as the loss cooldown runs down.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Linq;
using ATAS.DataFeedsCore;
using ATAS.Indicators;
using OFT.Attributes;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        #region Settings

        // --- Auto-flatten ---
        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Auto-flatten at DLL / DPT", GroupName = "Daily loss & target", Order = 20, Description = "When today's P&L reaches the daily loss limit or the daily profit target, the HUD closes the position and cancels every working order on this account. ATAS's own risk manager only alerts.")]
        public bool AutoFlattenAtLimits { get; set; } = true;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "After that, flatten any new trade today", GroupName = "Daily loss & target", Order = 21)]
        public bool AutoFlattenKeepFlat { get; set; } = true;

        // --- Fixed $ risk line ---
        private const string RL = "Fixed $ risk line";
        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Show risk line", GroupName = RL, Order = 10, Description = "Drag the line to your stop. Contracts = $ risk / (distance x $ per point). Shift+click the line to put it back at the default distance.")]
        public bool RiskLineEnabled { get; set; } = true;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "$ risk per trade", GroupName = RL, Order = 20)][Range(1, 100000)]
        public decimal RiskDollars { get; set; } = 200;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "$ per point per contract", GroupName = RL, Order = 30, Description = "MNQ = 2, NQ = 20, MES = 5, ES = 50.")][Range(0.01, 10000)]
        public decimal RiskPointValue { get; set; } = 2;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Contract name", GroupName = RL, Order = 35)]
        public string RiskContractName { get; set; } = "MNQ";

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Close enough ($ either side)", GroupName = RL, Order = 40, Description = "The label turns amber when the sized risk is further than this from your $ risk.")][Range(0, 10000)]
        public decimal RiskToleranceDollars { get; set; } = 50;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Default distance (points)", GroupName = RL, Order = 50, Description = "Where the line starts (below price) and where Shift+click puts it back.")][Range(0.25, 1000)]
        public decimal RiskDefaultPoints { get; set; } = 10;

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Risk line colour", GroupName = RL, Order = 10)]
        public Color RiskLineColor { get; set; } = Color.FromArgb(255, 250, 128, 114);

        // --- % close button ---
        [Tab(TabName = "Data", TabOrder = 0)]
        [Display(Name = "% close button", GroupName = "Buttons", Order = 20, Description = "Market order closing this % of the open position. Rounds up, so every press closes at least one contract.")]
        public bool ShowScaleOutButton { get; set; } = true;

        [Tab(TabName = "Data", TabOrder = 0)]
        [Display(Name = "% to close per press", GroupName = "Buttons", Order = 21)][Range(1, 100)]
        public int ScaleOutPct { get; set; } = 25;

        // --- Chip order as a list ---
        public enum ChipSlot
        {
            [Display(Name = "(none)")] None, Account, Balance, Lock, [Display(Name = "DLL / DPT")] DllDpt, [Display(Name = "W / L")] WinLoss,
            Cooldown, Discipline, ADR, Clock, Sessions, Ticker
        }
        private const string CO = "Chip order (left to right)";
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "1", GroupName = CO, Order = 1)] public ChipSlot Slot1 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "2", GroupName = CO, Order = 2)] public ChipSlot Slot2 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "3", GroupName = CO, Order = 3)] public ChipSlot Slot3 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "4", GroupName = CO, Order = 4)] public ChipSlot Slot4 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "5", GroupName = CO, Order = 5)] public ChipSlot Slot5 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "6", GroupName = CO, Order = 6)] public ChipSlot Slot6 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "7", GroupName = CO, Order = 7)] public ChipSlot Slot7 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "8", GroupName = CO, Order = 8)] public ChipSlot Slot8 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "9", GroupName = CO, Order = 9)] public ChipSlot Slot9 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "10", GroupName = CO, Order = 10)] public ChipSlot Slot10 { get; set; }
        [Tab(TabName = "Data", TabOrder = 0)][Display(Name = "11", GroupName = CO, Order = 11)] public ChipSlot Slot11 { get; set; }

        // --- Hover / tidy ---
        [Tab(TabName = "Data", TabOrder = 0)]
        [Display(Name = "Hold Option for hover swaps", GroupName = "Bar chips", Order = 3, Description = "Clock -> NY time, DLL/DPT -> balance, W/L -> win % only swap while Option is held, so gliding past doesn't set them off.")]
        public bool HoverSwapNeedsOption { get; set; } = true;

        [Tab(TabName = "Data", TabOrder = 0)]
        [Display(Name = "Tidy account side", GroupName = "Bar chips", Order = 4, Description = "Lock chip only once the lock is armed; discipline score and day stats move into the W/L hover box.")]
        public bool CompactAccount { get; set; } = true;

        // --- Cooldown tint ---
        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Tint chart during cooldown", GroupName = "Cooldown tint", Order = 10, Description = "Low-opacity red wash over the chart that fades out as the loss cooldown runs down.")]
        public bool CooldownTint { get; set; } = true;

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Opacity at start (%)", GroupName = "Cooldown tint", Order = 20)][Range(1, 100)]
        public int CooldownTintOpacity { get; set; } = 15;

        [Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Tint colour", GroupName = "Cooldown tint", Order = 30)]
        public Color CooldownTintColor { get; set; } = Color.FromArgb(255, 200, 20, 20);

        #endregion

        #region Chip slots

        private static string SlotKey(ChipSlot c) => c switch
        {
            ChipSlot.Account => "Account", ChipSlot.Balance => "Balance", ChipSlot.Lock => "Lock", ChipSlot.DllDpt => "DLL/DPT",
            ChipSlot.WinLoss => "W/L", ChipSlot.Cooldown => "Cooldown", ChipSlot.Discipline => "Discipline", ChipSlot.ADR => "ADR",
            ChipSlot.Clock => "Clock", ChipSlot.Sessions => "Sessions", ChipSlot.Ticker => "Ticker", _ => null
        };
        private static ChipSlot KeySlot(string k) => k switch
        {
            "Account" => ChipSlot.Account, "Balance" => ChipSlot.Balance, "Lock" => ChipSlot.Lock, "DLL/DPT" => ChipSlot.DllDpt,
            "W/L" => ChipSlot.WinLoss, "Cooldown" => ChipSlot.Cooldown, "Discipline" => ChipSlot.Discipline, "ADR" => ChipSlot.ADR,
            "Clock" => ChipSlot.Clock, "Sessions" => ChipSlot.Sessions, "Ticker" => ChipSlot.Ticker, _ => ChipSlot.None
        };

        // Slots win; if every slot is empty (old template) they are filled once from the old text setting.
        private List<string> OrderedChips()
        {
            var slots = new[] { Slot1, Slot2, Slot3, Slot4, Slot5, Slot6, Slot7, Slot8, Slot9, Slot10, Slot11 };
            if (slots.All(c => c == ChipSlot.None))
            {
                var keys = ChipKeys(ChipOrder == OldDefaultChipOrder ? DefaultChipOrder : ChipOrder);
                var v = keys.Select(KeySlot).Concat(Enumerable.Repeat(ChipSlot.None, 11)).Take(11).ToArray();
                Slot1 = v[0]; Slot2 = v[1]; Slot3 = v[2]; Slot4 = v[3]; Slot5 = v[4]; Slot6 = v[5];
                Slot7 = v[6]; Slot8 = v[7]; Slot9 = v[8]; Slot10 = v[9]; Slot11 = v[10];
                return keys;
            }
            var list = new List<string>();
            foreach (var c in slots) { var k = SlotKey(c); if (k != null && !list.Contains(k)) list.Add(k); }
            foreach (var n in ChipNames) if (!list.Contains(n)) list.Add(n);
            return list;
        }

        #endregion

        #region Hover gating

        private bool SwapHover(Rectangle prev) => prev.Contains(_mouse) && (!HoverSwapNeedsOption || OptionHeld());

        #endregion

        #region Auto-flatten

        private string _afDay;
        private bool _afHit;
        private int _afSeen;          // consecutive ticks the limit has been reached (guards against a one-frame bad P&L)
        private DateTime _afLast;
        private string _afWhy;

        private void AutoFlattenTick(DateTime now)
        {
            Snap s;
            lock (_sync) s = _snap;
            if (!AutoFlattenAtLimits || !s.HasAccount) return;
            var key = s.Account + "|" + TradingDay(now).ToString("yyyy-MM-dd");
            if (key != _afDay) { _afDay = key; _afHit = false; _afSeen = 0; _afWhy = null; }

            var lossHit = s.DailyLoss.HasValue && s.DailyLoss.Value > 0 && s.DayPnl <= -s.DailyLoss.Value;
            var tgtHit = s.DayTarget.HasValue && s.DayTarget.Value > 0 && s.DayPnl >= s.DayTarget.Value;
            var tm = TradingManager;
            var vol = tm?.Position?.Volume ?? 0;

            if (!_afHit)
            {
                _afSeen = lossHit || tgtHit ? _afSeen + 1 : 0;
                if (_afSeen < 2) return;   // must hold for two timer ticks (~1 s)
                _afHit = true;
                _afWhy = lossHit ? $"daily loss limit {Money(-s.DailyLoss.Value)}" : $"daily profit target {Money(s.DayTarget.Value, true)}";
                _afLast = now;
                FlattenAll();
                AddLive(new DiscEvent { Utc = now, Rule = lossHit ? "auto_flat_dll" : "auto_flat_dpt", Level = "Info", Points = 0, Trade = 0, Note = $"{_afWhy} reached at {Money(s.DayPnl, true)}: HUD flattened and cancelled orders" });
                FeedPush(Item(now, $"Auto-flatten: {_afWhy} reached at {Money(s.DayPnl, true)}. Position closed, working orders cancelled.",
                    ("AUTO-FLAT ", lossHit ? BadColor : ProfitColor), (lossHit ? "DLL hit" : "DPT hit", TextColor)));
                return;
            }
            if (AutoFlattenKeepFlat && (now - _afLast).TotalSeconds >= 3)
            {
                var live = tm?.Orders?.Any(o => IsLive(o) && o.AccountID == tm.Portfolio?.AccountID) ?? false;
                if (vol != 0 || live) { _afLast = now; FlattenAll(); }
            }
        }

        // Every working order on the account (all instruments), then the position on this chart's instrument.
        private void FlattenAll()
        {
            var tm = TradingManager;
            if (tm == null) return;
            try
            {
                EndTrailAndCancel("Trail ended: auto-flatten");
                var acct = tm.Portfolio?.AccountID;
                foreach (var o in tm.Orders?.Where(o => IsLive(o) && o.AccountID == acct).ToList() ?? new List<Order>())
                    _ = tm.CancelOrderAsync(o, false, true);
                if (tm.Position != null && tm.Position.Volume != 0)
                    _ = tm.ClosePositionAsync(tm.Position, false, true);
            }
            catch { }
        }

        private string AutoFlatTag() => _afHit ? (_afWhy != null && _afWhy.StartsWith("daily loss") ? "DLL HIT - flat" : "DPT HIT - flat") : null;

        #endregion

        #region % close

        private static int ScaleQty(decimal vol, int pct)
        {
            var v = Math.Abs(vol);
            if (v <= 0) return 0;
            var n = (int)Math.Ceiling(v * Math.Max(1, Math.Min(100, pct)) / 100m);
            return (int)Math.Max(1, Math.Min(v, n));
        }

        private string ScaleButtonLabel()
        {
            var vol = TradingManager?.Position?.Volume ?? 0;
            return vol == 0 ? $"{ScaleOutPct}%" : $"{ScaleOutPct}% ({ScaleQty(vol, ScaleOutPct)})";
        }

        private DateTime _scaleFixUntil;

        private void ScaleOut()
        {
            var tm = TradingManager;
            var pos = tm?.Position;
            if (pos == null || pos.Volume == 0 || tm.Portfolio == null || tm.Security == null) return;
            var n = ScaleQty(pos.Volume, ScaleOutPct);
            var o = new Order
            {
                Portfolio = tm.Portfolio, Security = tm.Security,
                Direction = pos.Volume > 0 ? OrderDirections.Sell : OrderDirections.Buy,
                Type = OrderTypes.Market, QuantityToFill = n, Comment = "NQN SCALE"
            };
            _ = tm.OpenOrderAsync(o, false, false, true);
            _scaleFixUntil = DateTime.UtcNow.AddSeconds(5);
        }

        // After a scale-out, a stop / target bigger than the remaining position would reverse it if filled:
        // shrink any such exit order to the remaining size (checked for 5 s while the market order fills).
        private void ScaleFixTick(DateTime now)
        {
            if (now > _scaleFixUntil) return;
            var tm = TradingManager;
            var vol = tm?.Position?.Volume ?? 0;
            if (tm == null || vol == 0) return;
            var exit = vol > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            var rem = Math.Abs(vol);
            foreach (var o in tm.Orders?.Where(o => IsLive(o) && Mine(o) && o.Direction == exit && o.Type != OrderTypes.Market && o.Unfilled > rem).ToList() ?? new List<Order>())
            {
                try
                {
                    var c = o.Clone();
                    c.QuantityToFill = rem;
                    _ = tm.ModifyOrderAsync(o, c, false, true);
                }
                catch { }
            }
        }

        #endregion

        #region Fixed $ risk line

        private decimal? _riskStop;
        private bool _riskDrag;
        private int _riskLineY = int.MinValue;

        private decimal RiskEntry()
        {
            var pos = TradingManager?.Position;
            if (pos != null && pos.Volume != 0 && pos.AveragePrice > 0) return pos.AveragePrice;
            return CurrentBar > 0 ? GetCandle(CurrentBar - 1).Close : 0;
        }

        private (int qty, decimal dist, decimal risk) RiskSize(decimal entry, decimal stop)
        {
            var dist = Math.Abs(entry - stop);
            if (dist <= 0 || RiskPointValue <= 0) return (0, dist, 0);
            var q = (int)Math.Max(1, Math.Round(RiskDollars / (dist * RiskPointValue), MidpointRounding.AwayFromZero));
            return (q, dist, q * dist * RiskPointValue);
        }

        private void DrawRiskLine(RenderContext ctx, RenderFont font)
        {
            _riskLineY = int.MinValue;
            var pcc = ChartInfo?.PriceChartContainer;
            if (!RiskLineEnabled || pcc == null || CurrentBar <= 0) return;
            var tick = InstrumentInfo?.TickSize ?? 0.25m;
            var entry = RiskEntry();
            if (entry <= 0) return;
            _riskStop ??= Math.Round((entry - RiskDefaultPoints) / tick) * tick;
            var stop = _riskStop.Value;
            var y = pcc.GetYByPrice(stop, false);
            var reg = pcc.Region;
            if (y < reg.Top || y > reg.Bottom) return;
            _riskLineY = y;

            var (q, dist, risk) = RiskSize(entry, stop);
            var off = Math.Abs(risk - RiskDollars) > RiskToleranceDollars;
            var col = RiskLineColor;
            ctx.DrawLine(new RenderPen(Color.FromArgb(_riskDrag ? 255 : 200, col), _riskDrag ? 2 : 1), reg.Left, y, reg.Right, y);

            var pos = TradingManager?.Position;
            var inPos = pos != null && pos.Volume != 0;
            var side = stop < entry ? "long" : "short";
            string label;
            if (inPos)
            {
                var actual = Math.Abs(pos.Volume) * dist * RiskPointValue;
                label = $"STOP {stop:0.00}  {dist:0.##} pts   size {q} {RiskContractName} for {Money(RiskDollars)}   (open {Math.Abs(pos.Volume):0}: {Money(actual)} at risk)";
            }
            else label = $"STOP {stop:0.00}  {dist:0.##} pts   {q} {RiskContractName} {side} = {Money(risk)}";
            var sz = ctx.MeasureString(label, font);
            var lr = new Rectangle(reg.Right - sz.Width - 70, y - sz.Height - 3, sz.Width + 8, sz.Height + 2);
            ctx.FillRectangle(Color.FromArgb(230, 18, 19, 24), lr);
            ctx.FillRectangle(col, new Rectangle(lr.X, lr.Y, 2, lr.Height));
            ctx.DrawString(label, font, off ? WarnColor : TextColor, lr.X + 5, lr.Y + 1);
        }

        private bool RiskLineMouseDown(RenderControlMouseEventArgs e)
        {
            if (_riskLineY == int.MinValue || Math.Abs(e.Y - _riskLineY) > 5 || _bar.Contains(new Point(e.X, e.Y))) return false;
            if (e.Shift)
            {
                _riskStop = null;   // back to the default distance
                try { RedrawChart(); } catch { }
                return true;
            }
            _riskDrag = true;
            return true;
        }

        private bool RiskLineMouseMove(RenderControlMouseEventArgs e)
        {
            if (!_riskDrag) return false;
            try
            {
                var tick = InstrumentInfo?.TickSize ?? 0.25m;
                var p = ChartInfo.PriceChartContainer.GetPriceByY(e.Y);
                _riskStop = Math.Round(p / tick) * tick;
                RedrawChart();
            }
            catch { }
            return true;
        }

        public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
        {
            if (!_riskDrag) return base.ProcessMouseUp(e);
            _riskDrag = false;
            try { RedrawChart(); } catch { }
            return true;
        }

        #endregion

        #region Day stats (W/L hover)

        private string[] DayStatLines(Snap s)
        {
            var done = s.Today.Where(t => !t.Open).ToList();
            var n = done.Count;
            var lines = new List<string>();
            if (n == 0) lines.Add("No closed trades today");
            else
            {
                var wins = done.Count(t => t.Pnl > 0);
                lines.Add($"Win rate {wins * 100 / n}%  ({wins} for {n})");
                var streak = s.Streak > 0 ? $"{s.Streak} wins" : s.Streak < 0 ? $"{-s.Streak} losses" : "none";
                int best = 0, run = 0;
                foreach (var t in done.OrderBy(t => t.Exit)) { run = t.Pnl > 0 ? run + 1 : 0; best = Math.Max(best, run); }
                lines.Add($"Streak {streak}   best win streak {best}");
                lines.Add($"Average trade {Money(done.Average(t => t.Pnl), true)}   total {Money(done.Sum(t => t.Pnl), true)}");
                string Side(string name, List<PosOut> l) => l.Count == 0 ? $"{name} none" : $"{name} {l.Count(t => t.Pnl > 0)} for {l.Count}  {Money(l.Sum(t => t.Pnl), true)}";
                lines.Add(Side("Longs", done.Where(t => t.Dir > 0).ToList()) + "    " + Side("Shorts", done.Where(t => t.Dir < 0).ToList()));
            }
            if (CompactAccount && ShowDiscipline) lines.Add($"Discipline {s.Discipline}" + (s.DiscTrades > 0 ? $"  ({s.DiscClean} of {s.DiscTrades} trades clean)" : ""));
            if (CompactAccount && ProfitLockEnabled) lines.Add(ProfitLockTag(s).tag);
            if (_afHit) lines.Add($"Auto-flattened today: {_afWhy}");
            return lines.ToArray();
        }

        #endregion

        #region Cooldown tint

        private void DrawCooldownTint(RenderContext ctx, Snap s, DateTime now)
        {
            if (!CooldownTint || !s.CooldownUntil.HasValue || s.CooldownUntil.Value <= now || CooldownMinutes <= 0) return;
            var reg = ChartInfo?.PriceChartContainer?.Region ?? ChartInfo.Region;
            var frac = Math.Max(0, Math.Min(1, (s.CooldownUntil.Value - now).TotalSeconds / (CooldownMinutes * 60.0)));
            var a = (int)Math.Round(255 * CooldownTintOpacity / 100.0 * frac);
            if (a <= 0) return;
            ctx.FillRectangle(Color.FromArgb(a, CooldownTintColor), reg);
        }

        #endregion
    }
}
