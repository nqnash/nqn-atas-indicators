// Trailing stop button (2026-12-03). Works on a position that's already open and trails while ATAS runs.
// Basic: offset + step. Advanced: tighter offset once price is X% of the way to the TP; after that trigger,
// trail to the nearest swing; tighten on a delta flip against the position; trail behind levels with strong
// defending delta; trail a set distance behind a big trade. The stop only ever moves tighter.
// It modifies the existing stop order (or places one if there is none). Settings are remembered in
// ATAS/NQN/HudTrail.json. TEST ON SIM FIRST.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ATAS.DataFeedsCore;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using AvKey = Avalonia.Input.Key;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        private static readonly string TrailPath = Path.Combine(Dir, "HudTrail.json");

        private sealed class TrailStore
        {
            public decimal Offset { get; set; } = 10; public decimal Step { get; set; } = 1;
            public bool TightenNearTp { get; set; } public decimal TpPct { get; set; } = 90; public decimal TightOffset { get; set; } = 4;
            public bool SwingAfterTrigger { get; set; } public int SwingBars { get; set; } = 3; public decimal SwingPast { get; set; } = 0.5m;
            public bool DeltaFlip { get; set; } public decimal DeltaFlipMin { get; set; } = 300;
            public bool DefendLevels { get; set; } public decimal DefendDeltaMin { get; set; } = 150; public int DefendLookbackBars { get; set; } = 10;
            public bool BigTrade { get; set; } public decimal BigTradeSize { get; set; } = 30; public decimal BigTradeOffset { get; set; } = 2;
            public decimal MinGap { get; set; } = 1;

            public TrailSettings ToSettings() => new TrailSettings
            {
                Offset = Offset, Step = Step, TightenNearTp = TightenNearTp, TpPct = TpPct, TightOffset = TightOffset,
                SwingAfterTrigger = SwingAfterTrigger, SwingBars = SwingBars, SwingPast = SwingPast,
                DeltaFlip = DeltaFlip, DeltaFlipMin = DeltaFlipMin, DefendLevels = DefendLevels, DefendDeltaMin = DefendDeltaMin,
                DefendLookbackBars = DefendLookbackBars, BigTrade = BigTrade, BigTradeSize = BigTradeSize, BigTradeOffset = BigTradeOffset, MinGap = MinGap
            };
        }

        private TrailStore _trailCfg;
        private readonly object _trailSync = new object();
        private bool TrailActive => _trail != null;
        private sealed class TrailState
        {
            public int Dir; public decimal Entry, Best; public DateTime Started; public TrailSettings Set;
            public decimal? BigTradePrice; public DateTime LastModify; public System.Threading.Tasks.Task Pending;
            public string Status = "starting";
            public readonly HashSet<Order> Touched = new HashSet<Order>();   // stop orders this trail placed or moved
        }
        private TrailState _trail;

        // After the position closes (Flatten, the stop filling, ATAS's own close), the trail's stop is cancelled,
        // and again for a few seconds to catch one that was still in flight to the broker.
        private TrailState _trailCleanup;
        private DateTime _trailCleanupUntil;
        private const string TrailComment = "NQN TRAIL";

        private void EndTrailAndCancel(string why)
        {
            var t = _trail;
            StopTrail(why);
            if (t == null) return;
            _trailCleanup = t;
            _trailCleanupUntil = DateTime.UtcNow.AddSeconds(5);
            CancelTrailOrders(t);
        }

        private void CancelTrailOrders(TrailState t)
        {
            var tm = TradingManager;
            if (tm == null || t == null) return;
            List<Order> mine;
            lock (_trailSync) mine = tm.Orders?.Where(o => IsLive(o) && Mine(o) && IsStopOrder(o) &&
                (t.Touched.Contains(o) || o.Comment == TrailComment || t.Touched.Any(x => x.ExtId != 0 && x.ExtId == o.ExtId))).ToList() ?? new List<Order>();
            foreach (var o in mine)
                try { _ = tm.CancelOrderAsync(o, false, true); } catch { }
        }

        private void TrailCleanupTick(DateTime now)
        {
            if (_trailCleanup == null) return;
            if (now > _trailCleanupUntil) { _trailCleanup = null; return; }
            var vol = TradingManager?.Position?.Volume ?? 0;
            if (vol != 0 && Math.Sign(vol) == _trailCleanup.Dir) { _trailCleanup = null; return; }   // same-side position again: leave its stops alone
            CancelTrailOrders(_trailCleanup);
        }
        private decimal _lastPrice;

        private string TrailButtonLabel() => TrailActive ? "Trail ON" : "Trail";

        private void LoadTrailCfg()
        {
            if (_trailCfg != null) return;
            try { _trailCfg = File.Exists(TrailPath) ? JsonSerializer.Deserialize<TrailStore>(File.ReadAllText(TrailPath)) : null; } catch { }
            _trailCfg ??= new TrailStore();
        }

        private void SaveTrailCfg()
        {
            try { Directory.CreateDirectory(Dir); File.WriteAllText(TrailPath, JsonSerializer.Serialize(_trailCfg, new JsonSerializerOptions { WriteIndented = true })); } catch { }
        }

        #region Live trailing

        private void TrailOnTrade(MarketDataArg trade)
        {
            _lastPrice = trade.Price;
            var t = _trail;
            if (t == null) return;
            lock (_trailSync)
            {
                if (t.Dir > 0 ? trade.Price > t.Best : trade.Price < t.Best) t.Best = trade.Price;
                if (t.Set.BigTrade && trade.Volume >= t.Set.BigTradeSize &&
                    ((t.Dir > 0 && trade.Direction == ATAS.Indicators.TradeDirection.Buy) || (t.Dir < 0 && trade.Direction == ATAS.Indicators.TradeDirection.Sell)))
                {
                    // Keep the most favourable big trade (the stop never loosens anyway).
                    if (!t.BigTradePrice.HasValue || (trade.Price - t.BigTradePrice.Value) * t.Dir > 0) t.BigTradePrice = trade.Price;
                }
            }
        }

        private void StartTrail()
        {
            var tm = TradingManager;
            var pos = tm?.Position;
            var vol = pos?.Volume ?? 0;
            if (vol == 0) { _trailMsg = "No open position on this instrument"; return; }
            var dir = Math.Sign(vol);
            var price = _lastPrice > 0 ? _lastPrice : pos.AveragePrice;
            _trail = new TrailState
            {
                Dir = dir, Entry = pos.AveragePrice, Best = dir > 0 ? Math.Max(price, pos.AveragePrice) : Math.Min(price, pos.AveragePrice),
                Started = DateTime.UtcNow, Set = _trailCfg.ToSettings()
            };
            _trailMsg = "Trailing started";
        }

        private void StopTrail(string why)
        {
            _trail = null;
            _trailMsg = why;
        }

        private void TrailTick(DateTime now)
        {
            TrailCleanupTick(now);
            var t = _trail;
            if (t == null) return;
            var tm = TradingManager;
            var pos = tm?.Position;
            var vol = pos?.Volume ?? 0;
            if (vol == 0 || Math.Sign(vol) != t.Dir) { EndTrailAndCancel("Trail ended: position closed, trail stop cancelled"); return; }
            if (t.Pending != null && !t.Pending.IsCompleted) return;               // last change still in flight
            if ((now - t.LastModify).TotalMilliseconds < 800) return;               // throttle

            var tick = tm.Security?.TickSize ?? 0.25m;
            var price = _lastPrice > 0 ? _lastPrice : t.Best;
            var exit = t.Dir > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            var stops = tm.Orders?.Where(o => IsLive(o) && Mine(o) && IsStopOrder(o) && o.Direction == exit).ToList() ?? new List<Order>();
            var stop = t.Dir > 0 ? stops.OrderByDescending(o => o.TriggerPrice).FirstOrDefault() : stops.OrderBy(o => o.TriggerPrice).FirstOrDefault();
            var tp = tm.Orders?.Where(o => IsLive(o) && Mine(o) && o.Type == OrderTypes.Limit && o.Direction == exit)
                .OrderBy(o => Math.Abs(o.Price - price)).FirstOrDefault();

            var x = new TrailInputs
            {
                Dir = t.Dir, Entry = t.Entry, Price = price, Tick = tick,
                CurrentStop = stop?.TriggerPrice, Tp = tp?.Price
            };
            lock (_trailSync) { x.Best = t.Best; x.BigTradePrice = t.BigTradePrice; }
            try
            {
                if (t.Set.SwingAfterTrigger) x.SwingLevel = SwingBehind(t.Dir, price, t.Set.SwingBars);
                if (t.Set.DeltaFlip && CurrentBar >= 2) x.LastBarDelta = GetCandle(CurrentBar - 2).Delta;
                if (t.Set.DefendLevels) x.DefendLevel = DefendedLevel(t.Dir, price - t.Dir * t.Set.MinGap, t.Set.DefendLookbackBars, t.Set.DefendDeltaMin);
            }
            catch { /* bar data not ready */ }

            var next = TrailCalc.Next(t.Set, x, out var why);
            if (next == null) { t.Status = stop == null ? "no stop yet" : $"stop {stop.TriggerPrice:0.##}"; return; }

            t.LastModify = now;
            try
            {
                if (stop != null)
                {
                    var n = stop.Clone();
                    n.TriggerPrice = next.Value;
                    lock (_trailSync) { t.Touched.Add(stop); t.Touched.Add(n); }
                    t.Pending = tm.ModifyOrderAsync(stop, n, false, true);
                }
                else
                {
                    var o = new Order
                    {
                        Portfolio = tm.Portfolio, Security = tm.Security, Direction = exit, Type = OrderTypes.Stop,
                        QuantityToFill = Math.Abs(vol), TriggerPrice = next.Value, Comment = TrailComment
                    };
                    lock (_trailSync) t.Touched.Add(o);
                    if (tp != null && !string.IsNullOrEmpty(tp.OCOGroup)) o.OCOGroup = tp.OCOGroup;
                    t.Pending = tm.OpenOrderAsync(o, false, false, true);
                }
                t.Status = $"stop -> {next.Value:0.##} ({why})";
                t.Pending?.ContinueWith(r => { _trailMsg = "Trail order failed: " + (r.Exception?.InnerException?.Message ?? "error"); },
                    System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex) { t.Status = "order error: " + ex.Message; }
        }

        /// <summary>Nearest confirmed swing low (long) / high (short) behind price, from closed bars.</summary>
        private decimal? SwingBehind(int dir, decimal price, int n)
        {
            n = Math.Max(1, n);
            var last = CurrentBar - 2;                       // last closed bar
            for (var i = last - n; i >= Math.Max(n, last - 300); i--)
            {
                var c = GetCandle(i);
                var v = dir > 0 ? c.Low : c.High;
                var ok = true;
                for (var k = 1; k <= n && ok; k++)
                {
                    var a = GetCandle(i - k); var b = GetCandle(i + k);
                    ok = dir > 0 ? (a.Low > v && b.Low >= v) : (a.High < v && b.High <= v);
                }
                if (ok && (price - v) * dir > 0) return v;
            }
            return null;
        }

        /// <summary>Highest (long) / lowest (short) price behind <paramref name="limit"/> with strong delta on our side.</summary>
        private decimal? DefendedLevel(int dir, decimal limit, int bars, decimal minDelta)
        {
            var acc = new Dictionary<decimal, decimal>();
            var last = CurrentBar - 2;
            for (var i = last; i > Math.Max(0, last - Math.Max(1, bars)); i--)
                foreach (var lv in GetCandle(i).GetAllPriceLevels())
                {
                    acc.TryGetValue(lv.Price, out var dsum);
                    acc[lv.Price] = dsum + (lv.Ask - lv.Bid);
                }
            decimal? best = null;
            foreach (var kv in acc)
            {
                if ((limit - kv.Key) * dir <= 0) continue;              // must be behind price
                if (kv.Value * dir < minDelta) continue;                 // buyers defending (long) / sellers (short)
                if (best == null || (kv.Key - best.Value) * dir > 0) best = kv.Key;
            }
            return best;
        }

        #endregion

        #region Pop-up

        private bool _trailPopupOpen, _trailAdvanced;
        private int _trailFocus = -1;
        private string _trailEdit;
        private string _trailMsg = "";
        private Rectangle _trailRect;
        private readonly List<(Rectangle r, string id)> _trailHits = new List<(Rectangle, string)>();

        private sealed class TRow { public string Id, Label; public bool IsBool; public Func<TrailStore, decimal> Get; public Action<TrailStore, decimal> Set; }

        private static readonly TRow[] BasicRows =
        {
            new TRow { Id = "Offset", Label = "Offset (pts behind best price)", Get = c => c.Offset, Set = (c, v) => c.Offset = v },
            new TRow { Id = "Step", Label = "Step (pts per move)", Get = c => c.Step, Set = (c, v) => c.Step = v },
        };

        private static readonly TRow[] AdvRows =
        {
            new TRow { Id = "TightenNearTp", Label = "Tighten near TP", IsBool = true, Get = c => c.TightenNearTp ? 1 : 0, Set = (c, v) => c.TightenNearTp = v != 0 },
            new TRow { Id = "TpPct", Label = "  trigger: % of the way to TP", Get = c => c.TpPct, Set = (c, v) => c.TpPct = v },
            new TRow { Id = "TightOffset", Label = "  tight offset (pts)", Get = c => c.TightOffset, Set = (c, v) => c.TightOffset = v },
            new TRow { Id = "SwingAfterTrigger", Label = "After trigger: trail to swing", IsBool = true, Get = c => c.SwingAfterTrigger ? 1 : 0, Set = (c, v) => c.SwingAfterTrigger = v != 0 },
            new TRow { Id = "SwingBars", Label = "  swing bars each side", Get = c => c.SwingBars, Set = (c, v) => c.SwingBars = (int)v },
            new TRow { Id = "SwingPast", Label = "  past the swing by (pts)", Get = c => c.SwingPast, Set = (c, v) => c.SwingPast = v },
            new TRow { Id = "DeltaFlip", Label = "Tighten on delta flip", IsBool = true, Get = c => c.DeltaFlip ? 1 : 0, Set = (c, v) => c.DeltaFlip = v != 0 },
            new TRow { Id = "DeltaFlipMin", Label = "  bar delta against me ≥", Get = c => c.DeltaFlipMin, Set = (c, v) => c.DeltaFlipMin = v },
            new TRow { Id = "DefendLevels", Label = "Trail behind defended levels", IsBool = true, Get = c => c.DefendLevels ? 1 : 0, Set = (c, v) => c.DefendLevels = v != 0 },
            new TRow { Id = "DefendDeltaMin", Label = "  level delta ≥", Get = c => c.DefendDeltaMin, Set = (c, v) => c.DefendDeltaMin = v },
            new TRow { Id = "DefendLookbackBars", Label = "  look back (bars)", Get = c => c.DefendLookbackBars, Set = (c, v) => c.DefendLookbackBars = (int)v },
            new TRow { Id = "BigTrade", Label = "Trail behind big trade", IsBool = true, Get = c => c.BigTrade ? 1 : 0, Set = (c, v) => c.BigTrade = v != 0 },
            new TRow { Id = "BigTradeSize", Label = "  big trade size ≥ (contracts)", Get = c => c.BigTradeSize, Set = (c, v) => c.BigTradeSize = v },
            new TRow { Id = "BigTradeOffset", Label = "  points behind it", Get = c => c.BigTradeOffset, Set = (c, v) => c.BigTradeOffset = v },
            new TRow { Id = "MinGap", Label = "Never closer to price than (pts)", Get = c => c.MinGap, Set = (c, v) => c.MinGap = v },
        };

        private TRow[] Rows => _trailAdvanced ? AdvRows : BasicRows;

        private void OpenTrailPopup()
        {
            LoadTrailCfg();
            _trailPopupOpen = true;
            _trailFocus = -1; _trailEdit = null;
            if (!TrailActive) _trailMsg = TradingManager?.Position?.Volume is decimal v && v != 0 ? "" : "Open a position first; then Start";
        }

        private void CommitEdit()
        {
            if (_trailFocus < 0 || _trailEdit == null) return;
            var row = Rows[_trailFocus];
            if (!row.IsBool && decimal.TryParse(_trailEdit, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v >= 0) row.Set(_trailCfg, v);
            _trailEdit = null;
        }

        private void DrawTrailPopup(RenderContext ctx, RenderFont font, Snap s)
        {
            _trailHits.Clear();
            var th = ctx.MeasureString("Ag", font).Height;
            var lh = th + 8; var fh = th + 5;
            const int pad = 10, gap = 12;
            var rows = Rows;
            var labelW = AdvRows.Concat(BasicRows).Max(r => ctx.MeasureString(r.Label, font).Width);
            var boxW = Math.Max(70, ctx.MeasureString("00000.00|", font).Width + 10);
            var status = TrailActive ? "ON: " + _trail.Status : (_trailMsg ?? "");
            var w = Math.Max(pad + labelW + gap + boxW + pad, ctx.MeasureString(status, font).Width + 2 * pad);
            var headH = th + 12 + fh + 8;
            var bh = headH + rows.Length * lh + th + 10 + fh + 16;
            var bx = _buttons.FirstOrDefault(b => b.id == "trail").r;
            var x = Math.Max(_bar.Left + 4, Math.Min(bx.X - w / 2, _bar.Right - w - 4));
            var y = Position == BarPosition.Bottom ? _bar.Top - bh - 4 : _bar.Bottom + 4;
            _trailRect = new Rectangle(x, y, w, bh);
            ctx.FillRectangle(Color.FromArgb(255, 20, 21, 27), _trailRect);
            ctx.DrawRectangle(new RenderPen(Color.FromArgb(200, 160, 160, 170), 1), _trailRect);
            ctx.DrawString("Trailing stop  (only ever tightens · test on sim)", font, TextColor, x + pad, y + 6);

            // Tabs
            var tx = x + pad; var tyTab = y + th + 12;
            foreach (var (id, label, on) in new[] { ("tab_basic", "Basic", !_trailAdvanced), ("tab_adv", "Advanced", _trailAdvanced) })
            {
                var tw = ctx.MeasureString(label, font).Width + 16;
                var r = new Rectangle(tx, tyTab, tw, fh);
                ctx.FillRectangle(Color.FromArgb(on ? 150 : 40, 135, 206, 250), r);
                ctx.DrawString(label, font, on ? Color.Black : TextColor, r.X + 8, r.Y + (fh - th) / 2);
                _trailHits.Add((r, id)); tx += tw + 6;
            }

            var fy = y + headH; var fx = x + pad + labelW + gap;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                ctx.DrawString(row.Label, font, row.Label.StartsWith("  ") ? DimColor : TextColor, x + pad, fy + (fh - th) / 2);
                var fr = new Rectangle(fx, fy, boxW, fh);
                if (row.IsBool)
                {
                    var on = row.Get(_trailCfg) != 0;
                    var cb = new Rectangle(fx, fy, fh, fh);
                    ctx.FillRectangle(on ? Color.FromArgb(220, 135, 206, 250) : Color.FromArgb(255, 32, 34, 42), cb);
                    ctx.DrawRectangle(new RenderPen(Color.FromArgb(150, 160, 160, 170), 1), cb);
                    ctx.DrawString(on ? "on" : "off", font, DimColor, cb.Right + 6, fy + (fh - th) / 2);
                    _trailHits.Add((new Rectangle(fx, fy, boxW, fh), "r" + i));
                }
                else
                {
                    ctx.FillRectangle(Color.FromArgb(255, 32, 34, 42), fr);
                    ctx.DrawRectangle(new RenderPen(_trailFocus == i ? WarnColor : Color.FromArgb(120, 140, 140, 150), 1), fr);
                    var txt = _trailFocus == i && _trailEdit != null ? _trailEdit + (DateTime.UtcNow.Millisecond < 500 ? "|" : "")
                        : row.Get(_trailCfg).ToString("0.##", CultureInfo.InvariantCulture);
                    ctx.DrawString(txt, font, TextColor, fr.X + 5, fr.Y + (fh - th) / 2);
                    _trailHits.Add((fr, "r" + i));
                }
                fy += lh;
            }

            ctx.DrawString(status, font, TrailActive ? Color.FromArgb(255, 135, 206, 250) : WarnColor, x + pad, fy + 2);
            fy += th + 10;
            var bxx = x + pad;
            foreach (var (id, label) in new[] { TrailActive ? ("stop", "Stop trail") : ("start", "Start trail"), ("close", "Close") })
            {
                var bw = ctx.MeasureString(label, font).Width + 16;
                var br = new Rectangle(bxx, fy, bw, fh);
                var col = id == "start" ? GoodColor : id == "stop" ? BadColor : DimColor;
                ctx.FillRectangle(Color.FromArgb(id == "close" ? 50 : 120, col), br);
                ctx.DrawRectangle(new RenderPen(Color.FromArgb(160, 160, 160, 170), 1), br);
                ctx.DrawString(label, font, TextColor, br.X + 8, br.Y + (fh - th) / 2);
                _trailHits.Add((br, id)); bxx += bw + 8;
            }
        }

        /// <summary>Returns true when the click was handled by the pop-up.</summary>
        private bool TrailMouseDown(Point pt)
        {
            foreach (var (r, id) in _trailHits)
            {
                if (!r.Contains(pt)) continue;
                CommitEdit();
                if (id == "tab_basic") { _trailAdvanced = false; _trailFocus = -1; }
                else if (id == "tab_adv") { _trailAdvanced = true; _trailFocus = -1; }
                else if (id.StartsWith("r"))
                {
                    var i = int.Parse(id.Substring(1), CultureInfo.InvariantCulture);
                    var row = Rows[i];
                    if (row.IsBool) { row.Set(_trailCfg, row.Get(_trailCfg) != 0 ? 0 : 1); _trailFocus = -1; }
                    else { _trailFocus = i; _trailEdit = ""; }
                    SaveTrailCfg();
                }
                else if (id == "start") { SaveTrailCfg(); StartTrail(); }
                else if (id == "stop") StopTrail("Trail stopped (stop order left where it is)");
                else if (id == "close") _trailPopupOpen = false;
                try { RedrawChart(); } catch { }
                return true;
            }
            if (_trailRect.Contains(pt)) return true;
            CommitEdit(); SaveTrailCfg();
            _trailPopupOpen = false;
            try { RedrawChart(); } catch { }
            return false;
        }

        private bool TrailKeyDown(Avalonia.Input.KeyEventArgs e)
        {
            var k = e.Key;
            if (k == AvKey.Escape) { CommitEdit(); SaveTrailCfg(); _trailPopupOpen = false; }
            else if (_trailFocus < 0) return false;
            else
            {
                string ch = null;
                if (k >= AvKey.D0 && k <= AvKey.D9) ch = ((int)(k - AvKey.D0)).ToString(CultureInfo.InvariantCulture);
                else if (k >= AvKey.NumPad0 && k <= AvKey.NumPad9) ch = ((int)(k - AvKey.NumPad0)).ToString(CultureInfo.InvariantCulture);
                else if (k == AvKey.OemPeriod || k == AvKey.Decimal) ch = ".";
                _trailEdit ??= "";
                if (ch != null) { if (!(ch == "." && _trailEdit.Contains('.')) && _trailEdit.Length < 9) _trailEdit += ch; }
                else if (k == AvKey.Back) { if (_trailEdit.Length > 0) _trailEdit = _trailEdit.Substring(0, _trailEdit.Length - 1); }
                else if (k == AvKey.Enter || k == AvKey.Tab)
                {
                    CommitEdit(); SaveTrailCfg();
                    if (k == AvKey.Tab)
                    {
                        var rows = Rows;
                        for (var j = 1; j <= rows.Length; j++) { var n = (_trailFocus + j) % rows.Length; if (!rows[n].IsBool) { _trailFocus = n; _trailEdit = ""; break; } }
                    }
                    else _trailFocus = -1;
                }
                else return false;
            }
            e.Handled = true;
            try { RedrawChart(); } catch { }
            return true;
        }

        #endregion
    }
}
