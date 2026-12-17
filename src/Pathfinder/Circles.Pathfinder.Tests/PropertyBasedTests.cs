using System.Globalization;
using Circles.Common;
using Circles.Common.Dto;
using Circles.Pathfinder.Edges;
using Circles.Pathfinder.Graphs;
using Nethermind.Int256;

namespace Circles.Pathfinder.Tests;

/// <summary>
/// Property-based / fuzzing tests for the pathfinder.
/// Uses randomized graph generation to verify invariants that must hold for ANY valid graph:
///   - Pathfinder never crashes on valid input
///   - Flow conservation at intermediate vertices
///   - All output flows are positive
///   - MaxFlow is non-negative and <= targetFlow
///   - ValidateMintEdgeOrdering passes on sorted output
///   - Quantized output sums to exact quantum multiples
/// </summary>
[TestFixture, Parallelizable]
public class PropertyBasedTests
{
    private const long DefaultBalance = 1_000_000L; // 1 CRC truncated
    private const long HighBalance = 100_000_000L; // 100 CRC truncated
    private const long InvitationQuanta = 96_000_000L; // 96 CRC

    #region Graph Builder Helper

    /// <summary>
    /// Builds a synthetic CapacityGraph with the token pool model used by GraphFactory.
    /// Pattern: Holder → TokenPool(token) → Receiver (where receiver trusts token owner).
    /// </summary>
    internal static CapacityGraph BuildSyntheticGraph(
        int avatarCount,
        int groupCount,
        long balance,
        Random rng,
        double trustDensity = 0.3,
        bool withRouter = true,
        bool withConsent = false,
        double consentRate = 0.5,
        double routerTrustDensity = 1.0)
    {
        var graph = new CapacityGraph();
        var avatars = new List<int>(avatarCount);
        var groups = new List<int>(groupCount);
        var trustLookup = new Dictionary<int, HashSet<int>>();

        // Create avatar addresses with unique hex-valid prefix to avoid test interference.
        // Using 'ee' prefix + 4 random hex chars = 6 chars after 0x, plus 34-digit decimal
        // padding (0-9 are valid hex). Total = 2 + 6 + 34 = 42 chars per address.
        string prefix = $"0xee{rng.Next(0x1000, 0xFFFF):x4}";

        for (int i = 0; i < avatarCount; i++)
        {
            int id = AddressIdPool.IdOf($"{prefix}{i:d34}");
            graph.AddAvatar(id);
            graph.RegisteredAvatarIds.Add(id);
            avatars.Add(id);
        }

        // Create groups (use 'a' prefix — valid hex)
        for (int g = 0; g < groupCount; g++)
        {
            int id = AddressIdPool.IdOf($"{prefix}a{g:d33}");
            graph.AddGroup(id);
            graph.RegisteredAvatarIds.Add(id);
            groups.Add(id);
        }

        // Router (use 'b' prefix — valid hex)
        if (withRouter)
        {
            int routerId = AddressIdPool.IdOf($"{prefix}b{0:d33}");
            graph.SetRouter(routerId);
            graph.RegisteredAvatarIds.Add(routerId);
        }

        // Build trust relationships: each avatar trusts some other avatars' tokens
        // In Circles, "A trusts B" means A accepts B's personal token
        for (int i = 0; i < avatarCount; i++)
        {
            var trustedSet = new HashSet<int>();
            // Self-trust (everyone trusts their own token)
            trustedSet.Add(avatars[i]);

            for (int j = 0; j < avatarCount; j++)
            {
                if (i == j) continue;
                if (rng.NextDouble() < trustDensity)
                {
                    trustedSet.Add(avatars[j]);
                }
            }

            // Trust some group tokens
            foreach (var grp in groups)
            {
                if (rng.NextDouble() < trustDensity)
                {
                    trustedSet.Add(grp);
                }
            }

            trustLookup[avatars[i]] = trustedSet;
        }

        // Groups trust some avatar tokens (for collateral)
        foreach (var grp in groups)
        {
            var groupTrusts = new HashSet<int>();
            foreach (var avatar in avatars)
            {
                if (rng.NextDouble() < trustDensity)
                {
                    groupTrusts.Add(avatar);
                }
            }

            if (groupTrusts.Count > 0)
            {
                graph.GroupTrustedTokens[grp] = groupTrusts;
                trustLookup[grp] = groupTrusts;
            }
        }

        // Router trusts a subset of group-trusted tokens (controlled by routerTrustDensity).
        // At density=1.0 all group collateral edges pass; at <1.0 some are filtered,
        // exercising the routerFilteredCount code path in GraphFactory.AddTokenPoolOutEdges.
        if (withRouter && graph.RouterNode.HasValue)
        {
            var routerTrusts = new HashSet<int>();
            foreach (var grp in groups)
            {
                if (graph.GroupTrustedTokens.TryGetValue(grp, out var gTrusts))
                {
                    foreach (var token in gTrusts)
                    {
                        if (rng.NextDouble() < routerTrustDensity)
                            routerTrusts.Add(token);
                    }
                }
            }

            if (routerTrusts.Count > 0)
                trustLookup[graph.RouterNode.Value] = routerTrusts;
        }

        graph.TrustLookup = trustLookup;

        // Each avatar holds their own personal token (balance)
        foreach (var avatar in avatars)
        {
            int tokenId = avatar; // personal token = avatar address
            graph.AddTokenNode(tokenId);
            int pool = AddressIdPool.TokenPoolIdOf(tokenId);

            // Holder → TokenPool: capacity = balance
            graph.AddCapacityEdge(avatar, pool, tokenId, balance);
        }

        // TokenPool → Receiver edges (trust-gated, capacity = MaxValue)
        foreach (var (truster, trustedTokens) in trustLookup)
        {
            if (graph.IsRouter(truster)) continue;

            foreach (var token in trustedTokens)
            {
                int pool = AddressIdPool.TokenPoolIdOf(token);
                if (!graph.Nodes.ContainsKey(pool)) continue;
                graph.AddCapacityEdge(pool, truster, token, long.MaxValue);
            }
        }

        // Group minting edges: Group → Avatar with group's token
        foreach (var grp in groups)
        {
            int groupToken = grp;
            foreach (var (truster, trustedTokens) in trustLookup)
            {
                if (graph.IsGroup(truster) || graph.IsRouter(truster)) continue;
                if (trustedTokens.Contains(groupToken))
                {
                    graph.AddCapacityEdge(grp, truster, groupToken, long.MaxValue);
                }
            }

            // Groups receive tokens they trust (collateral)
            if (graph.GroupTrustedTokens.TryGetValue(grp, out var gTrusts))
            {
                foreach (var token in gTrusts)
                {
                    int pool = AddressIdPool.TokenPoolIdOf(token);
                    if (!graph.Nodes.ContainsKey(pool)) continue;
                    graph.AddCapacityEdge(pool, grp, token, long.MaxValue);
                }
            }
        }

        // Consented flow
        if (withConsent)
        {
            foreach (var avatar in avatars)
            {
                if (rng.NextDouble() < consentRate)
                {
                    graph.ConsentedAvatars.Add(avatar);
                }
            }
        }

        return graph;
    }

