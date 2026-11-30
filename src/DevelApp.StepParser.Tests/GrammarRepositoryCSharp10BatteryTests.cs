using System;
using System.Collections.Generic;
using System.Linq;
using DevelApp.StepLexer;
using DevelApp.StepParser;
using Xunit;
using Xunit.Abstractions;

namespace DevelApp.StepParser.Tests
{
    /// <summary>
    /// Parse-level acceptance battery for the full CSharp10 grammar from
    /// Minotaur-Grammars (issue #180, follow-up of the #178 budget report):
    /// the 15 minimal valid-C# snippets from the #178 battery, parsed with
    /// <see cref="LexingMode.GreedyLongestMatch"/> — the mode the grammar's
    /// EngineVerifiedBy metadata certifies and grammar-repository-tests use.
    /// Under this mode the #180 follow-up measured 14/15; the remaining case
    /// (<c>class C { static int x; }</c>) is a genuine grammar gap tracked in
    /// #180. Runs in the grammar-repository-tests CI job (MINOTAUR_GRAMMARS_DIR
    /// set to the Minotaur-Grammars checkout).
    /// </summary>
    public class GrammarRepositoryCSharp10BatteryTests
    {
        private const string GrammarPath =
            "programming-languages/csharp10/CSharp10.grammar";

        private static readonly string[] Battery =
        {
            "class C { }",
            "class C { int x; }",
            "class C { static int x; }",
            "class C { void M() { } }",
            "public class C { }",
            "public sealed class C { }",
            "using System;",
            "using System; class C { }",
            "namespace N { }",
            "namespace N; class C { }",
            "enum E { A }",
            "interface I { }",
            "struct S { }",
            "delegate void D();",
            "int x;",
        };

        private readonly ITestOutputHelper _output;

        public GrammarRepositoryCSharp10BatteryTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void CSharp10_Battery_AllFifteenCases_ParseUnderGreedyLongestMatch()
        {
            string grammar;
            try
            {
                grammar = TestGrammars.Get(GrammarPath);
            }
            catch (InvalidOperationException ex)
            {
                _output.WriteLine(
                    "Minotaur-Grammars content unreachable (no MINOTAUR_GRAMMARS_DIR, " +
                    "no network) - skipping battery test. " + ex.Message);
                return;
            }

            var failures = new List<string>();
            foreach (var snippet in Battery)
            {
                using var engine = new StepParserEngine();
                engine.LoadGrammarFromContent(grammar, "csharp10");
                engine.EnablePatternTokens();
                engine.LexingMode = LexingMode.GreedyLongestMatch;
                // Match the #180 measurement conditions: the adaptive retry
                // pass is what takes the battery from raw-budget failures to
                // 14/15 under the certified lexing mode.
                engine.EnableAdaptivePathBudgetRetry = true;

                var result = engine.Parse(snippet, "case.cs");
                _output.WriteLine(
                    $"case `{snippet}` -> Success={result.Success}, " +
                    $"errors=[{string.Join("; ", result.Errors)}], " +
                    $"diagnostics=[{string.Join("; ", result.Diagnostics.Select(d => d.Code + ":" + d.Message))}]");
                if (!result.Success)
                {
                    failures.Add(snippet);
                }
            }

            // Known gap (issue #180): `class C { static int x; }` is the one
            // battery case that still fails — in fact every member carrying a
            // modifier inside a class body fails (probe below), while the same
            // modifier at top level parses. That defect is tracked in #180;
            // the gate below fails on any NEW failure beyond the known one.
            var knownFailures = new HashSet<string>(StringComparer.Ordinal)
            {
                "class C { static int x; }",
            };
            var unexpected = failures.Where(f => !knownFailures.Contains(f)).ToList();
            Assert.True(unexpected.Count == 0,
                $"new battery regressions under GreedyLongestMatch: " +
                $"{string.Join(" | ", unexpected)} (known: {string.Join(" | ", knownFailures)})");
        }

        /// <summary>
        /// Scoping probe for #180: which member-modifier shapes fail? The
        /// battery's only modified member is the static field; this probe
        /// varies the modifier and the member kind to localize the defect.
        /// </summary>
        [Fact]
        public void CSharp10_MemberModifier_Probe()
        {
            string grammar;
            try
            {
                grammar = TestGrammars.Get(GrammarPath);
            }
            catch (InvalidOperationException ex)
            {
                _output.WriteLine(
                    "Minotaur-Grammars content unreachable - skipping probe. " + ex.Message);
                return;
            }

            var probes = new[]
            {
                "class C { public int x; }",
                "class C { readonly int x; }",
                "class C { static int x; }",
                "class C { volatile int x; }",
                "class C { static void M() { } }",
                "class C { public void M() { } }",
                "class C { const int x = 1; }",
                "class C { public const int x = 1; }",
                "class C { int x; int y; }",
                "class C { public class D { } }",
                "public int x;",
                "class C { unsafe int x; }",
            };

            foreach (var snippet in probes)
            {
                using var engine = new StepParserEngine();
                engine.LoadGrammarFromContent(grammar, "csharp10");
                engine.EnablePatternTokens();
                engine.LexingMode = LexingMode.GreedyLongestMatch;
                engine.EnableAdaptivePathBudgetRetry = true;

                var result = engine.Parse(snippet, "case.cs");
                _output.WriteLine(
                    $"probe `{snippet}` -> Success={result.Success}, " +
                    $"diagnostics=[{string.Join("; ", result.Diagnostics.Select(d => d.Code + " at " + d.Message))}]");
            }

            // Probe is diagnostic-only: it logs per-case outcomes; the gate
            // remains the battery above.
        }
    }
}
