using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DevelApp.StepLexer;
using CognitiveGraph.Accessors;

namespace DevelApp.StepParser
{
    /// <summary>
    /// Lifecycle of an <see cref="UnderspecifiedSemanticNode"/> (USN): a semantic
    /// product minted by a reduction while its parse path is still ambiguous.
    /// <list type="bullet">
    /// <item><see cref="Pending"/> — the path is still live; the product is
    /// path-local and has not entered the shared pack.</item>
    /// <item><see cref="Resolved"/> — the path completed and won selection;
    /// its products were committed to the pack (pack-after-completion).</item>
    /// <item><see cref="Quarantined"/> — the path was pruned, merged away, lost
    /// selection, or its handler failed; its products were discarded and never
    /// entered the pack (quarantine semantics).</item>
    /// </list>
    /// </summary>
    public enum UsnStatus
    {
        /// <summary>The path is still live; the product is path-local and not in the pack.</summary>
        Pending,

        /// <summary>The path completed and won selection; products committed, USN resolved.</summary>
        Resolved,

        /// <summary>The path was pruned/merged/lost or its handler failed; product discarded.</summary>
        Quarantined
    }

    /// <summary>
    /// Underspecified semantic node (USN): a placeholder for a semantic product
    /// produced by a GLR reduction whose parse path is still ambiguous. The USN
    /// resolves to the product's value when the path completes and is selected,
    /// and is quarantined when the path is discarded, so ambiguous sibling
    /// paths can never leak products into the shared pack
    /// (Minotaur #246, Track GLR; engine issue #181).
    /// </summary>
    public sealed class UnderspecifiedSemanticNode
    {
        private static int _nextId;

        /// <summary>Unique id of this USN.</summary>
        public int Id { get; }

        /// <summary>Id of the parse path that minted this USN.</summary>
        public int PathId { get; }

        /// <summary>Name of the production rule whose reduction minted this USN.</summary>
        public string RuleName { get; }

        /// <summary>Product key within the path (rule name plus per-path index).</summary>
        public string ProductKey { get; }

        /// <summary>Current lifecycle status.</summary>
        public UsnStatus Status { get; private set; }

        /// <summary>The semantic product value once resolved; null while pending.</summary>
        public object? Value { get; private set; }

        /// <summary>Why the USN was quarantined; null unless <see cref="Status"/> is <see cref="UsnStatus.Quarantined"/>.</summary>
        public string? QuarantineReason { get; private set; }

        internal UnderspecifiedSemanticNode(int pathId, string ruleName, string productKey, object? value)
        {
            Id = ++_nextId;
            PathId = pathId;
            RuleName = ruleName;
            ProductKey = productKey;
            Value = value;
            Status = UsnStatus.Pending;
        }

        /// <summary>Mark the USN resolved with its final product value (path completed and was selected).</summary>
        internal void Resolve(object? value)
        {
            Value = value;
            Status = UsnStatus.Resolved;
        }

        /// <summary>Mark the USN quarantined; the product is discarded with the path.</summary>
        internal void Quarantine(string reason)
        {
            Status = UsnStatus.Quarantined;
            QuarantineReason = reason;
        }

        /// <inheritdoc/>
        public override string ToString() => $"USN#{Id} path={PathId} rule={RuleName} status={Status}";
    }

    /// <summary>
    /// Path-local context handed to an <see cref="IPathLocalSemanticHandler"/>
    /// when a production rule reduces on a specific parse path. Unlike the
    /// legacy global <see cref="ActionContext"/>, everything here is scoped to
    /// one path: products minted from this context stay path-local until the
    /// path completes.
    /// </summary>
    public sealed class PathSemanticContext
    {
        /// <summary>Id of the parse path this reduction runs on.</summary>
        public int PathId { get; init; }

        /// <summary>Name of the production rule being reduced.</summary>
        public string RuleName { get; init; } = string.Empty;

        /// <summary>The newly created node for the reduction's left-hand side.</summary>
        public GraphNodeRef NewNode { get; init; }

        /// <summary>The matched child nodes ($1..$n), in RHS order.</summary>
        public IReadOnlyList<GraphNodeRef> Children { get; init; } = Array.Empty<GraphNodeRef>();

        /// <summary>Source location of the matched span.</summary>
        public ICodeLocation Location { get; init; } = new CodeLocation();

        /// <summary>Per-path property bag for passing data between reductions of the same path.</summary>
        public Dictionary<string, object> Properties { get; } = new();

        /// <summary>Cancellation token for long-running handlers.</summary>
        public CancellationToken CancellationToken { get; init; }
    }

