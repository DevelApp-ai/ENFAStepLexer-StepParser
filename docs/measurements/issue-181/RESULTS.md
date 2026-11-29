# Path-local semantic executor overhead (engine #181, Minotaur #246 Track GLR-2)

- OS: Ubuntu 26.04.1 LTS
- Runtime: .NET 8.0.34, X64, 4 logical processors
- Protocol: ambiguous `<expr> ::= <expr> '+' <expr> | <expr> ::= <NUMBER>` grammar, deterministic inputs of 100/200/400 terms;
  pinned PathBudget 1/2/4/10/32; warmup 2 + reps 5, median wall-clock per parse;
  baseline = executor off (legacy global action), executor-on = counting `IPathLocalSemanticHandler` on `expr`.
- Honest scope: single GitHub-hosted runner, in-process Stopwatch timing, medians over 5 reps; not a cross-machine study.

| PathBudget | Terms | Baseline ms | Executor ms | Overhead % | Handler calls | Committed paths | Quarantined | Products |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 100 | 4.577 | 5.028 | 9.85 | 7 | 1 | 199 | 1 |
| 2 | 100 | 8.217 | 9.276 | 12.89 | 1393 | 1 | 395 | 2 |
| 4 | 100 | 19.117 | 27.507 | 43.89 | 6174 | 1 | 1071 | 2 |
| 10 | 100 | 54.494 | 65.208 | 19.66 | 35630 | 1 | 5242 | 2 |
| 32 | 100 | 109.438 | 139.105 | 27.11 | 300552 | 1 | 42720 | 2 |
| 1 | 200 | 1.235 | 1.251 | 1.34 | 7 | 1 | 399 | 1 |
| 2 | 200 | 2.679 | 5.566 | 107.81 | 2793 | 1 | 795 | 2 |
| 4 | 200 | 9.396 | 10.770 | 14.62 | 12474 | 1 | 2171 | 2 |
| 10 | 200 | 34.017 | 39.823 | 17.07 | 73430 | 1 | 10842 | 2 |
| 32 | 200 | 231.505 | 303.922 | 31.28 | 669452 | 1 | 95620 | 2 |
| 1 | 400 | 2.256 | 2.526 | 11.94 | 7 | 1 | 799 | 1 |
| 2 | 400 | 5.752 | 9.162 | 59.28 | 5593 | 1 | 1595 | 2 |
| 4 | 400 | 18.378 | 21.050 | 14.53 | 25074 | 1 | 4371 | 2 |
| 10 | 400 | 67.956 | 76.550 | 12.65 | 149030 | 1 | 22042 | 2 |
| 32 | 400 | 475.268 | 638.659 | 34.38 | 1407252 | 1 | 201420 | 2 |
