using System;
using System.Collections.Generic;
using System.Linq;
using DevelApp.StepLexer;
using DevelApp.StepParser;
using Xunit;

namespace DevelApp.StepParser.Tests
{
    /// <summary>
    /// Tests for the path-local semantic executor, USN type and pluggable
    /// handler contract (Minotaur #246 Track GLR, engine issue #181):
    /// pack-after-completion discipline and quarantine semantics.
    /// </summary>
    public class PathLocalSemanticExecutorTests
    {
        private sealed class FakeHandler : IPathLocalSemanticHandler
        {
            private readonly string _claimedRule;
            private readonly Func<PathSemanticContext, object?>? _product;
            private readonly Exception? _throw;

            public FakeHandler(string claimedRule, Func<PathSemanticContext, object?>? product = null, Exception? throwEx = null)
            {
                _claimedRule = claimedRule;
                _product = product;
                _throw = throwEx;
            }

            public int Calls;

            public string Name => "fake";
            public bool CanHandle(string ruleName) => ruleName == _claimedRule;
            public string? Validate(string ruleName) => CanHandle(ruleName) ? null : "not my rule";

            public object? ExecuteReduction(PathSemanticContext context)
            {
                Calls++;
                if (_throw != null) throw _throw;
                return _product != null ? _product(context) : $"product:{context.RuleName}:path{context.PathId}";
            }
        }

        private static GraphNodeRef MakeRef(uint offset, string name) =>
            new GraphNodeRef(offset, (ushort)(offset + 1), 100, name, "v" + offset,
                new CodeLocation("test.step", 1, (int)offset, 1, (int)offset));

        private static ProductionRule MakeRule(string name) =>
            new ProductionRule(name, new List<string> { "a", "b" });

