// Firm rules (2026-12-06): a rules table per prop firm plan + account size, in ATAS/NQN/FirmRules.json
// (written with the defaults below the first time, then yours to edit; reloaded when it changes).
// The plan is picked from the account ID (regex "Match"); the size from the ID's "size" group, else the broker,
// else the standard size nearest the balance. Rules only fill gaps: broker values, your own per-account
// limits and ATAS's risk manager all win over them. They replace the old "copy the last account of this firm" template.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using OFT.Attributes;

namespace JakeIndicators
{
    public partial class NQNHudBar
    {
        public sealed class SizeRule
        {
            public decimal Target { get; set; }        // eval profit target $ (0 = none, e.g. funded)
            public decimal MaxDrawdown { get; set; }   // $ (0 = unknown)
            public decimal DailyLoss { get; set; }     // $ (0 = none)
            public decimal Consistency { get; set; }   // best day max % of profit (0 = none)
            public decimal PayoutBuffer { get; set; }  // funded: $ above size before a payout (shown as the pass level)
        }
        public sealed class FirmPlan
        {
            public string Id { get; set; } = "";
            public string Label { get; set; } = "";
            public string Match { get; set; } = "";     // regex on the account ID; optional (?<size>\d+) group in K
            public string Stage { get; set; } = "Eval"; // Eval / Funded
            public string Drawdown { get; set; } = "";  // EOD trailing / Intraday trailing / Static (info)
            public bool Checked { get; set; }           // you confirmed these numbers
            public string Note { get; set; } = "";
            public string FlatBy { get; set; } = "";     // NY time you must be flat by, "16:10" (ticker warning)
            public Dictionary<string, SizeRule> Sizes { get; set; } = new Dictionary<string, SizeRule>();
        }
        public sealed class FirmRulesFile { public string About { get; set; } = ""; public List<FirmPlan> Plans { get; set; } = new List<FirmPlan>(); }

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Use firm rules table", GroupName = "Firm rules", Order = 17, Description = "Fills in size, drawdown, daily loss, target and consistency from ATAS/NQN/FirmRules.json for the plan the account ID matches. Only fills what the broker, your own limits or ATAS's risk manager don't give.")]
        public bool UseFirmRules { get; set; } = true;

        [Tab(TabName = "Risk & account", TabOrder = 1)][Display(Name = "Matched plan", GroupName = "Firm rules", Order = 18, Description = "Which row of FirmRules.json the selected account uses, as of when this window was opened.")][ReadOnly(true)]
        public string InfoFirmRule
        {
            get
            {
                var s = LiveSnap; if (!s.HasAccount) return Na;
                var (p, size, r) = FirmRuleFor(s.Account, s.Auto[0], s.Balance);
                if (p == null) return "no plan matches this account ID";
                if (r == null) return $"{p.Label} {size}K: no row for this size in FirmRules.json";
                return $"{p.Label} {size}K{(p.Checked ? "" : " (not checked yet)")}: DD {Money(r.MaxDrawdown)} {p.Drawdown}, DLL {(r.DailyLoss > 0 ? Money(r.DailyLoss) : "none")}, target {(r.Target > 0 ? Money(r.Target) : "none")}, consistency {(r.Consistency > 0 ? r.Consistency.ToString("0") + "%" : "none")}";
            }
        }

        private static readonly string RulesPath = Path.Combine(Dir, "FirmRules.json");
        private FirmRulesFile _rules;
        private DateTime _rulesMtime, _rulesChecked;
        private readonly object _rulesLock = new object();

        private List<FirmPlan> Plans()
        {
            lock (_rulesLock)
            {
                var now = DateTime.UtcNow;
                if (_rules != null && now - _rulesChecked < TimeSpan.FromSeconds(5)) return _rules.Plans;
                _rulesChecked = now;
                try
                {
                    if (!File.Exists(RulesPath))
                    {
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(RulesPath, JsonSerializer.Serialize(DefaultRules(), new JsonSerializerOptions { WriteIndented = true }));
                    }
                    var mt = File.GetLastWriteTimeUtc(RulesPath);
                    if (_rules == null || mt != _rulesMtime)
                    {
                        _rules = JsonSerializer.Deserialize<FirmRulesFile>(File.ReadAllText(RulesPath)) ?? new FirmRulesFile();
                        foreach (var p in _rules.Plans) if (string.IsNullOrEmpty(p.FlatBy)) p.FlatBy = DefaultFlatBy(p.Id);
                        _rulesMtime = mt;
                    }
                }
                catch { _rules ??= DefaultRules(); }   // bad edit: keep the last good copy
                return _rules.Plans;
            }
        }

