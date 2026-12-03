# Issue #181/#183 — measured results (path-local semantic executor overhead, Minotaur #246 Track GLR)

Measured on CI (GitHub Actions `ubuntu-latest`, .NET 8, X64, 4 cores,
run 46308550730 on PR #184, 2026-11-29) by the `article-measurements` job of
`.github/workflows/ci.yml`; raw artifacts: `article-measurements` run artifact
(`issue-181/`). Harness: `DevelApp.Benchmarks --measure-issue181`
(`Issue181Measurement`).

## What was measured

Path-local semantic executor (engine #181, PR #182) overhead per parse under
varied ambiguity budgets: ambiguous `<expr> ::= <expr> '+' <expr> | <expr> ::= <NUMBER>`
grammar, inputs of 100/200/400 terms, pinned `ParserPathBudget` 1/2/4/10/32,
baseline (executor off) vs executor-on (counting handler on `expr`),
warmup 2 + reps 5, median wall-clock. `RESULTS.md` holds the table;
`issue-181-semantic-action-overhead.csv` / `issue-181-summary.json` are the raw rows.

Headline (single 4-core hosted runner, medians over 5 reps — honest scope,
not a cross-machine study): executor overhead is small at budget 1 (~1–10 %)
and grows with the ambiguity budget because the memoized re-derivation branch
re-executes the handler per live path (300k dispatches at budget 32 / 100
terms, ~10–44 % wall-clock overhead there). Pack discipline held everywhere:
exactly 1 committed path per parse; quarantined-path count grows with budget
(42,720 at budget 32 / 100 terms); committed products stay at 1–2 (only the
winning path's own reductions reach the pack — the quarantine semantics from
#181 showing up in the numbers).
