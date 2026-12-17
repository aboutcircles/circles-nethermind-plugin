using Circles.Pathfinder.Edges;
using Circles.Pathfinder.Graphs;

namespace Circles.Pathfinder.Tests;

/// <summary>
/// Direct unit tests for V2Pathfinder internal pipeline methods:
/// CollapseSinglePathToEdges, PathHasConsentViolation, InsertRouterInTransfers.
/// </summary>
[TestFixture, Parallelizable]
public class PipelineMethodTests
{
    private V2Pathfinder _pathfinder = null!;

    // Stable addresses (hex-valid, won't collide with other test classes)
    private static readonly int A = AddressIdPool.IdOf("0xdd01pipeline_a");
    private static readonly int B = AddressIdPool.IdOf("0xdd02pipeline_b");
    private static readonly int C = AddressIdPool.IdOf("0xdd03pipeline_c");
    private static readonly int D = AddressIdPool.IdOf("0xdd04pipeline_d");
    private static readonly int Group1 = AddressIdPool.IdOf("0xdd05pipeline_group1");
    private static readonly int Router = AddressIdPool.IdOf("0xdd06pipeline_router");
    private static readonly int ScoreRouter = AddressIdPool.IdOf("0xdd16pipeline_score_router");

    private static readonly int TokenA = AddressIdPool.IdOf("0xdd07pipeline_tokenA");
    private static readonly int TokenB = AddressIdPool.IdOf("0xdd08pipeline_tokenB");
    private static readonly int TokenGroup = AddressIdPool.IdOf("0xdd09pipeline_tokenGroup");

    [SetUp]
    public void SetUp()
    {
        _pathfinder = new V2Pathfinder();
    }

    #region CollapseSinglePathToEdges

    [Test]
    public void Collapse_AvatarPoolAvatar_CollapsesToDirectEdge()
    {
        var graph = MakeGraph();
        var pool = AddressIdPool.TokenPoolIdOf(TokenA);

        var path = new List<FlowEdge>
        {
            new(A, pool, TokenA, 1000) { Flow = 500 },
            new(pool, B, TokenA, 1000) { Flow = 500 },
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(B));
        Assert.That(result[0].Token, Is.EqualTo(TokenA));
        Assert.That(result[0].Flow, Is.EqualTo(500));
    }

    [Test]
    public void Collapse_AvatarPoolGroup_CollapsesToAvatarGroup()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        var pool = AddressIdPool.TokenPoolIdOf(TokenA);