        // True when the account's plan trails intraday (peak equity, not end-of-day balance).
        private bool IntradayPlan(string acct, decimal balance)
        {
            if (!UseFirmRules) return false;
            var (p, _, _) = FirmRuleFor(acct, null, balance);
            return p?.Drawdown?.StartsWith("Intraday", StringComparison.OrdinalIgnoreCase) == true;
        }

        // Firm "flat by" times, NY (not confirmed: check each firm's rules page).
        private static string DefaultFlatBy(string id) =>
            id == null ? "" : id.StartsWith("TPT") ? "16:10" : id.StartsWith("LUCID") ? "16:45" : id.StartsWith("MFFU") ? "16:10" : id.StartsWith("TRADEIFY") ? "16:59" : "";

        private static readonly int[] StdSizes = { 25, 50, 100, 150, 200, 250, 300 };

        private (FirmPlan plan, int size, SizeRule rule) FirmRuleFor(string acct, decimal? brokerSize, decimal balance)
        {
            if (string.IsNullOrEmpty(acct)) return (null, 0, null);
            foreach (var p in Plans())
            {
                Match m;
                try { m = Regex.Match(acct, p.Match ?? "", RegexOptions.IgnoreCase); } catch { continue; }
                if (!m.Success || string.IsNullOrEmpty(p.Match)) continue;
                int size = 0;
                if (m.Groups["size"].Success && int.TryParse(m.Groups["size"].Value, out var k)) size = k;
                else if (brokerSize.HasValue && brokerSize.Value > 0) size = (int)Math.Round(brokerSize.Value / 1000m);
                else if (balance > 0)
                {
                    var bk = balance / 1000m;
                    size = StdSizes.Where(z => p.Sizes.ContainsKey(z.ToString())).DefaultIfEmpty(0).OrderBy(z => Math.Abs(bk - z)).First();
                    if (size == 0) size = StdSizes.OrderBy(z => Math.Abs(bk - z)).First();
                }
                p.Sizes.TryGetValue(size.ToString(), out var r);
                return (p, size, r);
            }
            return (null, 0, null);
        }

        // Merge the matched rule into the account's limits. Own per-account values win; a learned firm template loses.
        private Profile WithFirmRule(Snap s, Profile prof, ref bool fromFirm, List<string> dbg, out bool used)
        {
            used = false; _ruleBuffer = null;
            if (!UseFirmRules) return prof;
            var (p, size, r) = FirmRuleFor(s.Account, s.Auto[0], s.Balance);
            if (p == null) { dbg.Add("Rules none"); return prof; }
            s.FirmLabel = $"{p.Label} {size}K";
            if (r == null) { dbg.Add($"Rules {p.Id} {size}K no row"); return prof; }
            var baseP = fromFirm ? new Profile() : prof;
            decimal Pick(decimal own, decimal rule) => own > 0 ? own : rule;
            var target = p.Stage.Equals("Funded", StringComparison.OrdinalIgnoreCase) ? 0 : r.Target;
            var merged = new Profile
            {
                AccountSize = Pick(baseP.AccountSize, size * 1000m),
                MaxDrawdown = Pick(baseP.MaxDrawdown, r.MaxDrawdown),
                DailyLoss = Pick(baseP.DailyLoss, r.DailyLoss),
                ProfitTarget = Pick(baseP.DailyTarget > 0 ? baseP.DailyTarget : baseP.ProfitTarget, target),
                ConsistencyPct = Pick(baseP.ConsistencyPct, r.Consistency),
            };
            _ruleBuffer = p.Stage.Equals("Funded", StringComparison.OrdinalIgnoreCase) && r.PayoutBuffer > 0 ? r.PayoutBuffer : (decimal?)null;
            if (fromFirm) fromFirm = false;
            used = true;
            dbg.Add($"Rules {p.Id} {size}K{(p.Checked ? "" : " unchecked")}");
            return merged;
        }
        private decimal? _ruleBuffer;   // funded payout buffer of the last matched rule (pass level = size + buffer)

