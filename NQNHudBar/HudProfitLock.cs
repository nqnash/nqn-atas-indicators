// Trailing daily profit lock + redesigned risk/progress bar (2026-12-03).
//
// Profit lock: based on CLOSED trade P&L (not the open high). Once the best closed day P&L reaches
// "Start after", the floor = best x "Lock %". The best only rises on a winning close, so the floor
// ratchets up and never down. When day P&L (closed + open) falls to the floor: flatten, cancel orders,
// call the day (counts toward the discipline bonus). Optional: keep flattening any new trade that day.
// The ATAS risk manager stays the hard daily loss limit.
//
// Risk bar: zero in the middle. Left = loss side: daily loss limit tick, full max drawdown room at the
// far end. Right = daily profit target. Fill fades grey -> salmon toward the loss limit and grey -> sky
// blue toward the target, with rounded ends and a light sheen. Labels: $ left to the loss limit, $ left
// to the target, and live P&L at the tip.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Linq;
using OFT.Attributes;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        #region Settings - Profit lock / risk bar

        private const string PL = "Profit lock";

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Trailing daily profit lock", GroupName = PL, Order = 10, Description = "Off by default. When on and day P&L falls back to the lock floor, the HUD flattens this instrument, cancels its orders and calls the day.")]
        public bool ProfitLockEnabled { get; set; } = false;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Start after closed profit ($)", GroupName = PL, Order = 20)]
        [Range(0, 100000)] public decimal ProfitLockStart { get; set; } = 500;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "Lock % of best closed profit", GroupName = PL, Order = 30)]
        [Range(1, 100)] public decimal ProfitLockPct { get; set; } = 50;

        [Tab(TabName = "Risk & account", TabOrder = 1)]
        [Display(Name = "After the lock hits, flatten any new trade today", GroupName = PL, Order = 40)]
        public bool ProfitLockKeepFlat { get; set; } = true;

        [Browsable(false)][Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Balanced (grey)", GroupName = "Risk bar", Order = 10)]
        public Color RiskNeutralColor { get; set; } = Color.FromArgb(255, 120, 124, 132);
        [Browsable(false)][Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Toward target (sky blue)", GroupName = "Risk bar", Order = 20)]
        public Color RiskUpColor { get; set; } = Color.FromArgb(255, 135, 206, 250);
        [Browsable(false)][Tab(TabName = "Visualization", TabOrder = 3)][Display(Name = "Toward loss limit (salmon)", GroupName = "Risk bar", Order = 30)]
        public Color RiskDownColor { get; set; } = Color.FromArgb(255, 250, 128, 114);

        #endregion

        private bool _lockCalled;
        private DateTime _lockCalledAt, _lastLockFlatten;
        private decimal? _lockFloor;

        private void ProfitLockTick(DateTime now)
        {
            Snap s;
            lock (_sync) s = _snap;
            if (!s.HasAccount) { _lockFloor = null; return; }
            EnsureDayState(s.Account, TradingDay(now));
            _lockFloor = ProfitLock.Floor(s.Today.OrderBy(t => t.Exit).Select(t => t.Pnl), ProfitLockStart, ProfitLockPct);
            if (!ProfitLockEnabled) return;

            var vol = TradingManager?.Position?.Volume ?? 0;
            if (!_lockCalled && _lockFloor.HasValue && s.DayPnl <= _lockFloor.Value)
            {
                _lockCalled = true;
                _lockCalledAt = now;
                _lastLockFlatten = now;
                RunButton("flat");
                AddLive(new DiscEvent { Utc = now, Rule = "profit_lock_hit", Level = "Info", Points = 0, Trade = 0, Note = $"profit lock hit at {Money(s.DayPnl, true)} (floor {Money(_lockFloor.Value)}): flattened, day called" });
            }
            else if (_lockCalled && ProfitLockKeepFlat && vol != 0 && (now - _lastLockFlatten).TotalSeconds >= 3)
            {
                _lastLockFlatten = now;
                RunButton("flat");
                AddLive(new DiscEvent { Utc = now, Rule = "trade_after_lock", Level = "Info", Points = 0, Trade = s.Today.Count + 1, Note = "new trade after the profit lock: flattened" });
            }
        }

        private (string tag, Color col) ProfitLockTag(Snap s)
        {
            if (_lockCalled) return ("DAY DONE (lock)", BadColor);
            if (_lockFloor.HasValue) return ($"Lock {Money(_lockFloor.Value)}", s.DayPnl - _lockFloor.Value < (decimal)ProfitLockStart * 0.2m ? WarnColor : ProfitColor);
            return ($"Lock at +{Money(ProfitLockStart)}", DimColor);
        }

        private static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // Risk chip: text on a plain chip (readable), with a thin progress bar along its bottom that fills
        // from the centre zero toward the loss side (left) or the target side (right).
        // Row: "$ to DLL" left-aligned, live P&L centred (fixed spot), "$ to tgt" right-aligned.
        private void DrawRiskBarV2(RenderContext ctx, RenderFont font, Snap s, int x, int y, int h, bool flashOn)
        {
            var w = RiskBarWidth;
            var r = new Rectangle(x, y + 3, w, Math.Max(10, h - 6));
            var pnl = s.DayPnl;
            var loss = Math.Max(0, -pnl);
            var warn = s.DailyLoss.HasValue && FlashAtPct > 0 && loss >= s.DailyLoss.Value * FlashAtPct / 100m;

            // Chip background (flashes red near the loss limit).
            if (warn && flashOn) FillRound(ctx, r, r.Height / 2, Color.FromArgb(120, BadColor), Color.FromArgb(70, BadColor));
            else DrawChip(ctx, r);

            // Scales: left end = room to the max-drawdown floor at the start of today (else the loss limit),
            // right end = daily target (else what's left of the account target).
            var startBal = s.Balance - s.DayClosed;
            decimal? leftFull = null, rightFull = null;
            if (s.Floor.HasValue && startBal - s.Floor.Value > 0) leftFull = startBal - s.Floor.Value;
            else if (s.DailyLoss.HasValue) leftFull = s.DailyLoss.Value;
            if (s.DayTarget.HasValue) rightFull = s.DayTarget.Value;
            else if (s.Target.HasValue && s.Target.Value > startBal) rightFull = s.Target.Value - startBal;

            // Thin progress track at the bottom of the chip.
            var pad = r.Height / 2;
            var th = 5;   // sits on the chip's bottom edge so the text keeps its room
            var track = new Rectangle(r.X + pad, r.Bottom - 3, w - 2 * pad, th);
            var mid = track.X + track.Width / 2;
            var half = track.Width / 2;
            FillRound(ctx, track, th / 2, Color.FromArgb(255, 34, 36, 43), Color.FromArgb(255, 26, 28, 34));
            var up = pnl >= 0;
            var full = up ? rightFull : leftFull;
            if (full.HasValue && full.Value > 0 && pnl != 0)
            {
                var len = (int)Math.Round(half * Math.Min(1.0, (double)(Math.Abs(pnl) / full.Value)));
                var colourFull = up ? (double)full.Value : (double)(s.DailyLoss ?? full.Value);
                var col = Mix(RiskNeutralColor, up ? RiskUpColor : RiskDownColor, Math.Sqrt((double)Math.Abs(pnl) / Math.Max(1, colourFull)));
                if (len > 0) FillRound(ctx, new Rectangle(up ? mid : mid - len, track.Y, len, th), th / 2, Shade(col, 0.15), col);
            }
            if (s.DailyLoss.HasValue && leftFull.HasValue && s.DailyLoss.Value < leftFull.Value)
            {
                var mx = mid - (int)(half * (double)(s.DailyLoss.Value / leftFull.Value));
                ctx.FillRectangle(WarnColor, new Rectangle(mx, track.Y - 1, 1, th + 2));
            }
            ctx.FillRectangle(Color.FromArgb(200, 230, 230, 230), new Rectangle(mid, track.Y - 1, 1, th + 2));

            // Text row above the track.
            var small = font;   // same font/size as the rest of the bar
            var boldF = font;
            string leftTxt;
            if (s.Floor.HasValue && s.Equity - s.Floor.Value <= 0) leftTxt = "MAX LOSS";
            else if (s.DailyLoss.HasValue) leftTxt = loss >= s.DailyLoss.Value ? "DLL HIT" : $"{Money(s.DailyLoss.Value - loss)} to DLL";
            else if (s.Floor.HasValue) leftTxt = $"{Money(s.Equity - s.Floor.Value)} to max";
            else leftTxt = "set limits";
            string rightTxt;
            if (rightFull.HasValue) rightTxt = pnl >= rightFull.Value ? "TARGET" : $"{Money(rightFull.Value - Math.Max(0, pnl))} to tgt";
            else rightTxt = "set target";
            var pnlTxt = Money(pnl, true);

            var textBottom = track.Y;
            var ps = ctx.MeasureString(pnlTxt, boldF);
            var ls = ctx.MeasureString(leftTxt, small);
            var rs = ctx.MeasureString(rightTxt, small);
            var tyBold = Math.Max(y + 1, textBottom - ps.Height + 1);
            var tySmall = Math.Max(y + 1, textBottom - ls.Height + 1);
            var leftCol = leftTxt == "set limits" ? WarnColor : leftTxt == "DLL HIT" || leftTxt == "MAX LOSS" ? BadColor : warn ? WarnColor : DimColor;
            var rightCol = rightTxt == "set target" ? WarnColor : rightTxt == "TARGET" ? RiskUpColor : DimColor;
            var px = mid - ps.Width / 2;
            ctx.DrawString(leftTxt, small, leftCol, r.X + pad, tySmall);
            ctx.DrawString(rightTxt, small, rightCol, r.Right - pad - rs.Width, tySmall);
            ctx.DrawString(pnlTxt, boldF, pnl > 0 ? RiskUpColor : pnl < 0 ? RiskDownColor : TextColor, px, tyBold);
        }
    }
}
