using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DevelApp.StepParser;

namespace DevelApp.Benchmarks
{
    /// <summary>
    /// Non-BenchmarkDotNet measurement mode for engine issue #181 (Minotaur
    /// #246 Track GLR, increment 2): overhead of the path-local semantic
    /// executor per parse under varied ambiguity budgets, plus handler
    /// dispatch cost. Invoked via <c>--measure-issue181 &lt;outDir&gt;</c>;
    /// writes <c>issue-181-semantic-action-overhead.csv</c>,
    /// <c>issue-181-summary.json</c> and <c>RESULTS.md</c> into the output
    /// directory.
    ///
    /// Protocol: an intentionally ambiguous expression grammar
    /// (<c>&lt;expr&gt; ::= &lt;expr&gt; '+' &lt;expr&gt; | &lt;expr&gt; ::= &lt;NUMBER&gt;</c>)
    /// is parsed at <see cref="StepParserEngine.ParserPathBudget"/> 1/2/4/10/32
    /// over inputs of 100/200/400 terms, once with
    /// <see cref="StepParserEngine.PathLocalSemantics"/> unset (baseline,
    /// legacy global action path) and once with a counting handler installed.
    /// Per cell, wall-clock medians over warmup 2 + reps 5 are compared; the
    /// executor-on run additionally records handler dispatch calls and the
    /// pack's committed/quarantined path and product counts.
    /// </summary>
    public static class Issue181Measurement
    {
        private const int WarmupReps = 2;
        private const int Reps = 5;

        private static readonly int[] Budgets = { 1, 2, 4, 10, 32 };
        private static readonly int[] TokenCounts = { 100, 200, 400 };

        private const string Grammar =
            "Grammar: AmbExpr181\n" +
            "<expr> ::= <expr> '+' <expr>\n" +
            "<expr> ::= <NUMBER>\n" +
            "<NUMBER> ::= /[0-9]+/\n" +
            "<ws> ::= /[ \\t\\r\\n]+/ => { skip }\n";

        private sealed record Row(
            int PathBudget, int Terms,
            double BaselineMedianMs, double ExecutorMedianMs, double OverheadPct,
            long HandlerCalls, int CommittedPaths, int QuarantinedPaths, int CommittedProducts,
            bool BaselineSuccess, bool ExecutorSuccess);

        /// <summary>Counting path-local handler claiming the expr production.</summary>
        private sealed class CountingHandler : IPathLocalSemanticHandler
        {
            public long Calls;
            public string Name => "counting-expr";
            public bool CanHandle(string ruleName) => ruleName == "expr";
            public string? Validate(string ruleName) => CanHandle(ruleName) ? null : "not expr";
            public object? ExecuteReduction(PathSemanticContext context)
            {
                Calls++;
                return "expr-product";
            }
        }

        private static string MakeInput(int terms) =>
            string.Join("+", Enumerable.Range(1, terms).Select(i => i.ToString()));

        private static StepParserEngine NewEngine(int budget)
        {
            var engine = new StepParserEngine();
            engine.LoadGrammarFromContent(Grammar);
            engine.ParserPathBudget = budget; // pinned: disables the retry pass
            return engine;
        }