    /// <summary>
    /// Pluggable handler contract for path-local semantic execution. A grammar
    /// pack registers one or more handlers; the executor picks the first handler
    /// whose <see cref="CanHandle"/> claims the rule. Returning null from
    /// <see cref="ExecuteReduction"/> means "not handled" and the executor
    /// falls back to the legacy global <see cref="ProductionRule.SemanticAction"/>.
    /// </summary>
    public interface IPathLocalSemanticHandler
    {
        /// <summary>Handler name (e.g. "csharp10_pack").</summary>
        string Name { get; }

        /// <summary>Whether this handler claims reductions of the given rule.</summary>
        bool CanHandle(string ruleName);

        /// <summary>
        /// Execute the reduction for the given path-local context and return
        /// the semantic product, or null to fall back to the legacy global action.
        /// Throwing quarantines the whole path (quarantine semantics).
        /// </summary>
        object? ExecuteReduction(PathSemanticContext context);

        /// <summary>Validate that this handler can execute the rule; error message or null.</summary>
        string? Validate(string ruleName);
    }

    /// <summary>
    /// The shared semantic product pack. Products enter the pack only via
    /// <see cref="Commit"/> — called when a parse path completes and is
    /// selected (pack-after-completion discipline) — and never via
    /// <see cref="Quarantine"/>, which records the discard so quarantined
    /// paths stay auditable. Thread-safe.
    /// </summary>
    public sealed class SemanticProductPack
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, object?> _products = new();
        private readonly List<int> _committedPathIds = new();
        private readonly Dictionary<int, string> _quarantined = new();

        /// <summary>Read-only view of the committed products (key → product value).</summary>
        public IReadOnlyDictionary<string, object?> Products
        {
            get { lock (_gate) { return new Dictionary<string, object?>(_products); } }
        }

        /// <summary>Path ids whose products were committed (pack-after-completion).</summary>
        public IReadOnlyList<int> CommittedPathIds
        {
            get { lock (_gate) { return _committedPathIds.ToList(); } }
        }

        /// <summary>Path ids that were quarantined, with reasons.</summary>
        public IReadOnlyDictionary<int, string> QuarantinedPathIds
        {
            get { lock (_gate) { return new Dictionary<int, string>(_quarantined); } }
        }

        /// <summary>Commit a completed path's products into the shared pack.</summary>
        public void Commit(int pathId, IReadOnlyDictionary<string, object?> products)
        {
            lock (_gate)
            {
                foreach (var kv in products)
                {
                    _products[kv.Key] = kv.Value;
                }
                if (!_committedPathIds.Contains(pathId))
                {
                    _committedPathIds.Add(pathId);
                }
                _quarantined.Remove(pathId);
            }
        }

        /// <summary>Record that a path was discarded; none of its products enter the pack.</summary>
        public void Quarantine(int pathId, string reason)
        {
            lock (_gate)
            {
                _quarantined[pathId] = reason;
            }
        }

        /// <summary>Whether the given path's products were committed.</summary>
        public bool IsCommitted(int pathId)
        {
            lock (_gate) { return _committedPathIds.Contains(pathId); }
        }