    internal static (int source, int sink) PickSourceSink(CapacityGraph graph, Random rng)
    {
        var avatars = graph.AvatarNodes.Keys
            .Where(a => !graph.IsGroup(a) && !graph.IsRouter(a))
            .ToList();

        if (avatars.Count < 2)
            throw new InvalidOperationException("Need at least 2 non-group, non-router avatars");

        int srcIdx = rng.Next(avatars.Count);
        int sinkIdx;
        do { sinkIdx = rng.Next(avatars.Count); } while (sinkIdx == srcIdx);

        return (avatars[srcIdx], avatars[sinkIdx]);
    }

    #endregion

    #region Invariant Checkers

    private static void AssertFlowConservation(List<TransferPathStep> steps, string source, string sink)
    {
        var src = source.ToLowerInvariant();
        var snk = sink.ToLowerInvariant();
        var netFlow = new Dictionary<string, System.Numerics.BigInteger>();

        foreach (var step in steps)
        {
            var from = step.From!.ToLowerInvariant();
            var to = step.To!.ToLowerInvariant();

            // Skip self-loops (aggregation edges)
            if (from == to) continue;

            var flow = System.Numerics.BigInteger.Parse(step.Value!);
            netFlow.TryGetValue(from, out var fromNet);
            netFlow[from] = fromNet - flow;
            netFlow.TryGetValue(to, out var toNet);
            netFlow[to] = toNet + flow;
        }

        foreach (var (vertex, net) in netFlow)
        {
            if (vertex == src || vertex == snk) continue;
            // Router is a pass-through — net flow should be zero
            Assert.That(net, Is.EqualTo(System.Numerics.BigInteger.Zero),
                $"Flow conservation violated at {vertex[..Math.Min(10, vertex.Length)]}...: net={net}");
        }
    }

    private static void AssertAllFlowsPositive(List<TransferPathStep> steps)
    {
        foreach (var step in steps)
        {
            var flow = System.Numerics.BigInteger.Parse(step.Value!);
            Assert.That(flow, Is.GreaterThan(System.Numerics.BigInteger.Zero),
                $"Output contains non-positive flow: {step.From} → {step.To} = {flow}");
        }
    }

    private static void AssertMaxFlowBounded(string maxFlowStr, UInt256 target)
    {
        var maxFlow = UInt256.Parse(maxFlowStr);
        Assert.That(maxFlow, Is.LessThanOrEqualTo(target),
            $"MaxFlow {maxFlow} exceeds target {target}");
    }

    #endregion

    #region Property: Never Crash