        /// <summary>Median wall-clock ms of one parse configuration over <see cref="Reps"/> reps.</summary>
        private static (double medianMs, bool anySuccess) Measure(int budget, string input, PathLocalSemanticExecutor? executor)
        {
            for (var w = 0; w < WarmupReps; w++)
            {
                using var engine = NewEngine(budget);
                engine.PathLocalSemantics = executor;
                engine.Parse(input, "bench.txt");
            }

            var samples = new List<double>(Reps);
            var anySuccess = false;
            for (var r = 0; r < Reps; r++)
            {
                using var engine = NewEngine(budget);
                engine.PathLocalSemantics = executor;
                var sw = Stopwatch.StartNew();
                var result = engine.Parse(input, "bench.txt");
                sw.Stop();
                anySuccess = anySuccess || result.Success;
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            return (samples[Reps / 2], anySuccess);
        }

        /// <summary>Run the measurement and write results into <paramref name="outDir"/>.</summary>
        public static int Run(string outDir)
        {
            Directory.CreateDirectory(outDir);
            var rows = new List<Row>();

            foreach (var terms in TokenCounts)
            {
                var input = MakeInput(terms);
                foreach (var budget in Budgets)
                {
                    var (baselineMedian, baselineOk) = Measure(budget, input, executor: null);

                    var handler = new CountingHandler();
                    var pack = new SemanticProductPack();
                    var executor = new PathLocalSemanticExecutor(new IPathLocalSemanticHandler[] { handler }, pack);
                    var (executorMedian, executorOk) = Measure(budget, input, executor);

                    var overheadPct = baselineMedian > 0
                        ? (executorMedian - baselineMedian) / baselineMedian * 100.0
                        : 0.0;
                    rows.Add(new Row(budget, terms, baselineMedian, executorMedian, overheadPct,
                        handler.Calls, pack.CommittedPathIds.Count, pack.QuarantinedPathIds.Count,
                        pack.Products.Count, baselineOk, executorOk));
                }
            }

            var csv = new StringBuilder();
            csv.AppendLine("pathBudget,terms,baselineMedianMs,executorMedianMs,overheadPct,handlerCalls,committedPaths,quarantinedPaths,committedProducts,baselineSuccess,executorSuccess");
            foreach (var r in rows)
            {
                csv.AppendLine($"{r.PathBudget},{r.Terms},{r.BaselineMedianMs:F3},{r.ExecutorMedianMs:F3},{r.OverheadPct:F2},{r.HandlerCalls},{r.CommittedPaths},{r.QuarantinedPaths},{r.CommittedProducts},{r.BaselineSuccess},{r.ExecutorSuccess}");
            }
            File.WriteAllText(Path.Combine(outDir, "issue-181-semantic-action-overhead.csv"), csv.ToString());

            var summary = new
            {
                issue = "ENFAStepLexer-StepParser#181/#183 (Minotaur #246 Track GLR, increment 2)",
                harness = "DevelApp.Benchmarks --measure-issue181",
                protocol = $"ambiguous expr grammar; budgets {string.Join("/", Budgets)}; terms {string.Join("/", TokenCounts)}; warmup {WarmupReps} + reps {Reps}, median wall-clock; executor off (baseline) vs on (counting handler on expr)",
                environment = new
                {
                    os = RuntimeInformation.OSDescription,
                    runtime = RuntimeInformation.FrameworkDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    logicalProcessors = Environment.ProcessorCount
                },
                allParsesSucceeded = rows.All(r => r.BaselineSuccess && r.ExecutorSuccess),
                rows = rows.Select(r => new
                {
                    r.PathBudget, r.Terms,
                    r.BaselineMedianMs, r.ExecutorMedianMs, r.OverheadPct,
                    r.HandlerCalls, r.CommittedPaths, r.QuarantinedPaths, r.CommittedProducts
                })
            };
            File.WriteAllText(Path.Combine(outDir, "issue-181-summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }) + "\n");

            var md = new StringBuilder();
            md.AppendLine("# Path-local semantic executor overhead (engine #181, Minotaur #246 Track GLR-2)");
            md.AppendLine();
            md.AppendLine($"- OS: {RuntimeInformation.OSDescription}");
            md.AppendLine($"- Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors");
            md.AppendLine("- Protocol: ambiguous `<expr> ::= <expr> '+' <expr> | <expr> ::= <NUMBER>` grammar, deterministic inputs of 100/200/400 terms;");
            md.AppendLine($"  pinned PathBudget {string.Join("/", Budgets)}; warmup {WarmupReps} + reps {Reps}, median wall-clock per parse;");
            md.AppendLine("  baseline = executor off (legacy global action), executor-on = counting `IPathLocalSemanticHandler` on `expr`.");
            md.AppendLine("- Honest scope: single GitHub-hosted runner, in-process Stopwatch timing, medians over 5 reps; not a cross-machine study.");
            md.AppendLine();
            md.AppendLine("| PathBudget | Terms | Baseline ms | Executor ms | Overhead % | Handler calls | Committed paths | Quarantined | Products |");
            md.AppendLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var r in rows)
            {
                md.AppendLine($"| {r.PathBudget} | {r.Terms} | {r.BaselineMedianMs:F3} | {r.ExecutorMedianMs:F3} | {r.OverheadPct:F2} | {r.HandlerCalls} | {r.CommittedPaths} | {r.QuarantinedPaths} | {r.CommittedProducts} |");
            }
            File.WriteAllText(Path.Combine(outDir, "RESULTS.md"), md.ToString());

            Console.WriteLine($"issue-181 measurement: {rows.Count} rows written to {outDir}; allParsesSucceeded={summary.allParsesSucceeded}");
            return summary.allParsesSucceeded ? 0 : 2;
        }
    }
}
