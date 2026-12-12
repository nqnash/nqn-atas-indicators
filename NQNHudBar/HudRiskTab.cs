// Risk & account tab (2026-12-06): live account details (read-only) and this account's limits, editable here
// as well as in the HUD pop-up. Limits are saved per account in HudAccounts.json (not in the chart template),
// and also as the template for other accounts of the same firm, exactly like the pop-up.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using OFT.Attributes;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        private const string RA = "Risk & account";
        private DateTime _initAt = DateTime.MaxValue;

        private Snap LiveSnap { get { lock (_sync) return _snap; } }
        private static string Na => "–";

        // ---- Account (live, read-only; values are as of when this window was opened) ----
        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Account", GroupName = "Account (live)", Order = 1, Description = "Values are as of when you opened this window.")][ReadOnly(true)]
        public string InfoAccount => LiveSnap is var s && s.HasAccount ? s.Account + (s.FirmLabel != "" ? $"  ({s.FirmLabel})" : "") : "no account selected";

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Limits read from", GroupName = "Account (live)", Order = 2, Description = "auto = from the broker / prop firm; manual = typed for this account; firm = this firm's saved template.")][ReadOnly(true)]
        public string InfoLimitSrc => LiveSnap is var s && s.LimitSrc != "" ? s.LimitSrc : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Balance", GroupName = "Account (live)", Order = 3)][ReadOnly(true)]
        public string InfoBalance => LiveSnap is var s && s.HasAccount ? Money(s.Balance) : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Start-of-day balance", GroupName = "Account (live)", Order = 4)][ReadOnly(true)]
        public string InfoStartBalance => LiveSnap is var s && s.HasAccount ? Money(s.Balance - s.DayClosed) : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Today's P&L", GroupName = "Account (live)", Order = 5)][ReadOnly(true)]
        public string InfoDayPnl => LiveSnap is var s && s.HasAccount ? $"{Money(s.DayPnl, true)}  (closed {Money(s.DayClosed, true)}, open {Money(s.OpenPnl, true)})" : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Liquidation level", GroupName = "Account (live)", Order = 6)][ReadOnly(true)]
        public string InfoFloor => LiveSnap is var s && s.Floor.HasValue ? $"{Money(s.Floor.Value)}  ({Money(s.Equity - s.Floor.Value)} away)" : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Daily loss left", GroupName = "Account (live)", Order = 7)][ReadOnly(true)]
        public string InfoDllLeft => LiveSnap is var s && s.DailyLoss.HasValue
            ? (s.DailyLoss.Value + s.DayPnl <= 0 ? "HIT" : $"{Money(s.DailyLoss.Value + s.DayPnl)}  (hit at balance {Money(s.Balance - s.DayClosed - s.DailyLoss.Value)})") : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Daily target left", GroupName = "Account (live)", Order = 8)][ReadOnly(true)]
        public string InfoDptLeft => LiveSnap is var s && s.DayTarget.HasValue
            ? (s.DayPnl >= s.DayTarget.Value ? "HIT" : $"{Money(s.DayTarget.Value - s.DayPnl)}  (at balance {Money(s.Balance - s.DayClosed + s.DayTarget.Value)})") : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Pass level", GroupName = "Account (live)", Order = 9)][ReadOnly(true)]
        public string InfoPass => LiveSnap is var s && s.Target.HasValue ? $"{Money(s.Target.Value)}  ({(s.Equity >= s.Target.Value ? "reached" : Money(s.Target.Value - s.Equity) + " to go")})" : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Best day / consistency", GroupName = "Account (live)", Order = 10)][ReadOnly(true)]
        public string InfoConsistency => LiveSnap is var s && s.TotalProfit > 0
            ? $"{Money(s.BestDay)} = {s.BestDay / s.TotalProfit * 100:0}% of {Money(s.TotalProfit)} profit" + (s.Consistency.HasValue ? $"  (limit {s.Consistency.Value:0}%)" : "") : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Trades today", GroupName = "Account (live)", Order = 11)][ReadOnly(true)]
        public string InfoTrades => LiveSnap is var s && s.HasAccount
            ? $"{s.Today.Count}  ({s.Wins}W {s.Losses}L{(s.Streak != 0 ? $", streak {(s.Streak > 0 ? "W" : "L")}{Math.Abs(s.Streak)}" : "")})" : Na;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Discipline score", GroupName = "Account (live)", Order = 12)][ReadOnly(true)]
        public string InfoDiscipline => LiveSnap is var s && s.HasAccount ? s.Discipline.ToString() : Na;

        // ---- This account's limits (same values as the HUD pop-up) ----
        // Not template settings: the getter reads the saved profile, the setter saves it. Ignored while the
        // indicator is loading (a template applying its old copy must not overwrite the saved limits).
        private bool LimitEditOk => DateTime.UtcNow - _initAt > TimeSpan.FromSeconds(5) && LiveSnap.HasAccount;
        private decimal LimitGet(Func<Profile, decimal> f) { var s = LiveSnap; return s.HasAccount ? f(ProfileFor(s.Account, out _)) : 0; }
        private void LimitSet(decimal v, Action<Profile> set, Func<Profile, decimal> get)
        {
            if (!LimitEditOk || _store == null) return;
            var acct = LiveSnap.Account;
            var cur = ProfileFor(acct, out _);
            if (get(cur) == v) return;
            var p = new Profile { AccountSize = cur.AccountSize, MaxDrawdown = cur.MaxDrawdown, DailyLoss = cur.DailyLoss,
                ProfitTarget = cur.DailyTarget > 0 ? cur.DailyTarget : cur.ProfitTarget, ConsistencyPct = cur.ConsistencyPct, DailyTarget = 0 };
            set(p);
            _store.Accounts[acct] = p;
            var firm = DetectFirm(acct).key;
            if (firm != "OTHER") _store.Firms[firm] = p;
            SaveStore();
            _statsDirty = true;
        }
        private const string LimDesc = "Saved for the selected account (and as the template for the same firm), not in the chart template. 0 = not set. Values the broker gives (auto) win over these.";

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Account size $", GroupName = "This account's limits", Order = 20, Description = LimDesc)][Range(0, 10000000)]
        public decimal LimAccountSize { get => LimitGet(p => p.AccountSize); set => LimitSet(value, p => p.AccountSize = value, p => p.AccountSize); }

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Max drawdown $", GroupName = "This account's limits", Order = 21, Description = LimDesc)][Range(0, 10000000)]
        public decimal LimMaxDrawdown { get => LimitGet(p => p.MaxDrawdown); set => LimitSet(value, p => p.MaxDrawdown = value, p => p.MaxDrawdown); }

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Daily loss limit $", GroupName = "This account's limits", Order = 22, Description = LimDesc)][Range(0, 10000000)]
        public decimal LimDailyLoss { get => LimitGet(p => p.DailyLoss); set => LimitSet(value, p => p.DailyLoss = value, p => p.DailyLoss); }

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Daily profit target $", GroupName = "This account's limits", Order = 23, Description = LimDesc)][Range(0, 10000000)]
        public decimal LimTarget { get => LimitGet(p => p.DailyTarget > 0 ? p.DailyTarget : p.ProfitTarget); set => LimitSet(value, p => p.ProfitTarget = value, p => p.DailyTarget > 0 ? p.DailyTarget : p.ProfitTarget); }

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Consistency rule %", GroupName = "This account's limits", Order = 24, Description = LimDesc)][Range(0, 100)]
        public decimal LimConsistency { get => LimitGet(p => p.ConsistencyPct); set => LimitSet(value, p => p.ConsistencyPct = value, p => p.ConsistencyPct); }

        // ---- ATAS risk manager (Components/RmSettings.cnf, read only) ----
        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "Use ATAS risk manager limits", GroupName = "ATAS risk manager", Order = 15, Description = "Reads the loss limit, profit target and trades-per-day limit you set in ATAS's own risk manager for this account. Where one is switched on there, it replaces the HUD's value (for the loss limit the tighter of it and the broker's is used). Read only: the HUD never changes the ATAS file.")]
        public bool UseAtasRiskManager { get; set; } = true;

        [Tab(TabName = RA, TabOrder = 1)][Display(Name = "ATAS risk manager", GroupName = "ATAS risk manager", Order = 16, Description = "What ATAS's risk manager has for the selected account, as of when this window was opened.")][ReadOnly(true)]
        public string InfoAtasRm
        {
            get
            {
                var s = LiveSnap; if (!s.HasAccount) return Na;
                var r = RmFor(s.Account); if (r == null) return "nothing set for this account";
                var parts = new List<string>
                {
                    "loss limit " + (r.UseLoss ? Money(r.Loss) : "off"),
                    "target " + (r.UseTarget ? Money(r.Target) : "off"),
                    "trades/day " + (r.UseTrades ? r.Trades.ToString() : "off"),
                    "loss streak " + (r.UseConsec ? r.Consec.ToString() : "off"),
                };
                return string.Join(", ", parts) + (r.InclComm ? " (P&L incl. commissions)" : "") + (UseAtasRiskManager ? "" : "  [not used]");
            }
        }

        private sealed class RmLimits { public bool UseLoss, UseTarget, UseTrades, UseConsec, InclComm; public decimal Loss, Target; public int Trades, Consec; }
        private static readonly string RmPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "ATAS", "Components", "RmSettings.cnf");
        private Dictionary<string, RmLimits> _rm;
        private DateTime _rmMtime, _rmChecked;
        private readonly object _rmLock = new object();

        private RmLimits RmFor(string acct)
        {
            if (string.IsNullOrEmpty(acct)) return null;
            lock (_rmLock)
            {
                var now = DateTime.UtcNow;
                if (_rm == null || now - _rmChecked > TimeSpan.FromSeconds(5))
                {
                    _rmChecked = now;
                    try
                    {
                        var mt = File.Exists(RmPath) ? File.GetLastWriteTimeUtc(RmPath) : DateTime.MinValue;
                        if (_rm == null || mt != _rmMtime)
                        {
                            _rmMtime = mt;
                            var d = new Dictionary<string, RmLimits>(StringComparer.OrdinalIgnoreCase);
                            if (mt != DateTime.MinValue)
                            {
                                string txt;
                                using (var fs = new FileStream(RmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                                using (var sr = new StreamReader(fs)) txt = sr.ReadToEnd();
                                using var doc = JsonDocument.Parse(txt);
                                foreach (var e in doc.RootElement.EnumerateArray())
                                {
                                    bool B(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
                                    decimal D(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0;
                                    var id = e.TryGetProperty("accountId", out var a) ? a.GetString() : null;
                                    if (string.IsNullOrEmpty(id)) continue;
                                    d[id] = new RmLimits
                                    {
                                        UseLoss = B("useLossLimit"), Loss = Math.Abs(D("lossLimit")),
                                        UseTarget = B("useProfitTarget"), Target = D("profitTarget"),
                                        UseTrades = B("useTradesNumberLimit"), Trades = (int)D("tradesNumberDayLimit"),
                                        UseConsec = B("useConsecutiveLossesLimit"), Consec = (int)D("consecutiveLossesLimit"),
                                        InclComm = B("includeCommissionsInPnL"),
                                    };
                                }
                            }
                            _rm = d;
                        }
                    }
                    catch { _rm ??= new Dictionary<string, RmLimits>(); }   // half-written file: keep the last good copy
                }
                return _rm.TryGetValue(acct, out var r) ? r : null;
            }
        }

        private int? RmTradesLimit(string acct)
        {
            if (!UseAtasRiskManager) return null;
            var r = RmFor(acct);
            return r != null && r.UseTrades && r.Trades > 0 ? r.Trades : (int?)null;
        }

        // Called while building the snapshot, after the HUD's own limits are set.
        private void ApplyAtasRm(Snap s, List<string> dbg)
        {
            if (!UseAtasRiskManager) return;
            var r = RmFor(s.Account);
            if (r == null) { dbg.Add("ATAS RM none"); return; }
            var used = new List<string>();
            if (r.UseLoss && r.Loss > 0)
            {
                s.DailyLoss = s.Auto[2].HasValue && s.Auto[2].Value > 0 ? Math.Min(s.Auto[2].Value, r.Loss) : r.Loss;
                used.Add($"DLL {r.Loss:0}");
            }
            if (r.UseTarget && r.Target > 0) { s.DayTarget = r.Target; used.Add($"DPT {r.Target:0}"); }
            if (used.Count > 0) s.LimitSrc = s.LimitSrc == "" ? "ATAS RM" : s.LimitSrc + " + ATAS RM";
            dbg.Add("ATAS RM " + (used.Count > 0 ? string.Join(" ", used) : "nothing on"));
        }
    }
}