        var path = new List<FlowEdge>
        {
            new(A, pool, TokenA, 1000) { Flow = 300 },
            new(pool, Group1, TokenA, 1000) { Flow = 300 },
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(Group1));
    }

    [Test]
    public void Collapse_GroupToAvatar_KeptAsIs()
    {
        var graph = MakeGraph(groups: new[] { Group1 });

        var path = new List<FlowEdge>
        {
            new(Group1, B, TokenGroup, 1000) { Flow = 200 },
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(Group1));
        Assert.That(result[0].To, Is.EqualTo(B));
        Assert.That(result[0].Token, Is.EqualTo(TokenGroup));
    }

    [Test]
    public void Collapse_DirectAvatarToAvatar_KeptAsIs()
    {
        var graph = MakeGraph();

        var path = new List<FlowEdge>
        {
            new(A, B, TokenA, 1000) { Flow = 100 },
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(B));
    }

    [Test]
    public void Collapse_EmptyPath_ReturnsEmpty()
    {
        var graph = MakeGraph();
        var result = _pathfinder.CollapseSinglePathToEdges(new List<FlowEdge>(), graph);
        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Collapse_MultiHop_CollapsesEachPoolSegment()
    {
        // A → Pool(TokenA) → B → Pool(TokenB) → C
        var graph = MakeGraph();
        var poolA = AddressIdPool.TokenPoolIdOf(TokenA);
        var poolB = AddressIdPool.TokenPoolIdOf(TokenB);

        var path = new List<FlowEdge>
        {
            new(A, poolA, TokenA, 1000) { Flow = 400 },
            new(poolA, B, TokenA, 1000) { Flow = 400 },
            new(B, poolB, TokenB, 1000) { Flow = 400 },
            new(poolB, C, TokenB, 1000) { Flow = 400 },
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result, Has.Count.EqualTo(2));
        Assert.That(result[0], Is.EqualTo((A, B, TokenA, 400L)));
        Assert.That(result[1], Is.EqualTo((B, C, TokenB, 400L)));
    }

    [Test]
    public void Collapse_MismatchedFlow_TakesMinimum()
    {
        var graph = MakeGraph();
        var pool = AddressIdPool.TokenPoolIdOf(TokenA);

        var path = new List<FlowEdge>
        {
            new(A, pool, TokenA, 1000) { Flow = 300 },
            new(pool, B, TokenA, 1000) { Flow = 200 }, // lower flow
        };

        var result = _pathfinder.CollapseSinglePathToEdges(path, graph);

        Assert.That(result[0].Flow, Is.EqualTo(200), "Should take Math.Min of both flows");
    }

    #endregion

    #region PathHasConsentViolation

    [Test]
    public void Consent_NoConsentData_NoViolation()
    {
        var graph = MakeGraph();
        // No ConsentedAvatars, no TrustLookup
        var edges = new List<(int From, int To, int Token, long Flow)> { (A, B, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False);
    }

    [Test]
    public void Consent_FromNotConsented_NoViolation()
    {
        var graph = MakeGraph(consented: new[] { B }, trustLookup: new());
        var edges = new List<(int From, int To, int Token, long Flow)> { (A, B, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False,
            "A is not consented → standard trust → no violation");
    }

    [Test]
    public void Consent_FromConsented_ToNotConsented_Violation()
    {
        var graph = MakeGraph(
            consented: new[] { A },
            trustLookup: new() { { A, new HashSet<int> { B } } });

        var edges = new List<(int From, int To, int Token, long Flow)> { (A, B, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.True,
            "A consented, B not consented → violation");
    }

    [Test]
    public void Consent_BothConsented_FromTrustsTo_NoViolation()
    {
        var graph = MakeGraph(
            consented: new[] { A, B },
            trustLookup: new() { { A, new HashSet<int> { B } } });

        var edges = new List<(int From, int To, int Token, long Flow)> { (A, B, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False);
    }

    [Test]
    public void Consent_BothConsented_FromDoesNotTrustTo_Violation()
    {
        var graph = MakeGraph(
            consented: new[] { A, B },
            trustLookup: new() { { A, new HashSet<int>() } }); // A trusts nobody

        var edges = new List<(int From, int To, int Token, long Flow)> { (A, B, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.True);
    }

    [Test]
    public void Consent_ConsentedAvatarToGroup_DetectsViolation()
    {
        var graph = MakeGraph(
            groups: new[] { Group1 },
            consented: new[] { A },
            trustLookup: new() { { A, new HashSet<int>() } }); // A trusts nobody

        // A(consented) → Group: NOT skipped — Router lacks advancedUsageFlags
        var edges = new List<(int From, int To, int Token, long Flow)> { (A, Group1, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.True,
            "Consented Avatar→Group detected — Router lacks advancedUsageFlags");
    }

    [Test]
    public void Consent_NonConsentedAvatarToGroup_Skipped()
    {
        var graph = MakeGraph(
            groups: new[] { Group1 },
            consented: new[] { B }, // B is consented, not A
            trustLookup: new() { { A, new HashSet<int>() } });

        // A(non-consented) → Group: skipped (standard trust applies after Router insertion)
        var edges = new List<(int From, int To, int Token, long Flow)> { (A, Group1, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False,
            "Non-consented Avatar→Group skipped — standard trust path");
    }

    [Test]
    public void Consent_GroupFromEdge_Skipped()
    {
        var graph = MakeGraph(
            groups: new[] { Group1 },
            consented: new[] { A },
            trustLookup: new());

        // Group → A: should be skipped
        var edges = new List<(int From, int To, int Token, long Flow)> { (Group1, A, TokenGroup, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False);
    }

    [Test]
    public void Consent_MultiEdgePath_FirstViolation_ReturnsTrue()
    {
        var graph = MakeGraph(
            consented: new[] { A, B },
            trustLookup: new() { { A, new HashSet<int> { B } } }); // A→B valid

        // A→B is valid (both consented, A trusts B), but B→C violates (C not consented)
        var edges = new List<(int From, int To, int Token, long Flow)>
        {
            (A, B, TokenA, 100),
            (B, C, TokenA, 100),
        };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.True,
            "B→C: B consented, C not → violation");
    }

    [Test]
    public void Consent_PoolNodeEdge_Skipped()
    {
        var pool = AddressIdPool.TokenPoolIdOf(TokenA);
        var graph = MakeGraph(
            consented: new[] { A },
            trustLookup: new());

        var edges = new List<(int From, int To, int Token, long Flow)> { (A, pool, TokenA, 100) };

        Assert.That(_pathfinder.PathHasConsentViolation(edges, graph), Is.False,
            "Pool node edges skipped");
    }

    #endregion

    #region InsertRouterInTransfers

    [Test]
    public void Router_AvatarToGroup_SplitsIntoTwo()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 500 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(2));
        // Avatar → Router
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(Router));
        Assert.That(result[0].Flow, Is.EqualTo(500));
        // Router → Group
        Assert.That(result[1].From, Is.EqualTo(Router));
        Assert.That(result[1].To, Is.EqualTo(Group1));
        Assert.That(result[1].Flow, Is.EqualTo(500));
    }

    [Test]
    public void Router_AvatarToScoreGroup_UsesGroupSpecificRouter()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);
        graph.SetGroupRouter(Group1, ScoreRouter);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 500 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(2));
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(ScoreRouter));
        Assert.That(result[1].From, Is.EqualTo(ScoreRouter));
        Assert.That(result[1].To, Is.EqualTo(Group1));
    }

    [Test]
    public void Router_GroupToAvatar_KeptAsIs()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(Group1, B, TokenGroup, 1000) { Flow = 200 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(Group1));
        Assert.That(result[0].To, Is.EqualTo(B));
    }

    [Test]
    public void Router_AvatarToAvatar_KeptAsIs()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, B, TokenA, 1000) { Flow = 300 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(A));
        Assert.That(result[0].To, Is.EqualTo(B));
    }

    [Test]
    public void Router_NoRouterConfigured_NoChange()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        // No router set

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 500 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(1), "No router → no splitting");
    }

    [Test]
    public void Router_RouterToGroup_KeptAsIs()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(Router, Group1, TokenA, 1000) { Flow = 100 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].From, Is.EqualTo(Router));
    }

    [Test]
    public void Router_MultipleEdges_OnlyAvatarToGroupSplit()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, B, TokenA, 1000) { Flow = 100 },       // A→B: keep
            new(B, Group1, TokenA, 1000) { Flow = 100 },   // B→Group: split
            new(Group1, C, TokenGroup, 1000) { Flow = 100 },// Group→C: keep
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(4)); // 1 + 2 + 1
        Assert.That(result[0].From, Is.EqualTo(A));   // A→B
        Assert.That(result[1].From, Is.EqualTo(B));    // B→Router
        Assert.That(result[1].To, Is.EqualTo(Router));
        Assert.That(result[2].From, Is.EqualTo(Router)); // Router→Group
        Assert.That(result[2].To, Is.EqualTo(Group1));
        Assert.That(result[3].From, Is.EqualTo(Group1)); // Group→C
    }

    [Test]
    public void Router_TwoAvatarsSameTokenSameGroup_OneRouterToGroupEdge()
    {
        // A→Group(TokenA) and B→Group(TokenA) are distinct after aggregation
        // (different senders). Splitting both through the Router used to emit
        // Router→Group(TokenA) twice, which the validator flags as NoDuplicateEdges.
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 300, CurrentCapacity = 1000 },
            new(B, Group1, TokenA, 2000) { Flow = 200, CurrentCapacity = 2000 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(3)); // A→Router, B→Router, Router→Group
        Assert.That(result.Count(e => e.From == A && e.To == Router && e.Flow == 300), Is.EqualTo(1));
        Assert.That(result.Count(e => e.From == B && e.To == Router && e.Flow == 200), Is.EqualTo(1));
        var routerToGroup = result.Where(e => e.From == Router && e.To == Group1).ToList();
        Assert.That(routerToGroup, Has.Count.EqualTo(1), "Router→Group(TokenA) must appear once");
        Assert.That(routerToGroup[0].Token, Is.EqualTo(TokenA));
        Assert.That(routerToGroup[0].Flow, Is.EqualTo(500), "flows of both senders are summed");
        Assert.That(routerToGroup[0].CurrentCapacity, Is.EqualTo(2000), "capacity merges like AggregateIdenticalEdges (max)");
    }

    [Test]
    public void Router_TwoAvatarsDifferentTokens_KeepSeparateRouterToGroupEdges()
    {
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 300 },
            new(B, Group1, TokenB, 1000) { Flow = 200 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(4));
        Assert.That(result.Count(e => e.From == Router && e.To == Group1 && e.Token == TokenA && e.Flow == 300), Is.EqualTo(1));
        Assert.That(result.Count(e => e.From == Router && e.To == Group1 && e.Token == TokenB && e.Flow == 200), Is.EqualTo(1));
    }

    [Test]
    public void Router_SameTokenTwoGroups_KeepSeparateRouterToGroupEdges()
    {
        var group2 = AddressIdPool.IdOf("0xdd17pipeline_group2");
        var graph = MakeGraph(groups: new[] { Group1, group2 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 300 },
            new(B, group2, TokenA, 1000) { Flow = 200 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(4));
        Assert.That(result.Count(e => e.From == Router && e.To == Group1 && e.Flow == 300), Is.EqualTo(1));
        Assert.That(result.Count(e => e.From == Router && e.To == group2 && e.Flow == 200), Is.EqualTo(1));
    }

    [Test]
    public void Router_ThreeSendersSameToken_NoDuplicateEdgesAndRouterConserves()
    {
        // Same shape as the production responses that logged NoDuplicateEdges:
        // three senders deposit one token into one group through the Router.
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 100 },
            new(B, Group1, TokenA, 1000) { Flow = 100 },
            new(C, Group1, TokenA, 1000) { Flow = 100 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);
        var duplicates = result
            .GroupBy(e => (e.From, e.To, e.Token))
            .Count(g => g.Count() > 1);

        Assert.That(duplicates, Is.EqualTo(0));
        Assert.That(result.Where(e => e.From == Router).Sum(e => e.Flow),
            Is.EqualTo(result.Where(e => e.To == Router).Sum(e => e.Flow)),
            "Router inflow equals Router outflow");
    }

    [Test]
    public void Router_OneAvatarSameTokenTwoGroups_OneAvatarToRouterEdge()
    {
        // A→Group1(TokenA) and A→Group2(TokenA) are distinct after aggregation
        // (different groups). Both groups share the Router, so splitting both
        // used to emit A→Router(TokenA) twice (NoDuplicateEdges).
        var group2 = AddressIdPool.IdOf("0xdd17pipeline_group2");
        var graph = MakeGraph(groups: new[] { Group1, group2 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 300, CurrentCapacity = 1000 },
            new(A, group2, TokenA, 2000) { Flow = 200, CurrentCapacity = 2000 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(3)); // A→Router, Router→Group1, Router→Group2
        var avatarToRouter = result.Where(e => e.From == A && e.To == Router).ToList();
        Assert.That(avatarToRouter, Has.Count.EqualTo(1), "A→Router(TokenA) must appear once");
        Assert.That(avatarToRouter[0].Token, Is.EqualTo(TokenA));
        Assert.That(avatarToRouter[0].Flow, Is.EqualTo(500), "flows into both groups are summed");
        Assert.That(avatarToRouter[0].CurrentCapacity, Is.EqualTo(2000), "capacity merges like AggregateIdenticalEdges (max)");
        Assert.That(result.Count(e => e.From == Router && e.To == Group1 && e.Flow == 300), Is.EqualTo(1));
        Assert.That(result.Count(e => e.From == Router && e.To == group2 && e.Flow == 200), Is.EqualTo(1));
        Assert.That(edges[0].Flow, Is.EqualTo(300), "input edges are not changed by the merge");
    }

    [Test]
    public void Router_OneAvatarDifferentTokensTwoGroups_KeepSeparateAvatarToRouterEdges()
    {
        var group2 = AddressIdPool.IdOf("0xdd17pipeline_group2");
        var graph = MakeGraph(groups: new[] { Group1, group2 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Group1, TokenA, 1000) { Flow = 300 },
            new(A, group2, TokenB, 1000) { Flow = 200 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        Assert.That(result, Has.Count.EqualTo(4));
        Assert.That(result.Count(e => e.From == A && e.To == Router && e.Token == TokenA && e.Flow == 300), Is.EqualTo(1));
        Assert.That(result.Count(e => e.From == A && e.To == Router && e.Token == TokenB && e.Flow == 200), Is.EqualTo(1));
    }

    [Test]
    public void Router_InputAvatarToRouterEdge_MergesWithSplitEdge()
    {
        // An A→Router(TokenA) edge already in the input and the one the split of
        // A→Group1(TokenA) creates have the same (from, to, token).
        var graph = MakeGraph(groups: new[] { Group1 });
        graph.SetRouter(Router);

        var edges = new List<FlowEdge>
        {
            new(A, Router, TokenA, 1000) { Flow = 100 },
            new(A, Group1, TokenA, 1000) { Flow = 300 },
        };

        var result = _pathfinder.InsertRouterInTransfers(edges, graph);

        var avatarToRouter = result.Where(e => e.From == A && e.To == Router && e.Token == TokenA).ToList();
        Assert.That(avatarToRouter, Has.Count.EqualTo(1));
        Assert.That(avatarToRouter[0].Flow, Is.EqualTo(400));
        Assert.That(result.GroupBy(e => (e.From, e.To, e.Token)).Count(g => g.Count() > 1), Is.EqualTo(0));
    }

    #endregion

    #region Helpers

    private static CapacityGraph MakeGraph(
        int[]? groups = null,
        int[]? consented = null,
        Dictionary<int, HashSet<int>>? trustLookup = null)
    {
        var graph = new CapacityGraph();
        graph.AddAvatar(A);
        graph.AddAvatar(B);
        graph.AddAvatar(C);
        graph.AddAvatar(D);

        if (groups != null)
        {
            foreach (var g in groups)
                graph.AddGroup(g);
        }

        if (consented != null)
            graph.ConsentedAvatars = new HashSet<int>(consented);

        if (trustLookup != null)
            graph.TrustLookup = trustLookup;

        return graph;
    }

    #endregion

    #region PropagateQuantizationBackwards

    [Test]
    public void PropagateBackwards_GroupMinting_FixesConservation()
    {
        // Scenario: Avatar→Router→Group→Sink
        // Group→Sink quantized from 300 to 288, upstream edges unchanged
        var router = AddressIdPool.IdOf("0xdd10quant_router");
        var group = AddressIdPool.IdOf("0xdd11quant_group");
        var sink = AddressIdPool.IdOf("0xdd12quant_sink");
        var source = AddressIdPool.IdOf("0xdd13quant_source");
        int tokenA = AddressIdPool.IdOf("0xdd14quant_tokenA");
        int groupToken = AddressIdPool.IdOf("0xdd15quant_grouptoken");

        var edges = new List<FlowEdge>
        {
            new(source, router, tokenA, 300) { Flow = 300 },    // Source→Router: original flow
            new(router, group, tokenA, 300) { Flow = 300 },      // Router→Group: original flow
            new(group, sink, groupToken, 288) { Flow = 288 },    // Group→Sink: QUANTIZED
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, source);

        // All edges should now have flow=288 (propagated backwards)
        Assert.That(edges[0].Flow, Is.EqualTo(288), "Source→Router should be reduced");
        Assert.That(edges[1].Flow, Is.EqualTo(288), "Router→Group should be reduced");
        Assert.That(edges[2].Flow, Is.EqualTo(288), "Group→Sink should stay at 288");
    }

    [Test]
    public void PropagateBackwards_MultipleCollateral_ProportionalReduction()
    {
        // Two collateral edges feeding one group, quantized output
        var router = AddressIdPool.IdOf("0xdd20quant2_router");
        var group = AddressIdPool.IdOf("0xdd21quant2_group");
        var sink = AddressIdPool.IdOf("0xdd22quant2_sink");
        var src1 = AddressIdPool.IdOf("0xdd23quant2_src1");
        var src2 = AddressIdPool.IdOf("0xdd24quant2_src2");
        int tokenA = AddressIdPool.IdOf("0xdd25quant2_tokenA");
        int tokenB = AddressIdPool.IdOf("0xdd26quant2_tokenB");
        int groupToken = AddressIdPool.IdOf("0xdd27quant2_grouptoken");

        var edges = new List<FlowEdge>
        {
            new(src1, router, tokenA, 150) { Flow = 150 },
            new(src2, router, tokenB, 150) { Flow = 150 },
            new(router, group, tokenA, 150) { Flow = 150 },
            new(router, group, tokenB, 150) { Flow = 150 },
            new(group, sink, groupToken, 288) { Flow = 288 },  // Quantized from 300
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, src1);

        // Group: inflow should match outflow (288)
        long groupIn = edges[2].Flow + edges[3].Flow;
        Assert.That(groupIn, Is.EqualTo(288), "Group inflow must equal outflow");

        // Router: inflow should match outflow
        long routerIn = edges[0].Flow + edges[1].Flow;
        long routerOut = edges[2].Flow + edges[3].Flow;
        Assert.That(routerIn, Is.EqualTo(routerOut), "Router inflow must equal outflow");
    }

    [Test]
    public void PropagateBackwards_AlreadyBalanced_NoChange()
    {
        // Direct transfer, no quantization mismatch
        var source = AddressIdPool.IdOf("0xdd30quant3_src");
        var sink = AddressIdPool.IdOf("0xdd31quant3_sink");
        int token = AddressIdPool.IdOf("0xdd32quant3_token");

        var edges = new List<FlowEdge>
        {
            new(source, sink, token, 96) { Flow = 96 },
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, source);

        Assert.That(edges[0].Flow, Is.EqualTo(96), "Already balanced — no change");
    }

    [Test]
    public void PropagateBackwards_DeepChain_PropagatesAllTheWay()
    {
        // A→B→C→D→Sink, Sink edge quantized
        var a = AddressIdPool.IdOf("0xdd40quant4_a");
        var b = AddressIdPool.IdOf("0xdd41quant4_b");
        var c = AddressIdPool.IdOf("0xdd42quant4_c");
        var d = AddressIdPool.IdOf("0xdd43quant4_d");
        var sink = AddressIdPool.IdOf("0xdd44quant4_sink");
        int t = AddressIdPool.IdOf("0xdd45quant4_tok");

        var edges = new List<FlowEdge>
        {
            new(a, b, t, 200) { Flow = 200 },
            new(b, c, t, 200) { Flow = 200 },
            new(c, d, t, 200) { Flow = 200 },
            new(d, sink, t, 192) { Flow = 192 },  // Quantized from 200
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, a);

        Assert.That(edges[0].Flow, Is.EqualTo(192), "A→B");
        Assert.That(edges[1].Flow, Is.EqualTo(192), "B→C");
        Assert.That(edges[2].Flow, Is.EqualTo(192), "C→D");
        Assert.That(edges[3].Flow, Is.EqualTo(192), "D→Sink unchanged");
    }

    /// <summary>
    /// Regression: when an intermediary vertex handles two tokens and quantization reduces
    /// them by different amounts, backward propagation must scale per-token independently.
    /// The old code summed all tokens and scaled proportionally, which redistributed flow
    /// between token types — violating Hub.sol's per-token NettedFlowMismatch check.
    /// </summary>
    [Test]
    public void PropagateBackwards_MultiToken_ScalesPerTokenIndependently()
    {
        int source = 1, intermediary = 2, sink = 3;
        int tokenA = 10, tokenB = 20;

        var edges = new List<FlowEdge>
        {
            // Source → Intermediary (two tokens)
            new(source, intermediary, tokenA, 200) { Flow = 200 },
            new(source, intermediary, tokenB, 50) { Flow = 50 },
            // Intermediary → Sink (after quantization: TokenA reduced, TokenB zeroed)
            new(intermediary, sink, tokenA, 192) { Flow = 192 },
            // TokenB→Sink was 50, quantized to 0 (below 96 CRC quantum) — edge removed
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, source);

        // Per-token conservation at intermediary:
        // TokenA: in should match out (192)
        Assert.That(edges[0].Flow, Is.EqualTo(192),
            "TokenA inflow at intermediary should match TokenA outflow (192)");
        // TokenB: out is 0 (no edge to sink), so in should be scaled to 0
        Assert.That(edges[1].Flow, Is.EqualTo(0),
            "TokenB inflow should be 0 because TokenB outflow was zeroed by quantization");

        // Sink-bound edges unchanged
        Assert.That(edges[2].Flow, Is.EqualTo(192), "TokenA→Sink unchanged");
    }

    /// <summary>
    /// When both tokens are reduced proportionally (same percentage), per-token scaling
    /// should produce the same result as the old total-based scaling.
    /// </summary>
    [Test]
    public void PropagateBackwards_MultiToken_EqualReduction_PreservesRatio()
    {
        int source = 1, mid = 2, sink = 3;
        int tokenA = 10, tokenB = 20;

        var edges = new List<FlowEdge>
        {
            new(source, mid, tokenA, 200) { Flow = 200 },
            new(source, mid, tokenB, 100) { Flow = 100 },
            new(mid, sink, tokenA, 192) { Flow = 192 },
            new(mid, sink, tokenB, 96) { Flow = 96 },
        };

        V2Pathfinder.PropagateQuantizationBackwards(edges, sink, source);

        Assert.That(edges[0].Flow, Is.EqualTo(192), "TokenA: 200 → 192");
        Assert.That(edges[1].Flow, Is.EqualTo(96), "TokenB: 100 → 96");
    }

    #endregion
}