        /// <summary>Whether the given path was quarantined.</summary>
        public bool IsQuarantined(int pathId)
        {
            lock (_gate) { return _quarantined.ContainsKey(pathId); }
        }
    }

    /// <summary>
    /// Per-path semantic state held by the <see cref="PathLocalSemanticExecutor"/>:
    /// the path-local products and USNs minted while the path is live.
    /// </summary>
    internal sealed class PathSemanticState
    {
        public readonly Dictionary<string, object?> Products = new();
        public readonly List<UnderspecifiedSemanticNode> Usns = new();
        public readonly Dictionary<string, object> Properties = new();
    }

    /// <summary>
    /// Path-local semantic executor (Minotaur #246 Track GLR, engine #181).
    /// Routes GLR reductions through pluggable <see cref="IPathLocalSemanticHandler"/>s
    /// per parse path: every reduction mints a Pending <see cref="UnderspecifiedSemanticNode"/>
    /// whose product stays path-local. When a path completes and is selected,
    /// <see cref="CompletePath"/> commits its products to the shared
    /// <see cref="SemanticProductPack"/> and resolves its USNs (pack-after-completion).
    /// When a path is pruned, merged away, loses selection, or its handler throws,
    /// <see cref="QuarantinePath"/> discards its products and quarantines its USNs,
    /// so nothing from a dead interpretation leaks into the pack.
    /// </summary>
    public sealed class PathLocalSemanticExecutor
    {
        private readonly List<IPathLocalSemanticHandler> _handlers;
        private readonly Dictionary<int, PathSemanticState> _states = new();

        /// <summary>The shared product pack this executor commits completed paths into.</summary>
        public SemanticProductPack Pack { get; }

        /// <summary>
        /// Initializes the executor with the handler dispatch list and the
        /// shared product pack (a fresh one is created when omitted).
        /// </summary>
        /// <param name="handlers">Handlers consulted in order per reduction.</param>
        /// <param name="pack">Shared pack for committed products; optional.</param>
        public PathLocalSemanticExecutor(IEnumerable<IPathLocalSemanticHandler> handlers, SemanticProductPack? pack = null)
        {
            _handlers = handlers?.ToList() ?? new List<IPathLocalSemanticHandler>();
            Pack = pack ?? new SemanticProductPack();
        }

        /// <summary>Registered handlers, in dispatch order.</summary>
        public IReadOnlyList<IPathLocalSemanticHandler> Handlers => _handlers;

        /// <summary>USNs minted for the given path (empty when the path has none or is finished).</summary>
        public IReadOnlyList<UnderspecifiedSemanticNode> UsnsForPath(int pathId)
        {
            lock (_states)
            {
                return _states.TryGetValue(pathId, out var s) ? s.Usns.ToList() : (IReadOnlyList<UnderspecifiedSemanticNode>)Array.Empty<UnderspecifiedSemanticNode>();
            }
        }

        /// <summary>Whether the given path currently has live path-local state.</summary>
        public bool HasLiveState(int pathId)
        {
            lock (_states) { return _states.ContainsKey(pathId); }
        }

        /// <summary>
        /// Execute a reduction path-locally: dispatch to the first handler claiming
        /// the rule, mint a Pending USN holding the product, and record the product
        /// in the path's state. Returns null when no handler claims the rule (the
        /// caller then falls back to the legacy global semantic action). When the
        /// handler throws, the whole path is quarantined and a Quarantined USN is
        /// returned.
        /// </summary>
        public UnderspecifiedSemanticNode? ExecuteReduction(
            ParserPath path,
            ProductionRule rule,
            GraphNodeRef newNode,
            IReadOnlyList<GraphNodeRef> children,
            ICodeLocation? location = null,
            CancellationToken cancellationToken = default)
        {
            var handler = _handlers.FirstOrDefault(h => h.CanHandle(rule.Name));
            if (handler == null)
            {
                return null; // no handler → legacy global action fallback
            }

            PathSemanticState? stateNullable;
            lock (_states)
            {
                if (!_states.TryGetValue(path.PathId, out stateNullable))
                {
                    stateNullable = new PathSemanticState();
                    _states[path.PathId] = stateNullable;
                }
            }
            var state = stateNullable!;

            object? product;
            try
            {
                var context = new PathSemanticContext
                {
                    PathId = path.PathId,
                    RuleName = rule.Name,
                    NewNode = newNode,
                    Children = children,
                    Location = location ?? new CodeLocation(),
                    CancellationToken = cancellationToken
                };
                foreach (var kv in state.Properties)
                {
                    context.Properties[kv.Key] = kv.Value;
                }

                product = handler.ExecuteReduction(context);

                // Share the context's property bag back into the path state so
                // later reductions on the same path see earlier writes.
                foreach (var kv in context.Properties)
                {
                    state.Properties[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                // Quarantine semantics: a failing handler taints the whole path.
                QuarantinePath(path, $"handler '{handler.Name}' threw on rule '{rule.Name}': {ex.Message}");
                var failed = new UnderspecifiedSemanticNode(path.PathId, rule.Name, rule.Name + "#failed", null);
                failed.Quarantine(ex.Message);
                return failed;
            }

            var key = rule.Name + "#" + state.Products.Count(p => p.Key.StartsWith(rule.Name + "#", StringComparison.Ordinal));
            var usn = new UnderspecifiedSemanticNode(path.PathId, rule.Name, key, product);
            lock (_states)
            {
                state.Products[key] = product;
                state.Usns.Add(usn);
            }
            return usn;
        }

        /// <summary>
        /// Complete a path: commit its path-local products into the shared pack
        /// (pack-after-completion) and resolve its USNs. The path is recorded as
        /// committed even when it minted no products. Idempotent.
        /// </summary>
        public void CompletePath(ParserPath path)
        {
            PathSemanticState? state = null;
            lock (_states)
            {
                if (_states.TryGetValue(path.PathId, out state))
                {
                    _states.Remove(path.PathId);
                }
            }

            Pack.Commit(path.PathId, state?.Products ?? new Dictionary<string, object?>());
            if (state != null)
            {
                foreach (var usn in state.Usns)
                {
                    usn.Resolve(usn.Value);
                }
            }
        }

        /// <summary>
        /// Quarantine a path: discard its path-local products (they never enter
        /// the pack) and mark its USNs quarantined. Idempotent.
        /// </summary>
        public void QuarantinePath(ParserPath path, string reason)
        {
            PathSemanticState? state;
            lock (_states)
            {
                if (!_states.TryGetValue(path.PathId, out state))
                {
                    Pack.Quarantine(path.PathId, reason);
                    return;
                }
                _states.Remove(path.PathId);
            }

            Pack.Quarantine(path.PathId, reason);
            foreach (var usn in state!.Usns)
            {
                usn.Quarantine(reason);
            }
        }
    }
}