        // First-run defaults: numbers from the firms' sites / reviews as of Dec 2026. Checked = false until you confirm.
        private static FirmRulesFile DefaultRules()
        {
            SizeRule R(decimal t, decimal dd, decimal dll, decimal c, decimal buf = 0) => new SizeRule { Target = t, MaxDrawdown = dd, DailyLoss = dll, Consistency = c, PayoutBuffer = buf };
            FirmPlan P(string id, string label, string match, string stage, string dd, string note, params (int k, SizeRule r)[] sizes)
            {
                var p = new FirmPlan { Id = id, Label = label, Match = match, Stage = stage, Drawdown = dd, Note = note, FlatBy = DefaultFlatBy(id) };
                foreach (var (k, r) in sizes) p.Sizes[k.ToString()] = r;
                return p;
            }
            return new FirmRulesFile
            {
                About = "NQN HUD firm rules. First matching plan wins (top to bottom). Match = regex on the account ID; (?<size>\\d+) = size in K. Sizes keyed by K. 0 = none / unknown. Set Checked to true once you've confirmed a plan. Broker values, your own per-account limits and ATAS's risk manager win over these.",
                Plans = new List<FirmPlan>
                {
                    P("TPT_EOD_TEST", "TPT EOD test", "^TPTEOD", "Eval", "EOD trailing", "EOD plan: daily loss limit applies.",
                        (50, R(3000, 2000, 1000, 50)), (150, R(9000, 4500, 2500, 50))),
                    P("TPT_PRO", "TPT PRO", "^TPPRO", "Funded", "Intraday trailing", "Funded after passing. Pass level shown = payout buffer.",
                        (50, R(0, 2000, 0, 0, 2000)), (150, R(0, 4500, 0, 0, 4500))),
                    P("TPT_LEGACY_TEST", "TPT test (legacy)", "^TPT\\d", "Eval", "EOD trailing", "Legacy test bought before the Nov 2026 plans: no daily loss limit.",
                        (50, R(3000, 2000, 0, 50)), (150, R(9000, 4500, 0, 50))),
                    P("LUCID_PRO_EVAL", "Lucid Pro eval", "^LTE(?<size>\\d{3})", "Eval", "EOD trailing", "No eval consistency. DLL option/EOD add-on vary per account: set those per account.",
                        (50, R(3000, 2000, 1200, 0)), (150, R(9000, 4500, 2700, 0))),
                    P("LUCID_PRO_FUNDED", "Lucid Pro funded", "^LTF(?<size>\\d{3})", "Funded", "EOD trailing", "40% payout consistency.",
                        (50, R(0, 2000, 1200, 40)), (150, R(0, 4500, 2700, 40))),
                    P("LUCID_FLEX_EVAL", "Lucid Flex eval", "^LFE(?<size>\\d{3})", "Eval", "EOD trailing", "No DLL unless you bought the option.",
                        (25, R(1250, 1000, 0, 50)), (50, R(3000, 2000, 0, 50)), (150, R(9000, 4500, 0, 50))),
                    P("LUCID_FLEX_FUNDED", "Lucid Flex funded", "^LFF(?<size>\\d{3})", "Funded", "EOD trailing", "No funded consistency.",
                        (50, R(0, 2000, 0, 0)), (150, R(0, 4500, 0, 0))),
                    P("LUCID_DIRECT", "Lucid Direct", "^LDE(?<size>\\d{3})", "Funded", "Intraday trailing", "Straight to funded, 20% consistency. Intraday trailing unless you bought the EOD option (then change Drawdown to EOD trailing). 50K drawdown not confirmed.",
                        (50, R(0, 0, 0, 20)), (150, R(0, 5000, 0, 20))),
                    P("MFFU_RAPID_EOD_EVAL", "MFFU Rapid EOD eval", "^MFFUEVREOD", "Eval", "EOD trailing", "30% eval consistency, no DLL.",
                        (50, R(3000, 2000, 0, 30))),
                    P("MFFU_RAPID_EVAL", "MFFU Rapid eval", "^MFFUEVRPD", "Eval", "EOD trailing", "50% eval consistency, no DLL. Once funded the drawdown is intraday trailing.",
                        (50, R(3000, 2000, 0, 50)), (150, R(9000, 4500, 0, 50))),
                    P("MFFU_PRO_EVAL", "MFFU Pro eval", "^MFFUEVPRO", "Eval", "EOD trailing", "Numbers not confirmed: check MFFU's Pro plan page.",
                        (50, R(3000, 2000, 0, 0)), (150, R(9000, 4500, 0, 0))),
                    P("MFFU_FUNDED", "MFFU funded", "^MFFUSF", "Funded", "Intraday trailing", "Sim funded. Intraday trailing from a Rapid eval; a funded account from Rapid EOD stays EOD (the ID does not say which, so set Drawdown per account type).",
                        (50, R(0, 2000, 0, 0)), (150, R(0, 4500, 0, 0))),
                    P("TRADEIFY_SELECT_EVAL", "Tradeify Select eval", "^RTSL(?<size>\\d+)\\d{9}$", "Eval", "EOD trailing", "40% consistency, no DLL in the eval.",
                        (50, R(3000, 2000, 0, 40)), (100, R(6000, 3000, 0, 40)), (150, R(9000, 4500, 0, 40))),
                    P("TRADEIFY_SELECT_FUNDED", "Tradeify Select funded", "^FRTSLX(?<size>\\d+)\\d{9}$", "Funded", "EOD trailing", "Select Daily funded has a DLL ($1,000 50K / $1,750 150K), Select Flex has none: set per account.",
                        (50, R(0, 2000, 0, 0)), (150, R(0, 4500, 0, 0))),
                }
            };
        }
    }
}
