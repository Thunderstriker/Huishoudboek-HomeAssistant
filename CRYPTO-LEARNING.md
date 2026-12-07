# Crypto monitor: learning from historical setups

**Status:** Proposal only. The monitor currently applies fixed rules to imported
BTC/USD and ETH/USD daily closes. It does not train a model. Its dashed outlook
shows when the recent pace could reach a price zone, not when a reversal is likely.
This document expands the learning phase in the [crypto monitor handoff](CRYPTO-TREND-MONITOR.md).

## First goal: prioritize existing setups

Start with one question: **which possible tops or bottoms flagged by the current
rules are more likely to follow through?** A model would rank existing setups
for review. It would not generate its own signals, predict an exact turning date,
place trades, or change the support/resistance outlook. It cannot catch reversals
the rules never flag; measuring those misses would be a separate project.

## Decide what the model should learn

- **Example target to agree before testing:** after a possible bottom opens, does
  a daily close reach at least 10% above the setup-day close within 56 days,
  before a daily close breaches the recorded invalidation level? For a possible
  top, use the matching move downward. The 10% threshold is a proposal, not a
  threshold that the app currently uses or a claim that it works.
- Score a setup once, using only what was known at the close that opened it.
  A later technical confirmation is not an input for this first model. A separate
  model for confirmed setups would need its own start date, inputs, and outcomes.
- Before implementation, agree on the move, horizon, treatment of setup expiry,
  and whether success means a close or an intraday touch. Use one definition
  consistently. If a data gap could change which event happened first, the
  outcome is unknown. A setup still awaiting candles is not a failure.
- Historical replays already provide 2-, 4-, and 8-week directional outcomes for
  confirmed signals. Reuse the replay engine and stored candles, but add explicit
  success/failure labels for early setups; the existing outcomes do not tell us
  whether a target was hit before invalidation.

## Build a dataset without looking ahead

- Generate one snapshot per setup from closed UTC candles. Save the pair, venue,
  date, rule version, data revision, and features available then: weekly structure,
  distance to the zone and invalidation level, momentum, volatility, and volume
  where known. For ETH, use relative performance against BTC only from matching
  dates on the same venue. Keep unknown values distinct from measured zeroes.
- Keep market histories separate. Longer Bitstamp history is useful for testing
  across more market periods; use Kraken to check whether the result transfers
  to the daily feed. The same market move on two venues, or in BTC and ETH, is
  not two independent examples.
- Report counts of eligible setups, completed outcomes, successes, failures,
  and unknowns by pair, direction, and market period. Thousands of candles can
  still yield too few independent setups to support learning.

## Validate before showing a score

1. Start with a simple, explainable model such as regularized logistic regression.
   Compare it with a fixed-rule ranking and a simple historical success-rate
   baseline on the **same eligible setups**. Keep the existing replay’s range-break
   baseline as a separate strategy comparison.
2. Train on older periods and test on later periods, rolling forward in time.
   Leave the newest period untouched until the design is fixed. Training outcomes
   must finish before the next test window begins; do not randomly shuffle rows.
   Keep overlapping events and correlated examples in mind when reporting results.
3. Before testing, agree on minimum sample sizes and a success criterion: for
   example, a higher share of setups that follow through **at the same review
   volume**, without hiding too many successful setups. Show results across
   different market conditions, not just one rally or crash.
4. If the result is promising, run in **shadow mode**: record scores and later
   outcomes without changing signals or sending notifications. Version the data,
   features, and model so results are reproducible and the model can be rolled
   back. Do not retrain or promote a model automatically.
5. Promote only after a deliberate review. Explain the main reasons for a rank and
   show the supporting sample size. Show probabilities only if they have been
   checked against observed rates on unseen data; otherwise, use a rank or say
   **not enough evidence**. If the model doesn’t beat the baseline, keep fixed rules.

## Proposed first implementation

Build an offline evaluation that exports the point-in-time setup snapshots and
outcomes, then reports whether a simple model improves on the baselines. This can
be done without changing the existing dashboard or connecting to any new service.
Decide the target, review volume, and evaluation criteria first. Before implementing
the feature, confirm its changelog version per [AGENTS.md](AGENTS.md).
