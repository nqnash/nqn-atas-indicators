# NQN ATAS indicators

Custom C# indicators for ATAS X (macOS), built for NQ order-flow trading.

| Folder | Indicator |
|---|---|
| `NQNHudBar` | **NQN HUD Bar**: account / risk / stats bar with Flatten, Cancel, % close, BE and Trail buttons; auto-flatten at the daily loss limit or profit target; fixed-dollar risk line; alerts ticker; discipline score. |
| `NQNMultiSymbolDivergence` | **NQN Multi-Symbol Divergence**: NQ, ES, YM, GC, CL, RTY as % change from a shared reset (hourly to monthly) in one panel. |

Also public: [nqnash/orderflowsuite](https://github.com/nqnash/orderflowsuite) (NQN Auto Profile, Tape Bubbles, Delta Signals, Composite Value Finder).

Build: `dotnet build -c Release` in a folder (references the ATAS X app bundle at `/Applications/ATAS X.app/Contents/MonoBundle`), then copy the DLL to `~/Library/Application Support/ATAS/Indicators`.

Use at your own risk; the trading buttons place real orders. Test on a sim account first.