        [Fact]
        public void ExecuteReduction_DispatchesToHandler_ProductStaysPathLocalUntilCompletion()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("expr") }, pack);
            var path = new ParserPath(7);

            var usn = exec.ExecuteReduction(path, MakeRule("expr"), MakeRef(1, "expr"), new[] { MakeRef(2, "a") });

            Assert.NotNull(usn);
            Assert.Equal(UsnStatus.Pending, usn!.Status);
            Assert.Equal(7, usn.PathId);
            Assert.Equal("expr", usn.RuleName);
            // Path-local: nothing in the shared pack yet.
            Assert.Empty(pack.Products);
            Assert.False(pack.IsCommitted(7));
            Assert.Single(exec.UsnsForPath(7));
        }

        [Fact]
        public void CompletePath_CommitsProductsToPack_AndResolvesUsns()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("expr") }, pack);
            var path = new ParserPath(3);

            var usn = exec.ExecuteReduction(path, MakeRule("expr"), MakeRef(1, "expr"), Array.Empty<GraphNodeRef>());

            exec.CompletePath(path);

            Assert.True(pack.IsCommitted(3));
            Assert.Single(pack.Products);
            Assert.Equal(usn!.Value, pack.Products[usn.ProductKey]);
            Assert.Equal(UsnStatus.Resolved, usn.Status);
            Assert.False(exec.HasLiveState(3));
        }

        [Fact]
        public void QuarantinePath_DiscardsProducts_PackUnchanged_UsnsQuarantined()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("expr") }, pack);
            var path = new ParserPath(9);

            var usn = exec.ExecuteReduction(path, MakeRule("expr"), MakeRef(1, "expr"), Array.Empty<GraphNodeRef>());

            exec.QuarantinePath(path, "pruned: active-path budget");

            Assert.Empty(pack.Products);
            Assert.False(pack.IsCommitted(9));
            Assert.True(pack.IsQuarantined(9));
            Assert.Equal("pruned: active-path budget", pack.QuarantinedPathIds[9]);
            Assert.Equal(UsnStatus.Quarantined, usn!.Status);
            Assert.Equal("pruned: active-path budget", usn.QuarantineReason);
        }

        [Fact]
        public void ExecuteReduction_NoHandlerClaimsRule_ReturnsNullForLegacyFallback()
        {
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("other") });
            var path = new ParserPath(1);

            var usn = exec.ExecuteReduction(path, MakeRule("expr"), MakeRef(1, "expr"), Array.Empty<GraphNodeRef>());

            Assert.Null(usn);
            Assert.False(exec.HasLiveState(1));
        }

        [Fact]
        public void ExecuteReduction_HandlerThrows_QuarantinesWholePath()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(
                new[] { new FakeHandler("expr", throwEx: new InvalidOperationException("boom")) }, pack);
            var path = new ParserPath(5);

            var usn = exec.ExecuteReduction(path, MakeRule("expr"), MakeRef(1, "expr"), Array.Empty<GraphNodeRef>());

            Assert.NotNull(usn);
            Assert.Equal(UsnStatus.Quarantined, usn!.Status);
            Assert.Contains("boom", usn.QuarantineReason);
            Assert.True(pack.IsQuarantined(5));
            Assert.Empty(pack.Products);
            Assert.False(exec.HasLiveState(5));
        }

        [Fact]
        public void TwoPaths_SameHandler_OnlyCompletedPathEntersPack()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("expr") }, pack);
            var winner = new ParserPath(1);
            var loser = new ParserPath(2);

            var usnW = exec.ExecuteReduction(winner, MakeRule("expr"), MakeRef(1, "expr"), Array.Empty<GraphNodeRef>());
            var usnL = exec.ExecuteReduction(loser, MakeRule("expr"), MakeRef(2, "expr"), Array.Empty<GraphNodeRef>());

            exec.CompletePath(winner);
            exec.QuarantinePath(loser, "completed but not selected as best parse");

            Assert.Single(pack.Products);
            Assert.Equal(usnW!.Value, pack.Products[usnW.ProductKey]);
            Assert.True(pack.IsCommitted(1));
            Assert.True(pack.IsQuarantined(2));
            Assert.Equal(UsnStatus.Resolved, usnW.Status);
            Assert.Equal(UsnStatus.Quarantined, usnL!.Status);
        }

        [Fact]
        public void PruneToPathBudget_QuarantinesEvictedPaths()
        {
            var pack = new SemanticProductPack();
            var exec = new PathLocalSemanticExecutor(new[] { new FakeHandler("expr") }, pack);
            var parser = new StepParser { PathBudget = 2, PathLocalSemantics = exec };

            var paths = new List<ParserPath>();
            for (int i = 0; i < 5; i++)
            {
                var p = new ParserPath(i) { TokenPosition = 10, Score = 1.0f + i * 0.1f, IsValid = true };
                paths.Add(p);
                // Give each path live semantic state.
                exec.ExecuteReduction(p, MakeRule("expr"), MakeRef((uint)(i + 1), "expr"), Array.Empty<GraphNodeRef>());
            }

            parser.PruneToPathBudget(paths);

            Assert.Equal(2, paths.Count);
            // 3 evicted paths quarantined, none committed, pack empty.
            Assert.Equal(3, pack.QuarantinedPathIds.Count);
            Assert.Empty(pack.CommittedPathIds);
            Assert.Empty(pack.Products);
            foreach (var kv in pack.QuarantinedPathIds)
            {
                Assert.Equal("pruned: active-path budget", kv.Value);
            }
        }

        [Fact]
        public void EndToEnd_ParseWithPathLocalSemantics_CommitsWinningPathProducts()
        {
            const string grammar = "Grammar: PathLocalMini\n" +
                                   "<start> ::= <word> <word>\n" +
                                   "<word> ::= /[a-z]+/\n" +
                                   "<ws> ::= /[ \\t\\r\\n]+/ => { skip }\n";
            using var engine = new StepParserEngine();
            engine.LoadGrammarFromContent(grammar);

            var pack = new SemanticProductPack();
            // <word> is a token rule (terminals shift, they do not reduce), so
            // the only production reduction here is start ::= word word. The
            // loader strips the angle brackets, so ProductionRule.Name is "start".
            var handler = new FakeHandler("start", ctx => $"start@{ctx.PathId}:{ctx.Children.Count}");
            var exec = new PathLocalSemanticExecutor(new IPathLocalSemanticHandler[] { handler }, pack);
            engine.InternalParser.PathLocalSemantics = exec;

            var result = engine.Parse("ab cd", "test.txt");

            Assert.True(result.Success, string.Join("; ", result.Errors));
            // The reduction hook fired for <start>.
            Assert.True(handler.Calls >= 1, $"handler never called; calls={handler.Calls}");
            // Pack-after-completion: exactly one path committed, the start
            // reduction's product is in the pack with its two children.
            Assert.Single(pack.CommittedPathIds);
            Assert.NotEmpty(pack.Products);
            Assert.All(pack.Products.Keys, k => Assert.StartsWith("start#", k));
            Assert.Contains(pack.Products.Values, v => (string)v! == $"start@{pack.CommittedPathIds[0]}:2");
        }

        [Fact]
        public void EndToEnd_PathLocalSemanticsOffByDefault_LegacyBehaviorUnchanged()
        {
            const string grammar = "Grammar: PathLocalMini2\n" +
                                   "<start> ::= <word> <word>\n" +
                                   "<word> ::= /[a-z]+/\n" +
                                   "<ws> ::= /[ \\t\\r\\n]+/ => { skip }\n";
            using var engine = new StepParserEngine();
            engine.LoadGrammarFromContent(grammar);

            Assert.Null(engine.InternalParser.PathLocalSemantics);
            var result = engine.Parse("ab cd", "test.txt");
            Assert.True(result.Success, string.Join("; ", result.Errors));
        }
    }
}