    /// <summary>
    /// Random graphs with varying sizes should never cause the pathfinder to crash.
    /// </summary>
    [Test]
    [Repeat(20)]
    public void RandomGraph_NeverCrashes()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 42);
        int avatars = rng.Next(3, 15);
        int groups = rng.Next(0, 3);
        double density = rng.NextDouble() * 0.6 + 0.1; // 0.1 to 0.7

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: density, withRouter: groups > 0);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };

        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        Assert.DoesNotThrow(() =>
        {
            pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }, $"Crashed with avatars={avatars}, groups={groups}, density={density:F2}");
    }

    /// <summary>
    /// Empty graph (no edges) returns zero flow gracefully.
    /// No edges → solver returns empty → pathfinder returns zero flow.
    /// </summary>
    [Test]
    public void MinimalGraph_TwoAvatars_NoTrust_ReturnsZeroFlow()
    {
        var graph = new CapacityGraph();
        int a = AddressIdPool.IdOf("0xfzmin1" + new string('0', 34));
        int b = AddressIdPool.IdOf("0xfzmin2" + new string('0', 34));
        graph.AddAvatar(a);
        graph.AddAvatar(b);
        graph.TrustLookup = new Dictionary<int, HashSet<int>>();

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(a),
            Sink = AddressIdPool.StringOf(b),
        };

        // No edges → solver returns empty → zero flow response
        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, UInt256.One);
        Assert.That(result.MaxFlow, Is.EqualTo("0"), "No-edge graph should return zero flow");
        Assert.That(result.Transfers, Is.Empty, "No-edge graph should return empty transfers");
    }

    #endregion

    #region Property: Flow Conservation

    /// <summary>
    /// For any random graph producing a path, flow must be conserved at intermediate vertices.
    /// </summary>
    [Test]
    [Repeat(20)]
    public void RandomGraph_FlowConservation_Holds()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 100);
        int avatars = rng.Next(4, 12);

        var graph = BuildSyntheticGraph(avatars, 0, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: false);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
            AssertMaxFlowBounded(result.MaxFlow, target);
        }
    }

    /// <summary>
    /// Flow conservation with groups (router inserts Avatar→Router→Group).
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_WithGroups_FlowConservation_Holds()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 200);
        int avatars = rng.Next(4, 10);
        int groups = rng.Next(1, 3);

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: 0.5, withRouter: true);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
        }
    }

    /// <summary>
    /// Two holders of one token deposit it into one group: the response must
    /// carry a single Router→Group edge for that token. Before the fix, the
    /// Router split emitted it once per holder (HubContractValidator
    /// NoDuplicateEdges, seen in production responses). Random graphs above
    /// never build this shape: each avatar holds only its own token there.
    /// </summary>
    [Test]
    public void TwoHoldersOfOneToken_DepositIntoOneGroup_NoDuplicateEdges()
    {
        // S pays K. K accepts only group G's token; G accepts only token C as
        // collateral. A and B each hold C and accept S's token, so the flow is
        // S→A and S→B (token S), A→G and B→G (token C), G→K (token G).
        const string p = "0xee7d01";
        int s = AddressIdPool.IdOf($"{p}{0:d34}");
        int a = AddressIdPool.IdOf($"{p}{1:d34}");
        int b = AddressIdPool.IdOf($"{p}{2:d34}");
        int c = AddressIdPool.IdOf($"{p}{3:d34}");
        int k = AddressIdPool.IdOf($"{p}{4:d34}");
        int g = AddressIdPool.IdOf($"{p}a{0:d33}");
        int r = AddressIdPool.IdOf($"{p}b{0:d33}");

        var graph = new CapacityGraph();
        foreach (var avatar in new[] { s, a, b, c, k })
        {
            graph.AddAvatar(avatar);
            graph.RegisteredAvatarIds.Add(avatar);
        }
        graph.AddGroup(g);
        graph.RegisteredAvatarIds.Add(g);
        graph.SetRouter(r);
        graph.RegisteredAvatarIds.Add(r);

        graph.GroupTrustedTokens[g] = new HashSet<int> { c };
        graph.TrustLookup = new Dictionary<int, HashSet<int>>
        {
            [s] = new() { s },
            [a] = new() { a, s },
            [b] = new() { b, s },
            [c] = new() { c },
            [k] = new() { k, g },
            [g] = new() { c },
            [r] = new() { c },
        };

        // Holdings: S holds its own token, A and B hold half as much of C each.
        foreach (var (holder, token, amount) in new[]
                 { (s, s, DefaultBalance), (a, c, DefaultBalance / 2), (b, c, DefaultBalance / 2) })
        {
            graph.AddTokenNode(token);
            graph.AddCapacityEdge(holder, AddressIdPool.TokenPoolIdOf(token), token, amount);
        }

        // TokenPool → receiver per trust (the group's collateral edge included).
        foreach (var (truster, tokens) in graph.TrustLookup)
        {
            if (graph.IsRouter(truster)) continue;
            foreach (var token in tokens)
            {
                int pool = AddressIdPool.TokenPoolIdOf(token);
                if (graph.Nodes.ContainsKey(pool))
                    graph.AddCapacityEdge(pool, truster, token, long.MaxValue);
            }
        }

        // Group mint: G → K in G's token.
        graph.AddCapacityEdge(g, k, g, long.MaxValue);

        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(s),
            Sink = AddressIdPool.StringOf(k),
        };
        var result = new V2Pathfinder().ComputeMaxFlowWithPath(
            graph, request, CirclesConverter.BlowUpToUInt256(DefaultBalance));

        string A = AddressIdPool.StringOf(a), B = AddressIdPool.StringOf(b);
        string C = AddressIdPool.StringOf(c), G = AddressIdPool.StringOf(g);
        string R = AddressIdPool.StringOf(r);
        bool Has(string from, string to) => result.Transfers.Any(t =>
            t.From.Equals(from, StringComparison.OrdinalIgnoreCase) &&
            t.To.Equals(to, StringComparison.OrdinalIgnoreCase) &&
            t.TokenOwner.Equals(C, StringComparison.OrdinalIgnoreCase));

        // Precondition: the solver used both holders, so the bug shape is present.
        Assert.That(Has(A, R) && Has(B, R), Is.True,
            "expected A→Router and B→Router in token C; the test graph no longer exercises two holders");

        Assert.That(result.Transfers.Count(t =>
                t.From.Equals(R, StringComparison.OrdinalIgnoreCase) &&
                t.To.Equals(G, StringComparison.OrdinalIgnoreCase) &&
                t.TokenOwner.Equals(C, StringComparison.OrdinalIgnoreCase)),
            Is.EqualTo(1), "Router→Group in token C must appear once");

        var duplicates = result.Transfers
            .GroupBy(t => (t.From.ToLowerInvariant(), t.To.ToLowerInvariant(), t.TokenOwner.ToLowerInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} x{g.Count()}")
            .ToList();

        Assert.That(duplicates, Is.Empty,
            $"Duplicate edges in response:\n{string.Join("\n", duplicates)}");
    }

    /// <summary>
    /// One holder deposits one token into two groups that share the Router: the
    /// response must carry a single Avatar→Router edge for that token. Before the
    /// fix, the Router split emitted it once per group (NoDuplicateEdges, seen in
    /// production responses after the Router→Group merge).
    /// </summary>
    [Test]
    public void OneHolder_DepositsIntoTwoGroups_NoDuplicateEdges()
    {
        // S pays K. K accepts only the tokens of groups G1 and G2, and each group
        // mint to K is capped at half the amount, so the flow must use both groups.
        // G1 and G2 accept only token C; A holds C and accepts S's token. The flow
        // is S→A (token S), A→G1 and A→G2 (token C), G1→K and G2→K.
        const string p = "0xee7d02";
        int s = AddressIdPool.IdOf($"{p}{0:d34}");
        int a = AddressIdPool.IdOf($"{p}{1:d34}");
        int c = AddressIdPool.IdOf($"{p}{3:d34}");
        int k = AddressIdPool.IdOf($"{p}{4:d34}");
        int g1 = AddressIdPool.IdOf($"{p}a{0:d33}");
        int r = AddressIdPool.IdOf($"{p}b{0:d33}");
        int g2 = AddressIdPool.IdOf($"{p}c{0:d33}");

        var graph = new CapacityGraph();
        foreach (var avatar in new[] { s, a, c, k })
        {
            graph.AddAvatar(avatar);
            graph.RegisteredAvatarIds.Add(avatar);
        }
        foreach (var group in new[] { g1, g2 })
        {
            graph.AddGroup(group);
            graph.RegisteredAvatarIds.Add(group);
            graph.GroupTrustedTokens[group] = new HashSet<int> { c };
        }
        graph.SetRouter(r);
        graph.RegisteredAvatarIds.Add(r);

        graph.TrustLookup = new Dictionary<int, HashSet<int>>
        {
            [s] = new() { s },
            [a] = new() { a, s },
            [c] = new() { c },
            [k] = new() { k, g1, g2 },
            [g1] = new() { c },
            [g2] = new() { c },
            [r] = new() { c },
        };

        // Holdings: S holds its own token, A holds the same amount of C.
        foreach (var (holder, token, amount) in new[] { (s, s, DefaultBalance), (a, c, DefaultBalance) })
        {
            graph.AddTokenNode(token);
            graph.AddCapacityEdge(holder, AddressIdPool.TokenPoolIdOf(token), token, amount);
        }

        // TokenPool → receiver per trust (the groups' collateral edges included).
        foreach (var (truster, tokens) in graph.TrustLookup)
        {
            if (graph.IsRouter(truster)) continue;
            foreach (var token in tokens)
            {
                int pool = AddressIdPool.TokenPoolIdOf(token);
                if (graph.Nodes.ContainsKey(pool))
                    graph.AddCapacityEdge(pool, truster, token, long.MaxValue);
            }
        }

        // Group mints, each capped at half: G1 → K and G2 → K in the group's own token.
        graph.AddCapacityEdge(g1, k, g1, DefaultBalance / 2);
        graph.AddCapacityEdge(g2, k, g2, DefaultBalance / 2);

        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(s),
            Sink = AddressIdPool.StringOf(k),
        };
        var result = new V2Pathfinder().ComputeMaxFlowWithPath(
            graph, request, CirclesConverter.BlowUpToUInt256(DefaultBalance));

        string A = AddressIdPool.StringOf(a), C = AddressIdPool.StringOf(c);
        string G1 = AddressIdPool.StringOf(g1), G2 = AddressIdPool.StringOf(g2);
        string R = AddressIdPool.StringOf(r);
        int Count(string from, string to) => result.Transfers.Count(t =>
            t.From.Equals(from, StringComparison.OrdinalIgnoreCase) &&
            t.To.Equals(to, StringComparison.OrdinalIgnoreCase) &&
            t.TokenOwner.Equals(C, StringComparison.OrdinalIgnoreCase));

        // Precondition: the solver used both groups, so the bug shape is present.
        Assert.That(Count(R, G1) >= 1 && Count(R, G2) >= 1, Is.True,
            "expected Router→G1 and Router→G2 in token C; the test graph no longer exercises two groups");

        Assert.That(Count(A, R), Is.EqualTo(1), "A→Router in token C must appear once");

        var duplicates = result.Transfers
            .GroupBy(t => (t.From.ToLowerInvariant(), t.To.ToLowerInvariant(), t.TokenOwner.ToLowerInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} x{g.Count()}")
            .ToList();

        Assert.That(duplicates, Is.Empty,
            $"Duplicate edges in response:\n{string.Join("\n", duplicates)}");
        AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
    }

    #endregion

    #region Property: MaxFlow Bounded

    /// <summary>
    /// MaxFlow should never exceed target, and should never be negative.
    /// </summary>
    [Test]
    [Repeat(20)]
    public void RandomGraph_MaxFlowNeverExceedsTarget()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 300);
        int avatars = rng.Next(3, 15);

        var graph = BuildSyntheticGraph(avatars, 0, DefaultBalance, rng, trustDensity: 0.3);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };

        long targetLong = rng.Next(1, (int)Math.Min(DefaultBalance, int.MaxValue));
        UInt256 target = CirclesConverter.BlowUpToUInt256(targetLong);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        var maxFlow = UInt256.Parse(result.MaxFlow);

        Assert.That(maxFlow, Is.LessThanOrEqualTo(target),
            $"MaxFlow {maxFlow} exceeded target {target}");
    }

    #endregion

    #region Property: Mint Edge Ordering

    /// <summary>
    /// After SortEdgesForMintDependencies, ValidateMintEdgeOrdering must always pass.
    /// Tested with randomly-ordered edges containing group mints.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGroupEdges_SortThenValidate_AlwaysPasses()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 400);
        int avatars = rng.Next(4, 8);
        int groups = rng.Next(1, 3);

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: 0.5, withRouter: true);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        // If there are transfers, they've already been through Sort+Validate.
        // Run ValidateMintEdgeOrdering again on the raw FlowEdges to double-check.
        if (result.Transfers.Count > 0)
        {
            // Reconstruct FlowEdges from TransferPathSteps
            var flowEdges = result.Transfers.Select(t => new FlowEdge(
                AddressIdPool.IdOf(t.From!),
                AddressIdPool.IdOf(t.To!),
                AddressIdPool.IdOf(t.TokenOwner!),
                long.Parse(t.Value!))
            { Flow = long.Parse(t.Value!) }).ToList();

            Assert.That(V2Pathfinder.ValidateMintEdgeOrdering(flowEdges, graph), Is.Null);
        }
    }

    #endregion

    #region Property: Quantized Mode

    /// <summary>
    /// In quantized mode, every sink-bound transfer (non-self-loop) must be an exact
    /// multiple of 96 CRC.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_QuantizedMode_SinkTransfersAreQuantaMultiples()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 500);
        int avatars = rng.Next(3, 8);

        // Use high balance so quantization is feasible
        var graph = BuildSyntheticGraph(avatars, 0, HighBalance, rng,
            trustDensity: 0.5, withRouter: false);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
            QuantizedMode = true,
        };

        // Target = enough for a few invitations
        UInt256 target = CirclesConverter.BlowUpToUInt256(HighBalance);

        // quantizedMode needs the graph built with that flag (for token filtering)
        // Since we're building directly, just run the pathfinder
        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        if (result.Transfers.Count == 0) return;

        string sinkAddr = request.Sink!.ToLowerInvariant();
        foreach (var step in result.Transfers)
        {
            bool toSink = step.To!.ToLowerInvariant() == sinkAddr;
            bool selfLoop = step.From!.ToLowerInvariant() == sinkAddr && toSink;

            if (toSink && !selfLoop)
            {
                // Sink-bound: must be quantum multiple
                // Value is in wei (UInt256 string), convert back to truncated long form
                var truncated = CirclesConverter.TruncateToInt64(UInt256.Parse(step.Value!));
                var remainder = truncated % InvitationQuanta;
                Assert.That(remainder, Is.EqualTo(0L),
                    $"Sink-bound transfer {step.From}→{step.To} truncated={truncated} is not a quantum multiple of {InvitationQuanta}");
            }
        }
    }

    #endregion

    #region Property: Consented Flow

    /// <summary>
    /// With consented flow enabled, the pathfinder should still not crash,
    /// produce valid results, and pass HubContractValidator (including flow
    /// conservation). Path-level consent filtering drops entire paths before
    /// aggregation, preserving flow conservation by construction.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_WithConsent_NeverCrashes()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 600);
        int avatars = rng.Next(4, 10);

        var graph = BuildSyntheticGraph(avatars, 0, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: false, withConsent: true, consentRate: 0.5);
        var (source, sink) = PickSourceSink(graph, rng);

        // Use validation mode so consent rules are checked against the validator
        var pathfinder = new V2Pathfinder(settings: new Settings { DisableConsentedFlow = false });
        var sourceAddr = AddressIdPool.StringOf(source);
        var sinkAddr = AddressIdPool.StringOf(sink);
        var request = new FlowRequest
        {
            Source = sourceAddr,
            Sink = sinkAddr,
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        MaxFlowResponse result;
        try
        {
            result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("BAD_INPUT"))
        {
            return; // Empty graph — valid
        }

        if (result.Transfers.Count > 0)
        {
            AssertAllFlowsPositive(result.Transfers);

            var state = new Validation.CapacityGraphContractState(graph);
            var validation = Validation.HubContractValidator.Validate(result.Transfers, sourceAddr, sinkAddr, state);

            var errors = validation.Violations
                .Where(v => v.Severity == "error")
                .Select(v => $"  [{v.Rule}] {v.Message}")
                .ToList();

            Assert.That(errors, Is.Empty,
                $"Consent graph ({avatars} avatars) validator errors:\n{string.Join("\n", errors)}");
        }
    }

    #endregion

    #region Property: Consented Flow with Groups

    /// <summary>
    /// Random graphs with groups + consent + router should never crash.
    /// Tests the default DisableConsentedFlow=true mode (intermediary exclusion).
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_WithGroups_WithConsent_NeverCrashes()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 650);
        int avatars = rng.Next(4, 10);
        int groups = rng.Next(1, 3);

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: true, withConsent: true, consentRate: 0.5);
        var (source, sink) = PickSourceSink(graph, rng);

        // Default settings: DisableConsentedFlow = true
        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        Assert.DoesNotThrow(() =>
        {
            var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
            if (result.Transfers.Count > 0)
            {
                AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
                AssertAllFlowsPositive(result.Transfers);
            }
        }, $"Crashed with avatars={avatars}, groups={groups}");
    }

    /// <summary>
    /// Consent + groups + router in VALIDATION MODE (ExcludeConsentedIntermediaries=false).
    /// Verifies that the isPermittedFlow rule-based filtering produces flow-conserving
    /// results and passes HubContractValidator. This is the mode we want to bring to prod.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_WithGroups_WithConsent_ValidationMode_FlowConservation()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 750);
        int avatars = rng.Next(4, 10);
        int groups = rng.Next(1, 3);

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: true, withConsent: true, consentRate: 0.5);
        var (source, sink) = PickSourceSink(graph, rng);

        // Validation mode: ExcludeConsentedIntermediaries = false
        var pathfinder = new V2Pathfinder(settings: new Settings { ExcludeConsentedIntermediaries = false });
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        MaxFlowResponse result;
        try
        {
            result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("BAD_INPUT"))
        {
            return; // Empty graph — valid
        }

        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
        }
    }

    /// <summary>
    /// Consent + quantized mode: flow conservation must hold.
    /// Exercises both consent intermediary exclusion AND quantization together.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void RandomGraph_WithConsent_Quantized_FlowConservation()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 700);
        int avatars = rng.Next(4, 8);

        var graph = BuildSyntheticGraph(avatars, 0, HighBalance, rng,
            trustDensity: 0.5, withRouter: false, withConsent: true, consentRate: 0.3);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
            QuantizedMode = true,
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(HighBalance);

        MaxFlowResponse result;
        try
        {
            result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("BAD_INPUT"))
        {
            return; // Empty graph — valid
        }

        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
        }
    }

    #endregion

    #region Property: Quantized Mode — No Self-Loops in Transfer DTO (Bug #3)

    /// <summary>
    /// Regression for quantization self-loop bug: AddSinkSelfLoopAggregation() adds
    /// Sink→Sink display-only edges. If these leak into the transfer DTO, Hub.sol
    /// sees flow conservation violation (outflow without matching inflow).
    /// This test generates random quantized graphs and asserts no From==To in transfers.
    /// </summary>
    [Test]
    [Repeat(15)]
    public void PropertyBased_QuantizedMode_NoSelfLoopsInTransferDTO()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 1100);
        int avatars = rng.Next(3, 8);

        var graph = BuildSyntheticGraph(avatars, 0, HighBalance, rng,
            trustDensity: 0.5, withRouter: false);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
            QuantizedMode = true,
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(HighBalance);

        MaxFlowResponse result;
        try
        {
            result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("BAD_INPUT"))
        {
            return; // Empty graph — valid
        }

        // Assert: no self-loops in transfer DTO (the bug was From==To edges leaking through)
        foreach (var step in result.Transfers)
        {
            Assert.That(step.From!.ToLowerInvariant(), Is.Not.EqualTo(step.To!.ToLowerInvariant()),
                $"Self-loop detected in transfer DTO: {step.From} → {step.To} (token={step.TokenOwner}, value={step.Value}). " +
                "Sink self-loop aggregation edges must be filtered before building DTOs.");
        }

        // Also verify flow conservation (self-loops would break this)
        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
        }
    }

    #endregion

    #region Property: Dense Graph Stress

    /// <summary>
    /// Fully connected graph (trust density = 1.0) should work correctly.
    /// </summary>
    [Test]
    public void DenseGraph_FullTrust_AllInvariants()
    {
        var rng = new Random(777);
        var graph = BuildSyntheticGraph(10, 2, DefaultBalance, rng,
            trustDensity: 1.0, withRouter: true);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
            AssertAllFlowsPositive(result.Transfers);
            AssertMaxFlowBounded(result.MaxFlow, target);
        }
    }

    /// <summary>
    /// Sparse graph (trust density = 0.05) — many paths will have no flow.
    /// Should still not crash.
    /// </summary>
    [Test]
    [Repeat(10)]
    public void SparseGraph_LowTrust_NoCrash()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 888);
        var graph = BuildSyntheticGraph(15, 0, DefaultBalance, rng,
            trustDensity: 0.05, withRouter: false);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        Assert.DoesNotThrow(() =>
        {
            pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        });
    }

    #endregion

    #region Property: MaxTransfers Limit

    /// <summary>
    /// When MaxTransfers is specified, output should not exceed that many transfer steps.
    /// </summary>
    [Test]
    [Repeat(10)]
    public void RandomGraph_MaxTransfers_OutputWithinLimit()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 900);
        int avatars = rng.Next(5, 12);
        int maxTransfers = rng.Next(1, 5);

        var graph = BuildSyntheticGraph(avatars, 0, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: false);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
            MaxTransfers = maxTransfers,
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        Assert.That(result.Transfers.Count, Is.LessThanOrEqualTo(maxTransfers),
            $"Output has {result.Transfers.Count} steps, limit was {maxTransfers}");
    }

    #endregion

    #region Property: Chain Graph (Deterministic)

    /// <summary>
    /// A→B→C→D chain with sequential trust should find exactly 1 path.
    /// This is a deterministic sanity check for the graph builder.
    /// </summary>
    [Test]
    public void ChainGraph_LinearTrust_FindsPath()
    {
        var graph = new CapacityGraph();
        const long bal = 500_000L;

        // Create chain: A → B → C → D
        int a = AddressIdPool.IdOf("0xfzchain_a" + new string('0', 31));
        int b = AddressIdPool.IdOf("0xfzchain_b" + new string('0', 31));
        int c = AddressIdPool.IdOf("0xfzchain_c" + new string('0', 31));
        int d = AddressIdPool.IdOf("0xfzchain_d" + new string('0', 31));

        graph.AddAvatar(a);
        graph.AddAvatar(b);
        graph.AddAvatar(c);
        graph.AddAvatar(d);

        // Trust chain: B trusts A's token, C trusts B's token, D trusts C's token
        var trust = new Dictionary<int, HashSet<int>>
        {
            [a] = new() { a },
            [b] = new() { a, b },
            [c] = new() { b, c },
            [d] = new() { c, d },
        };
        graph.TrustLookup = trust;

        // A holds A-token
        graph.AddTokenNode(a);
        int poolA = AddressIdPool.TokenPoolIdOf(a);
        graph.AddCapacityEdge(a, poolA, a, bal);
        graph.AddCapacityEdge(poolA, b, a, long.MaxValue); // B trusts A

        // B holds B-token
        graph.AddTokenNode(b);
        int poolB = AddressIdPool.TokenPoolIdOf(b);
        graph.AddCapacityEdge(b, poolB, b, bal);
        graph.AddCapacityEdge(poolB, c, b, long.MaxValue); // C trusts B

        // C holds C-token
        graph.AddTokenNode(c);
        int poolC = AddressIdPool.TokenPoolIdOf(c);
        graph.AddCapacityEdge(c, poolC, c, bal);
        graph.AddCapacityEdge(poolC, d, c, long.MaxValue); // D trusts C

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(a),
            Sink = AddressIdPool.StringOf(d),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(bal);

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);

        Assert.That(UInt256.Parse(result.MaxFlow), Is.GreaterThan((UInt256)0),
            "Chain graph should find a path");
        AssertFlowConservation(result.Transfers, request.Source!, request.Sink!);
        AssertAllFlowsPositive(result.Transfers);
    }

    /// <summary>
    /// Disconnected graph (no trust between source and sink) should produce zero flow.
    /// </summary>
    [Test]
    public void DisconnectedGraph_ZeroFlow()
    {
        var graph = new CapacityGraph();
        const long bal = 500_000L;

        int a = AddressIdPool.IdOf("0xfzdiscon_a" + new string('0', 30));
        int b = AddressIdPool.IdOf("0xfzdiscon_b" + new string('0', 30));
        int c = AddressIdPool.IdOf("0xfzdiscon_c" + new string('0', 30));

        graph.AddAvatar(a);
        graph.AddAvatar(b);
        graph.AddAvatar(c);

        // A→B connected, C isolated
        var trust = new Dictionary<int, HashSet<int>>
        {
            [a] = new() { a },
            [b] = new() { a, b },
            [c] = new() { c }, // Only self-trust
        };
        graph.TrustLookup = trust;

        graph.AddTokenNode(a);
        int poolA = AddressIdPool.TokenPoolIdOf(a);
        graph.AddCapacityEdge(a, poolA, a, bal);
        graph.AddCapacityEdge(poolA, b, a, long.MaxValue);

        graph.AddTokenNode(c);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(a),
            Sink = AddressIdPool.StringOf(c),
        };

        var result = pathfinder.ComputeMaxFlowWithPath(graph, request, CirclesConverter.BlowUpToUInt256(bal));

        Assert.That(result.MaxFlow, Is.EqualTo("0"));
        Assert.That(result.Transfers, Is.Empty);
    }

    #endregion

    #region Property: Idempotent (Same Input → Same Output)

    /// <summary>
    /// Running the pathfinder twice on the same graph should produce identical results.
    /// </summary>
    [Test]
    public void SameInput_ProducesIdenticalOutput()
    {
        var rng = new Random(12345);
        var graph = BuildSyntheticGraph(8, 1, DefaultBalance, rng,
            trustDensity: 0.4, withRouter: true);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        // The graph's edge list is mutated by the solver (Flow fields set).
        // Build two identical graphs to test.
        var rng2 = new Random(12345);
        var graph2 = BuildSyntheticGraph(8, 1, DefaultBalance, rng2,
            trustDensity: 0.4, withRouter: true);
        var (source2, sink2) = PickSourceSink(graph2, rng2);

        var request2 = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source2),
            Sink = AddressIdPool.StringOf(sink2),
        };

        var result1 = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        var result2 = pathfinder.ComputeMaxFlowWithPath(graph2, request2, target);

        Assert.That(result1.MaxFlow, Is.EqualTo(result2.MaxFlow),
            "Same input should produce same MaxFlow");
        Assert.That(result1.Transfers.Count, Is.EqualTo(result2.Transfers.Count),
            "Same input should produce same number of transfers");
    }

    #endregion

    #region Property: Router trust density filtering

    /// <summary>
    /// With routerTrustDensity &lt; 1.0, some group collateral tokens are not trusted by the Router.
    /// Paths through filtered tokens should not appear in the output. MaxFlow may be reduced or zero,
    /// but the pathfinder must never crash and flow conservation must hold.
    /// </summary>
    [Test]
    [Repeat(10)]
    public void PartialRouterTrust_NeverCrashes_FlowConserved()
    {
        var rng = new Random(TestContext.CurrentContext.CurrentRepeatCount + 50000);
        int avatars = rng.Next(4, 10);
        int groups = rng.Next(1, 3);

        var graph = BuildSyntheticGraph(avatars, groups, DefaultBalance, rng,
            trustDensity: 0.5, withRouter: true, routerTrustDensity: 0.5);
        var (source, sink) = PickSourceSink(graph, rng);

        var pathfinder = new V2Pathfinder();
        var request = new FlowRequest
        {
            Source = AddressIdPool.StringOf(source),
            Sink = AddressIdPool.StringOf(sink),
        };
        UInt256 target = CirclesConverter.BlowUpToUInt256(DefaultBalance);

        MaxFlowResponse result;
        try
        {
            result = pathfinder.ComputeMaxFlowWithPath(graph, request, target);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("BAD_INPUT"))
        {
            return; // Empty graph is valid
        }

        // Must not crash. Flow conservation: if transfers exist, check balance at intermediaries.
        if (result.Transfers.Count > 0)
        {
            AssertFlowConservation(result.Transfers,
                AddressIdPool.StringOf(source), AddressIdPool.StringOf(sink));
        }
    }

    #endregion
}
