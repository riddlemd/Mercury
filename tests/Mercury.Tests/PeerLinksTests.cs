using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Peers;

namespace Mercury.Tests;

/// <summary>Shared machines for the peer-link tests: "studio" (this device) and "tower" (a remote), one member agent each.</summary>
internal static class PeerWorld
{
    public static readonly PeerMachine Studio = new("local", "Studio", "studio", ["scribe-mac"], IsLocal: true);
    public static readonly PeerMachine Tower = new("g1", "Tower", "tower", ["scribe-bot"]);
    public const string StudioUrl = "http://studio-addr:8642";
    public const string TowerUrl = "http://tower-addr:8642";

    public static MachinePeerState State(string hostId, string? address, ApiBind bind = ApiBind.Specific, bool? reachable = true,
        IEnumerable<string>? keys = null, IDictionary<string, PeerEntry>? peers = null, IDictionary<string, bool>? profileKeys = null) =>
        new(hostId, true, new Dictionary<string, PeerEntry>(peers ?? new Dictionary<string, PeerEntry>()),
            new HashSet<string>(keys ?? []), new Dictionary<string, bool>(profileKeys ?? new Dictionary<string, bool>()), address, bind, reachable);

    /// <summary>Both machines linked both ways, every key in place.</summary>
    public static Dictionary<string, MachinePeerState> Linked() => new()
    {
        ["local"] = State("local", StudioUrl, keys: ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_TOWER_KEY"],
            peers: new Dictionary<string, PeerEntry> { ["tower"] = new(TowerUrl) }, profileKeys: new Dictionary<string, bool> { ["scribe-mac"] = true }),
        ["g1"] = State("g1", TowerUrl, ApiBind.Any, keys: ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"],
            peers: new Dictionary<string, PeerEntry> { ["studio"] = new(StudioUrl) }, profileKeys: new Dictionary<string, bool> { ["scribe-bot"] = true }),
    };

    /// <summary>Studio serves its API on its own address with a key; tower has never been set up; neither knows the other.</summary>
    public static Dictionary<string, MachinePeerState> Fresh() => new()
    {
        ["local"] = State("local", StudioUrl, keys: ["API_SERVER_KEY", "API_SERVER_HOST"], profileKeys: new Dictionary<string, bool> { ["scribe-mac"] = false }),
        ["g1"] = State("g1", TowerUrl, ApiBind.Unset, reachable: false, profileKeys: new Dictionary<string, bool> { ["scribe-bot"] = false }),
    };

    public static PeerMachine[] Both => [Studio, Tower];

    /// <summary>The planner with peers opened on every network: these machines' addresses are not tailnet ones, so the default (Tailscale only) would block them.</summary>
    public static PeerPlan PlanAll(IReadOnlyList<PeerMachine> machines, IReadOnlyDictionary<string, MachinePeerState> states, IReadOnlySet<(string From, string To)>? refused = null) =>
        PeerPlanner.Plan(machines, states, refused, new PeerSettings(PeerBindMode.AllNetworks));
}

public class PeerNamesTests
{
    private static GroupMember Member(string machine, string? reach) => new("scribe", machine, [], reach ?? "");

    [Theory]
    [InlineData("Tower", "tower/scribe", "tower")]
    [InlineData("Tower", "Tower/scribe", "tower")]
    [InlineData("Tower", null, "tower")]
    [InlineData("Tower", "", "tower")]
    [InlineData("This device", "laptop/scribe", "laptop")]
    [InlineData("This device", null, null)]
    [InlineData("Big Box", "bad name/x", null)]
    [InlineData("Box", "Tower/scribe", "tower")]
    public void Given_a_member_When_its_peer_name_is_taken_Then_reach_wins_else_the_machine_label(string machine, string? reach, string? expected)
    {
        // When
        var name = PeerNames.For([Member(machine, reach)]);

        // Then
        Assert.Equal(expected, name);
    }

    [Fact]
    public void Given_two_members_on_a_machine_When_the_first_has_no_usable_reach_Then_the_second_names_the_peer()
    {
        // When
        var name = PeerNames.For([Member("This device", null), Member("This device", "laptop/scribe")]);

        // Then
        Assert.Equal("laptop", name);
    }

    [Theory]
    [InlineData("tower", "HERMES_PEER_TOWER_KEY")]
    [InlineData("my-box", "HERMES_PEER_MY_BOX_KEY")]
    [InlineData("box_2", "HERMES_PEER_BOX_2_KEY")]
    public void Given_a_peer_name_When_its_key_variable_is_named_Then_it_matches_hermes_peer(string peer, string expected) =>
        Assert.Equal(expected, PeerNames.KeyVar(peer));

    [Theory]
    [InlineData("http://Tower-Addr:8642/", "http://tower-addr:8642")]
    [InlineData(" http://tower-addr:8642 ", "http://tower-addr:8642")]
    [InlineData("http://tower-addr:8642/base/", "http://tower-addr:8642/base")]
    [InlineData("  not a url/ ", "not a url")]
    public void Given_a_url_When_normalized_Then_case_space_and_trailing_slash_dont_count(string url, string expected) =>
        Assert.Equal(expected, PeerNames.Normalize(url));

    [Theory]
    [InlineData("default", true)]
    [InlineData("Hermes", true)]
    [InlineData("scribe", false)]
    public void Given_a_profile_When_asked_if_it_is_the_root_Then_default_and_its_handle_are(string profile, bool root) =>
        Assert.Equal(root, PeerNames.IsRootProfile(profile));
}

public class PeerPlannerTests
{
    private static PeerLink Link(PeerPlan plan, string from, string to) => plan.Link(from, to)!;

    [Fact]
    public void Given_two_machines_set_up_both_ways_When_planned_Then_both_links_are_linked_and_nothing_is_written()
    {
        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, PeerWorld.Linked());

        // Then
        Assert.Equal(LinkStatus.Linked, Link(plan, "local", "g1").Status);
        Assert.Equal(LinkStatus.Linked, Link(plan, "g1", "local").Status);
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Blocked);
        Assert.True(plan.AllLinked);
        Assert.True(plan.IsLinked("local") && plan.IsLinked("g1"));
    }

    [Fact]
    public void Given_linked_machines_When_problems_are_asked_Then_there_are_none()
    {
        // When
        var problems = PeerWorld.PlanAll(PeerWorld.Both, PeerWorld.Linked()).Problems();

        // Then
        Assert.Empty(problems);
    }

    [Fact]
    public void Given_a_member_profile_without_a_key_When_problems_are_asked_Then_the_broken_direction_names_both_machines_and_why()
    {
        // Given: everything linked, but tower's member agent never got the API server key
        var states = PeerWorld.Linked();
        states["g1"] = states["g1"] with { ProfileKeys = new Dictionary<string, bool> { ["scribe-bot"] = false } };

        // When
        var problems = PeerWorld.PlanAll(PeerWorld.Both, states).Problems();

        // Then
        var line = Assert.Single(problems);
        Assert.StartsWith("Studio → Tower: ", line);
        Assert.Contains("scribe-bot", line);
    }

    [Fact]
    public void Given_an_offline_machine_When_problems_are_asked_Then_it_is_not_a_problem()
    {
        // Given
        var states = PeerWorld.Linked();
        states["g1"] = MachinePeerState.Offline("g1");

        // When
        var problems = PeerWorld.PlanAll(PeerWorld.Both, states).Problems();

        // Then
        Assert.Empty(problems);
    }

    [Fact]
    public void Given_fresh_machines_When_planned_Then_each_direction_is_missing_and_the_plan_sets_up_both_sides_then_restarts()
    {
        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, PeerWorld.Fresh());

        // Then
        var there = Link(plan, "local", "g1");
        Assert.Equal(LinkStatus.Missing, there.Status);
        Assert.Contains("Studio has no link to Tower", there.Reasons);
        Assert.Contains("Tower has no API server key", there.Reasons);
        Assert.Contains("Tower's API server listens only on that machine", there.Reasons);
        Assert.Contains("Tower's agent 'scribe-bot' has no API key of its own", there.Reasons);
        Assert.Equal(LinkStatus.Missing, Link(plan, "g1", "local").Status);
        Assert.False(plan.AllLinked);
        Assert.False(plan.IsLinked("g1"));
        var steps = plan.Steps.Select(s => (s.Kind, s.HostId, s.Peer, s.Profile)).ToList();
        Assert.Equal(
        [
            (PeerStepKind.CreateServerKey, "g1", null, null),
            (PeerStepKind.OpenServer, "g1", null, null),
            (PeerStepKind.ShareServerKey, "g1", null, "scribe-bot"),
            (PeerStepKind.ShareServerKey, "local", null, "scribe-mac"),
            (PeerStepKind.AddPeer, "local", "tower", null),
            (PeerStepKind.StorePeerKey, "local", "tower", null),
            (PeerStepKind.AddPeer, "g1", "studio", null),
            (PeerStepKind.StorePeerKey, "g1", "studio", null),
            (PeerStepKind.RestartGateway, "g1", null, null),
        ], steps);
        Assert.Equal(PeerWorld.TowerUrl, plan.Steps.Single(s => s is { Kind: PeerStepKind.AddPeer, HostId: "local" }).Url);
        Assert.Equal("g1", plan.Steps.Single(s => s is { Kind: PeerStepKind.StorePeerKey, HostId: "local" }).PeerHostId);
        Assert.Equal(PeerWorld.TowerUrl, plan.Steps.Single(s => s.Kind == PeerStepKind.RestartGateway).Url);
    }

    [Fact]
    public void Given_a_plan_When_its_steps_are_described_Then_they_name_the_setting_and_machine_but_no_value()
    {
        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, PeerWorld.Fresh());

        // Then
        var texts = plan.Steps.ToDictionary(s => (s.Kind, s.HostId), s => s.Text);
        Assert.Equal("Create an API server key (API_SERVER_KEY in .env)", texts[(PeerStepKind.CreateServerKey, "g1")]);
        Assert.Equal("Let other machines reach its API server (API_SERVER_HOST=0.0.0.0 in .env)", texts[(PeerStepKind.OpenServer, "g1")]);
        Assert.Equal("Add peer 'tower' at http://tower-addr:8642 (bot_peers in config.yaml)", texts[(PeerStepKind.AddPeer, "local")]);
        Assert.Equal("Store Tower's API server key as HERMES_PEER_TOWER_KEY (.env)", texts[(PeerStepKind.StorePeerKey, "local")]);
        Assert.Equal("Restart the gateway (running chats on Tower are interrupted)", texts[(PeerStepKind.RestartGateway, "g1")]);
        Assert.Equal("Give agent 'scribe-bot' the API server key (API_SERVER_KEY in its .env)",
            plan.Steps.Single(s => s is { Kind: PeerStepKind.ShareServerKey, HostId: "g1" }).Text);
        Assert.All(plan.Steps, s => Assert.Equal(s.HostId == "g1" ? "Tower" : "Studio", s.Machine));
    }

    [Fact]
    public void Given_a_peer_pointing_at_an_old_address_When_planned_Then_it_is_a_wrong_url_fixed_by_rewriting_entry_and_key()
    {
        // Given
        var states = PeerWorld.Linked();
        states["local"] = states["local"] with { Peers = new Dictionary<string, PeerEntry> { ["tower"] = new("http://old-addr:8642") } };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        var link = Link(plan, "local", "g1");
        Assert.Equal(LinkStatus.WrongUrl, link.Status);
        Assert.Equal("Studio points 'tower' at http://old-addr:8642, but Tower answers at http://tower-addr:8642", link.Reasons[0]);
        Assert.True(link.HasEntry);
        Assert.Equal([PeerStepKind.AddPeer, PeerStepKind.StorePeerKey], plan.Steps.Select(s => s.Kind));
        Assert.Equal(LinkStatus.Linked, Link(plan, "g1", "local").Status);
    }

    [Fact]
    public void Given_the_same_address_written_differently_When_planned_Then_it_counts_as_linked()
    {
        // Given
        var states = PeerWorld.Linked();
        states["local"] = states["local"] with { Peers = new Dictionary<string, PeerEntry> { ["tower"] = new("HTTP://Tower-Addr:8642/") } };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal(LinkStatus.Linked, Link(plan, "local", "g1").Status);
    }

    [Fact]
    public void Given_an_entry_without_its_key_When_planned_Then_only_the_key_is_stored()
    {
        // Given
        var states = PeerWorld.Linked();
        states["local"] = states["local"] with { KeysSet = new HashSet<string> { "API_SERVER_KEY", "API_SERVER_HOST" } };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        var link = Link(plan, "local", "g1");
        Assert.Equal(LinkStatus.KeyMissing, link.Status);
        Assert.Equal("Studio has no key for Tower", link.Reasons[0]);
        Assert.Equal([(PeerStepKind.StorePeerKey, "local")], plan.Steps.Select(s => (s.Kind, s.HostId)));
    }

    [Fact]
    public void Given_a_key_the_target_refused_in_a_test_When_planned_Then_it_is_key_refused_and_the_key_is_stored_again()
    {
        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, PeerWorld.Linked(), new HashSet<(string, string)> { ("local", "g1") });

        // Then
        var link = Link(plan, "local", "g1");
        Assert.Equal(LinkStatus.KeyRefused, link.Status);
        Assert.Equal("Tower refused the key Studio holds", link.Reasons[0]);
        Assert.Equal([(PeerStepKind.StorePeerKey, "local")], plan.Steps.Select(s => (s.Kind, s.HostId)));
        Assert.Equal(LinkStatus.Linked, Link(plan, "g1", "local").Status);
    }

    [Fact]
    public void Given_an_offline_machine_When_planned_Then_its_links_are_offline_and_nothing_touches_it()
    {
        // Given
        var states = PeerWorld.Fresh();
        states["g1"] = MachinePeerState.Offline("g1");

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal(LinkStatus.Offline, Link(plan, "local", "g1").Status);
        Assert.Equal("Tower is offline", Link(plan, "local", "g1").Reasons[0]);
        Assert.Equal(LinkStatus.Offline, Link(plan, "g1", "local").Status);
        Assert.Empty(plan.Steps);
        Assert.Contains("Tower is offline: link it when it's back", plan.Blocked);
        Assert.True(plan.IsLinked("local"));
    }

    [Fact]
    public void Given_a_machine_with_no_state_When_planned_Then_it_counts_as_offline()
    {
        // Given
        var states = PeerWorld.Linked();
        states.Remove("g1");

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal(LinkStatus.Offline, Link(plan, "g1", "local").Status);
        Assert.Equal("Tower is offline", Link(plan, "g1", "local").Reasons[0]);
    }

    [Fact]
    public void Given_a_read_problem_When_planned_Then_the_offline_reason_says_it()
    {
        // Given
        var states = PeerWorld.Linked();
        states["g1"] = MachinePeerState.Offline("g1", "couldn't read its settings (timeout)");

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal("Tower: couldn't read its settings (timeout)", Link(plan, "local", "g1").Reasons[0]);
    }

    [Fact]
    public void Given_a_target_whose_address_is_unknown_When_planned_Then_nothing_points_at_it_and_the_plan_says_why()
    {
        // Given
        var states = PeerWorld.Fresh();
        states["g1"] = states["g1"] with { Address = null };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Contains("Tower's address is unknown", Link(plan, "local", "g1").Reasons);
        Assert.DoesNotContain(plan.Steps, s => s.PeerHostId == "g1");
        Assert.Contains("Can't tell Tower's address, so no machine can be pointed at it", plan.Blocked);
        Assert.Contains(plan.Steps, s => s is { Kind: PeerStepKind.AddPeer, HostId: "g1", Peer: "studio" });
    }

    [Fact]
    public void Given_a_target_set_to_listen_that_doesnt_answer_When_planned_Then_it_is_not_ready_and_blocked()
    {
        // Given
        var states = PeerWorld.Linked();
        states["g1"] = states["g1"] with { Reachable = false };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        var link = Link(plan, "local", "g1");
        Assert.Equal(LinkStatus.NotReady, link.Status);
        Assert.Equal("Tower's API server doesn't answer at http://tower-addr:8642", link.Reasons[0]);
        Assert.Empty(plan.Steps);
        Assert.Contains("Tower's API server doesn't answer at http://tower-addr:8642 although it is set to listen; check that machine (gateway running, firewall)", plan.Blocked);
    }

    [Fact]
    public void Given_a_target_bound_to_loopback_When_planned_Then_it_is_opened_and_restarted()
    {
        // Given
        var states = PeerWorld.Linked();
        states["g1"] = states["g1"] with { Bind = ApiBind.Loopback, Reachable = false };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal(LinkStatus.NotReady, Link(plan, "local", "g1").Status);
        Assert.Equal(["Tower's API server listens only on that machine"], Link(plan, "local", "g1").Reasons);
        Assert.Equal([(PeerStepKind.OpenServer, "g1"), (PeerStepKind.RestartGateway, "g1")], plan.Steps.Select(s => (s.Kind, s.HostId)));
    }

    [Fact]
    public void Given_a_target_without_a_server_key_but_bound_When_planned_Then_a_key_is_made_every_sender_stores_it_and_it_restarts()
    {
        // Given
        var states = PeerWorld.Linked();
        states["g1"] = states["g1"] with { KeysSet = new HashSet<string> { "API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY" }, Reachable = false };

        // When
        var plan = PeerWorld.PlanAll(PeerWorld.Both, states);

        // Then
        Assert.Equal(LinkStatus.NotReady, Link(plan, "local", "g1").Status);
        Assert.Equal(["Tower has no API server key"], Link(plan, "local", "g1").Reasons);
        Assert.Equal(
            [(PeerStepKind.CreateServerKey, "g1"), (PeerStepKind.StorePeerKey, "local"), (PeerStepKind.RestartGateway, "g1")],
            plan.Steps.Select(s => (s.Kind, s.HostId)));
        Assert.Empty(plan.Blocked);
    }

    [Fact]
    public void Given_a_member_on_the_default_profile_When_planned_Then_its_root_key_serves_it_and_no_profile_key_is_asked()
    {
        // Given
        var tower = PeerWorld.Tower with { Profiles = ["default"] };
        var states = PeerWorld.Linked();
        states["g1"] = states["g1"] with { ProfileKeys = new Dictionary<string, bool>() };

        // When
        var plan = PeerWorld.PlanAll([PeerWorld.Studio, tower], states);

        // Then
        Assert.Equal(LinkStatus.Linked, Link(plan, "local", "g1").Status);
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void Given_one_machine_When_planned_Then_there_is_nothing_to_link()
    {
        // When
        var plan = PeerWorld.PlanAll([PeerWorld.Studio], PeerWorld.Linked());

        // Then
        Assert.Empty(plan.Links);
        Assert.Empty(plan.Steps);
        Assert.False(plan.AllLinked);
        Assert.True(plan.IsLinked("local"));
    }

    [Fact]
    public void Given_three_machines_When_planned_Then_every_ordered_pair_is_a_link()
    {
        // Given
        var lab = new PeerMachine("g2", "Lab", "lab", ["scribe-lin"]);
        var states = PeerWorld.Linked();
        states["g2"] = PeerWorld.State("g2", "http://lab-addr:8642", keys: ["API_SERVER_KEY", "API_SERVER_HOST"], profileKeys: new Dictionary<string, bool> { ["scribe-lin"] = true });

        // When
        var plan = PeerWorld.PlanAll([PeerWorld.Studio, PeerWorld.Tower, lab], states);

        // Then
        Assert.Equal(6, plan.Links.Count);
        Assert.Equal(4, plan.Links.Count(l => l.Status == LinkStatus.Missing));
        Assert.False(plan.IsLinked("local"));
        Assert.Equal(8, plan.Steps.Count);
    }

    [Fact]
    public void Given_a_target_two_machines_point_at_When_planned_Then_it_is_prepared_once()
    {
        // Given
        var lab = new PeerMachine("g2", "Lab", "lab", ["scribe-lin"]);
        var states = PeerWorld.Linked();
        states["g2"] = PeerWorld.State("g2", "http://lab-addr:8642", keys: ["API_SERVER_KEY", "API_SERVER_HOST"], profileKeys: new Dictionary<string, bool> { ["scribe-lin"] = false });

        // When
        var plan = PeerWorld.PlanAll([PeerWorld.Studio, PeerWorld.Tower, lab], states);

        // Then
        Assert.Single(plan.Steps, s => s.Kind == PeerStepKind.ShareServerKey);
    }

    [Fact]
    public void Given_a_link_When_its_label_is_read_Then_it_is_plain_words()
    {
        // When
        var labels = Enum.GetValues<LinkStatus>().Select(s => new PeerLink("a", "b", s, [], false).Label);

        // Then
        Assert.Equal(["Linked", "Not linked", "Wrong address", "Key missing", "Key refused", "Not ready", "Offline"], labels);
    }
}

public class PeerConfigTextTests
{
    private const string Config = """
        model:
          default: some-model
        bot_peers:
          tower:
            url: http://tower-addr:8642
            note: Linked by Mercury
          lab:
            url: http://lab-addr:8642
        display:
          language: en
        """;

    [Fact]
    public void Given_a_peer_among_others_When_removed_Then_only_its_block_goes()
    {
        // When
        var text = PeerConfigText.RemovePeer(Config, "tower");

        // Then
        Assert.Equal("""
            model:
              default: some-model
            bot_peers:
              lab:
                url: http://lab-addr:8642
            display:
              language: en
            """, text);
    }

    [Fact]
    public void Given_the_last_peer_When_removed_Then_the_section_is_left_empty()
    {
        // Given
        var once = PeerConfigText.RemovePeer(Config, "tower")!;

        // When
        var text = PeerConfigText.RemovePeer(once, "lab");

        // Then
        Assert.Equal("""
            model:
              default: some-model
            bot_peers: {}
            display:
              language: en
            """, text);
    }

    [Fact]
    public void Given_a_peer_at_the_end_of_the_file_When_removed_Then_the_file_ends_cleanly()
    {
        // When
        var text = PeerConfigText.RemovePeer("a: 1\nbot_peers:\n  tower:\n    url: http://x:1\n", "tower");

        // Then
        Assert.Equal("a: 1\nbot_peers: {}\n", text);
    }

    [Theory]
    [InlineData("a: 1\n")]
    [InlineData("a: 1\nbot_peers: {}\n")]
    [InlineData("a: 1\nbot_peers:\n  lab:\n    url: http://x:1\n")]
    public void Given_no_such_peer_When_removed_Then_the_text_is_unchanged(string yaml) =>
        Assert.Equal(yaml, PeerConfigText.RemovePeer(yaml, "tower"));

    [Fact]
    public void Given_a_quoted_name_and_an_inline_entry_When_removed_Then_both_shapes_are_found()
    {
        // When
        var quoted = PeerConfigText.RemovePeer("bot_peers:\n  'tower':\n    url: x\n  lab: {url: y}\n", "tower");
        var inline = PeerConfigText.RemovePeer("bot_peers:\n  lab: {url: y}\n  tower: {url: x}\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n  lab: {url: y}\n", quoted);
        Assert.Equal("bot_peers:\n  lab: {url: y}\n", inline);
    }

    [Fact]
    public void Given_a_peer_whose_name_starts_another_When_removed_Then_the_other_stays()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n  tower2:\n    url: x\n  tower:\n    url: y\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n  tower2:\n    url: x\n", text);
    }

    [Fact]
    public void Given_peers_written_in_flow_style_When_removed_Then_it_declines_rather_than_guess()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers: {tower: {url: x}}\n", "tower");

        // Then
        Assert.Null(text);
    }

    [Fact]
    public void Given_blank_lines_and_comments_inside_the_section_When_removed_Then_the_entrys_own_lines_go()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n  # peers\n  tower:\n    url: x\n\n    note: y\n  lab:\n    url: z\nnext: 1\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n  # peers\n  lab:\n    url: z\nnext: 1\n", text);
    }

    [Fact]
    public void Given_a_deeper_comment_first_When_removed_Then_the_entries_indent_still_comes_from_an_entry()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n    # note\n  tower:\n    url: x\n  lab:\n    url: y\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n    # note\n  lab:\n    url: y\n", text);
    }

    [Fact]
    public void Given_a_setting_inside_another_peer_named_like_the_peer_When_removed_Then_only_the_entry_goes()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n  lab:\n    tower: 1\n  tower:\n    url: x\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n  lab:\n    tower: 1\n", text);
    }

    [Fact]
    public void Given_blank_lines_between_entries_When_one_is_removed_Then_its_trailing_blank_goes_with_it()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n  tower:\n    url: x\n\n  lab:\n    url: y\n", "tower");

        // Then
        Assert.Equal("bot_peers:\n  lab:\n    url: y\n", text);
    }

    [Fact]
    public void Given_a_section_head_with_a_comment_When_removed_Then_the_comment_doesnt_count_as_flow_style()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers: # mine\n  tower:\n    url: x\n", "tower");

        // Then
        Assert.Equal("bot_peers: {}\n", text);
    }

    [Fact]
    public void Given_only_a_comment_left_When_the_last_peer_is_removed_Then_the_section_is_an_empty_mapping()
    {
        // When
        var text = PeerConfigText.RemovePeer("bot_peers:\n  # peers\n  tower:\n    url: x\n", "tower");

        // Then
        Assert.Equal("bot_peers: {}\n", text);
    }

    [Fact]
    public void Given_a_nested_key_named_bot_peers_When_removed_Then_only_the_top_level_section_counts()
    {
        // When
        var text = PeerConfigText.RemovePeer("other:\n  bot_peers:\n    tower:\n      url: x\n", "tower");

        // Then
        Assert.Equal("other:\n  bot_peers:\n    tower:\n      url: x\n", text);
    }
}

/// <summary>Records what the reader asks; answers from a <see cref="MemoryPeerMachine"/>.</summary>
public class PeerStateReaderTests
{
    private static MemoryPeerMachine Tower() => new("tower-addr")
    {
        Env = { ["API_SERVER_KEY"] = "k-tower-0123456789abcdef", ["API_SERVER_HOST"] = "0.0.0.0", ["HERMES_PEER_STUDIO_KEY"] = "k-studio" },
        ProfileEnv = { ["scribe-bot"] = new() { ["API_SERVER_KEY"] = "k-tower-0123456789abcdef" } },
        Peers = { ["studio"] = new(PeerWorld.StudioUrl, "Linked by Mercury") },
    };

    [Fact]
    public async Task Given_a_set_up_machine_When_read_Then_peers_key_presence_profile_keys_address_and_reach_come_back()
    {
        // Given
        var tower = Tower();
        tower.Start();
        var net = new MemoryPeerNetwork { ["http://tower-addr:8642"] = tower };

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, online: true, fallbackHost: "tower-addr", net);

        // Then
        Assert.True(state.Online);
        Assert.Equal(PeerWorld.StudioUrl, state.Peers["studio"].Url);
        Assert.Equal("Linked by Mercury", state.Peers["studio"].Note);
        Assert.Equal(["API_SERVER_HOST", "API_SERVER_KEY", "HERMES_PEER_STUDIO_KEY"], state.KeysSet.Order());
        Assert.True(state.ProfileKeys["scribe-bot"]);
        Assert.Equal((ApiBind.Any, "http://tower-addr:8642", (bool?)true), (state.Bind, state.Address, state.Reachable));
        Assert.Equal(["API_SERVER_HOST"], tower.Revealed);
    }

    [Fact]
    public async Task Given_a_machine_bound_to_one_address_and_port_When_read_Then_that_address_is_used()
    {
        // Given
        var tower = Tower();
        tower.Env["API_SERVER_HOST"] = "specific-addr";
        tower.Env["API_SERVER_PORT"] = "8700";

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.Equal((ApiBind.Specific, "http://specific-addr:8700", (bool?)false), (state.Bind, state.Address, state.Reachable));
        Assert.Equal(["API_SERVER_HOST", "API_SERVER_PORT"], tower.Revealed);
    }

    [Theory]
    [InlineData("127.0.0.1", ApiBind.Loopback)]
    [InlineData("localhost", ApiBind.Loopback)]
    [InlineData("::1", ApiBind.Loopback)]
    [InlineData("::", ApiBind.Any)]
    [InlineData("  ", ApiBind.Unset)]
    public async Task Given_a_bind_setting_When_read_Then_it_is_classified_and_the_connection_host_is_the_address(string host, ApiBind bind)
    {
        // Given
        var tower = Tower();
        tower.Env["API_SERVER_HOST"] = host;

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.Equal((bind, "http://tower-addr:8642"), (state.Bind, state.Address));
    }

    [Fact]
    public async Task Given_no_bind_setting_and_a_config_port_When_read_Then_unset_bind_and_the_config_port()
    {
        // Given
        var tower = Tower();
        tower.Env.Remove("API_SERVER_HOST");
        tower.ConfigPort = 9001;

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.Equal((ApiBind.Unset, "http://tower-addr:9001"), (state.Bind, state.Address));
        Assert.Empty(tower.Revealed);
    }

    [Fact]
    public async Task Given_no_address_to_go_on_When_read_Then_the_address_is_unknown_and_nothing_is_probed()
    {
        // Given
        var tower = Tower();
        var net = new MemoryPeerNetwork();

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, fallbackHost: null, net);

        // Then
        Assert.Null(state.Address);
        Assert.Null(state.Reachable);
        Assert.Empty(net.Probed);
    }

    [Fact]
    public async Task Given_a_blank_fallback_host_When_read_Then_the_address_is_unknown()
    {
        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, Tower(), true, fallbackHost: " ", new MemoryPeerNetwork());

        // Then
        Assert.Null(state.Address);
    }

    [Fact]
    public async Task Given_a_profile_key_listed_but_empty_When_read_Then_it_counts_as_missing()
    {
        // Given
        var tower = Tower();
        tower.ProfileEnv["scribe-bot"]["API_SERVER_KEY"] = "";

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.False(state.ProfileKeys["scribe-bot"]);
    }

    [Fact]
    public async Task Given_an_ipv6_address_When_read_Then_the_url_brackets_it()
    {
        // Given
        var tower = Tower();
        tower.Env["API_SERVER_HOST"] = "2001:db8::5";

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, null, new MemoryPeerNetwork());

        // Then
        Assert.Equal("http://[2001:db8::5]:8642", state.Address);
    }

    [Fact]
    public async Task Given_an_offline_machine_When_read_Then_nothing_is_asked()
    {
        // Given
        var tower = Tower();

        // When
        var offline = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, online: false, "tower-addr", new MemoryPeerNetwork());
        var noApi = await PeerStateReader.ReadAsync(PeerWorld.Tower, null, online: true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.False(offline.Online);
        Assert.False(noApi.Online);
        Assert.Empty(tower.Calls);
    }

    [Fact]
    public async Task Given_a_machine_that_fails_a_read_When_read_Then_it_counts_offline_with_the_reason()
    {
        // Given
        var tower = Tower();
        tower.FailOn = call => call.StartsWith("env", StringComparison.Ordinal);

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.False(state.Online);
        Assert.Equal("couldn't read its settings (env failed)", state.Problem);
    }

    [Fact]
    public async Task Given_a_rate_limited_reveal_When_read_Then_it_waits_and_tries_again()
    {
        // Given
        var tower = Tower();
        tower.RateLimitReveals = 2;
        var waits = new List<TimeSpan>();

        // When
        var state = await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork(),
            (t, _) => { waits.Add(t); return Task.CompletedTask; });

        // Then
        Assert.Equal(ApiBind.Any, state.Bind);
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)], waits);
    }

    [Fact]
    public async Task Given_a_machine_When_read_Then_no_secret_is_ever_revealed()
    {
        // Given
        var tower = Tower();
        tower.Env["API_SERVER_PORT"] = "8642";

        // When
        await PeerStateReader.ReadAsync(PeerWorld.Tower, tower, true, "tower-addr", new MemoryPeerNetwork());

        // Then
        Assert.All(tower.Revealed, key => Assert.Contains(key, new[] { "API_SERVER_HOST", "API_SERVER_PORT" }));
    }
}

public class PeerLinkExecutorTests
{
    private const string StudioKey = "k-studio-0123456789abcdef";

    private sealed class World
    {
        public readonly MemoryPeerMachine Studio = new("studio-addr")
        {
            Env = { ["API_SERVER_KEY"] = StudioKey, ["API_SERVER_HOST"] = "studio-addr" },
        };
        public readonly MemoryPeerMachine Tower = new("tower-addr");
        public readonly MemoryPeerNetwork Net = new();
        public readonly List<TimeSpan> Waits = [];
        private int _keys;

        public World()
        {
            Studio.Start();
            Tower.Start();
            Net[PeerWorld.StudioUrl] = Studio;
            Net[PeerWorld.TowerUrl] = Tower;
        }

        public IPeerMachineApi? Api(string host) => host switch { "local" => Studio, "g1" => Tower, _ => null };

        public async Task<PeerPlan> PlanAsync(IReadOnlySet<(string, string)>? refused = null)
        {
            var studio = await PeerStateReader.ReadAsync(PeerWorld.Studio, Studio, true, "studio-addr", Net, NoWait);
            var tower = await PeerStateReader.ReadAsync(PeerWorld.Tower, Tower, true, "tower-addr", Net, NoWait);
            return PeerWorld.PlanAll(PeerWorld.Both, new Dictionary<string, MachinePeerState> { ["local"] = studio, ["g1"] = tower }, refused);
        }

        public PeerLinkExecutor Executor() => new(Api, Net, ct => PlanAsync(), () => $"new-key-{++_keys:D2}-0123456789abcdef",
            (t, _) => { Waits.Add(t); return Task.CompletedTask; });

        private static Task NoWait(TimeSpan t, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Given_fresh_machines_When_linked_Then_both_sides_hold_matching_keys_and_the_read_back_says_linked()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        var seen = new List<(int, StepState)>();

        // When
        var result = await w.Executor().LinkAsync(plan, p => seen.Add((p.Index, p.State)));

        // Then
        Assert.True(result.Ok, result.Problem);
        Assert.Equal("new-key-01-0123456789abcdef", w.Tower.Env["API_SERVER_KEY"]);
        Assert.Equal("0.0.0.0", w.Tower.Env["API_SERVER_HOST"]);
        Assert.Equal(w.Tower.Env["API_SERVER_KEY"], w.Tower.ProfileEnv["scribe-bot"]["API_SERVER_KEY"]);
        Assert.Equal(StudioKey, w.Studio.ProfileEnv["scribe-mac"]["API_SERVER_KEY"]);
        Assert.Equal(PeerWorld.TowerUrl, w.Studio.Peers["tower"].Url);
        Assert.Equal("Linked by Mercury", w.Studio.Peers["tower"].Note);
        Assert.Equal(w.Tower.Env["API_SERVER_KEY"], w.Studio.Env["HERMES_PEER_TOWER_KEY"]);
        Assert.Equal(PeerWorld.StudioUrl, w.Tower.Peers["studio"].Url);
        Assert.Equal(StudioKey, w.Tower.Env["HERMES_PEER_STUDIO_KEY"]);
        Assert.Equal(1, w.Tower.Restarts);
        Assert.Equal(0, w.Studio.Restarts);
        Assert.True(result.Verified!.AllLinked);
        Assert.Equal(plan.Steps.Count * 2, seen.Count);
        Assert.Equal(Enumerable.Range(0, plan.Steps.Count).SelectMany(i => new[] { (i, StepState.Running), (i, StepState.Done) }), seen);
        Assert.Equal(["API_SERVER_KEY"], w.Studio.Revealed.Where(k => k == "API_SERVER_KEY"));
        Assert.DoesNotContain("API_SERVER_KEY", w.Tower.Revealed);
    }

    [Fact]
    public async Task Given_a_run_When_it_reports_Then_no_key_value_reaches_a_progress_line_or_result()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        var lines = new List<string>();

        // When
        var result = await w.Executor().LinkAsync(plan, p => lines.Add($"{p} {p.Step} {p.Detail}"));

        // Then
        var text = string.Join("\n", lines) + result;
        Assert.DoesNotContain(StudioKey, text);
        Assert.DoesNotContain("new-key-01", text);
    }

    [Fact]
    public async Task Given_a_restart_When_the_api_server_comes_back_late_Then_the_executor_polls_health_until_it_answers()
    {
        // Given
        var w = new World();
        w.Tower.HealthyAfterProbes = 3;
        var plan = await w.PlanAsync();

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.True(result.Ok, result.Problem);
        Assert.Equal(3, w.Waits.Count(t => t == TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Given_a_restart_When_the_api_server_never_answers_Then_the_step_fails_with_the_reason()
    {
        // Given
        var w = new World();
        w.Tower.HealthyAfterProbes = int.MaxValue;
        var plan = await w.PlanAsync();

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.False(result.Ok);
        var last = result.Steps.Last();
        Assert.Equal((PeerStepKind.RestartGateway, StepState.Failed), (last.Step.Kind, last.State));
        Assert.Equal("Tower restarted, but its API server didn't answer at http://tower-addr:8642 within 2 minutes", last.Detail);
        Assert.Equal(41, w.Waits.Count(t => t == TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Given_a_step_that_fails_When_linked_Then_the_rest_are_skipped_and_the_reason_is_kept()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        w.Studio.FailOn = call => call == "merge-config";

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.False(result.Ok);
        var failed = result.Steps.Single(s => s.State == StepState.Failed);
        Assert.Equal(PeerStepKind.AddPeer, failed.Step.Kind);
        Assert.Equal("merge-config failed", failed.Detail);
        Assert.Equal("Studio: Add peer 'tower' at http://tower-addr:8642 (bot_peers in config.yaml): merge-config failed", result.Problem);
        Assert.All(result.Steps.Where(s => s.Index > failed.Index), s => Assert.Equal(StepState.Skipped, s.State));
        Assert.Equal(0, w.Tower.Restarts);
        Assert.NotNull(result.Verified);
    }

    [Fact]
    public async Task Given_a_target_whose_key_cant_be_read_When_linked_Then_the_store_step_fails_plainly()
    {
        // Given
        var w = new World();
        w.Tower.Env["API_SERVER_KEY"] = "k-tower-0123456789abcdef";
        w.Tower.Env["API_SERVER_HOST"] = "0.0.0.0";
        w.Tower.Start();
        var plan = await w.PlanAsync();
        w.Tower.Env.Remove("API_SERVER_KEY");

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.False(result.Ok);
        Assert.Contains(result.Steps, s => s.State == StepState.Failed && s.Detail == "Tower has no API server key to share");
    }

    [Fact]
    public async Task Given_a_rate_limited_key_read_When_linked_Then_it_waits_and_carries_on()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        w.Studio.RateLimitReveals = 1;

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.True(result.Ok, result.Problem);
        Assert.Contains(TimeSpan.FromSeconds(7), w.Waits);
    }

    [Fact]
    public async Task Given_reveals_that_stay_rate_limited_When_linked_Then_it_gives_up_after_six_tries()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        w.Studio.RateLimitReveals = 100;

        // When
        var result = await w.Executor().LinkAsync(plan);

        // Then
        Assert.False(result.Ok);
        Assert.Equal(5, w.Waits.Count(t => t == TimeSpan.FromSeconds(7)));
        Assert.Contains(result.Steps, s => s.State == StepState.Failed && s.Detail == "Studio is limiting key reads; try again in a minute");
    }

    [Fact]
    public async Task Given_an_empty_plan_When_linked_Then_nothing_is_written_and_it_still_verifies()
    {
        // Given
        var w = new World();
        var plan = await w.PlanAsync();
        await w.Executor().LinkAsync(plan);
        var writes = w.Studio.Calls.Count + w.Tower.Calls.Count;
        var linked = await w.PlanAsync();
        var (studioBefore, towerBefore) = (w.Studio.Calls.Count, w.Tower.Calls.Count);

        // When
        var result = await w.Executor().LinkAsync(linked);

        // Then
        Assert.True(result.Ok);
        Assert.Empty(result.Steps);
        Assert.True(result.Verified!.AllLinked);
        Assert.True(writes > 0);
        Assert.DoesNotContain(w.Studio.Calls.Skip(studioBefore).Concat(w.Tower.Calls.Skip(towerBefore)), c => c.StartsWith("set", StringComparison.Ordinal) || c == "merge-config");
    }

    [Fact]
    public async Task Given_a_link_When_unlinked_Then_the_entry_and_key_go_and_the_read_back_shows_it_missing()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());

        // When
        var result = await w.Executor().UnlinkAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.True(result.Ok, result.Problem);
        Assert.False(w.Studio.Peers.ContainsKey("tower"));
        Assert.False(w.Studio.Env.ContainsKey("HERMES_PEER_TOWER_KEY"));
        Assert.Equal(LinkStatus.Missing, result.Verified!.Link("local", "g1")!.Status);
        Assert.Equal(LinkStatus.Linked, result.Verified.Link("g1", "local")!.Status);
        Assert.Equal(0, w.Studio.Restarts);
    }

    [Fact]
    public async Task Given_a_link_without_a_key_When_unlinked_Then_the_missing_key_is_no_error()
    {
        // Given
        var w = new World();
        w.Studio.Peers["tower"] = new(PeerWorld.TowerUrl);

        // When
        var result = await w.Executor().UnlinkAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.True(result.Ok, result.Problem);
        Assert.False(w.Studio.Peers.ContainsKey("tower"));
    }

    [Fact]
    public async Task Given_a_config_it_cant_edit_safely_When_unlinked_Then_nothing_is_written()
    {
        // Given
        var w = new World();
        w.Studio.Peers["tower"] = new(PeerWorld.TowerUrl);
        w.Studio.Env["HERMES_PEER_TOWER_KEY"] = "k";
        w.Studio.RawOverride = "bot_peers: {tower: {url: x}}\n";

        // When
        var result = await w.Executor().UnlinkAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.False(result.Ok);
        Assert.Equal("Studio's config.yaml lists its peers in a form Mercury won't rewrite; remove 'tower' there by hand", result.Problem);
        Assert.True(w.Studio.Env.ContainsKey("HERMES_PEER_TOWER_KEY"));
        Assert.DoesNotContain("set-raw", w.Studio.Calls);
    }

    [Fact]
    public async Task Given_an_offline_machine_When_unlinked_Then_it_says_so()
    {
        // Given
        var w = new World();
        var executor = new PeerLinkExecutor(_ => null, w.Net, _ => w.PlanAsync());

        // When
        var result = await executor.UnlinkAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal("Studio isn't connected", result.Problem);
    }

    [Fact]
    public async Task Given_a_working_link_When_tested_Then_it_reads_the_bot_chat_lookup_with_the_stored_key_and_never_sends()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal(PeerTestOutcome.Works, test.Outcome);
        Assert.Equal("Studio reaches Tower: scribe-bot answered (checked from this Mac)", test.Text);
        Assert.Equal([("http://tower-addr:8642", "scribe-bot")], w.Net.Lookups);
        Assert.Empty(w.Net.Sends);
    }

    [Fact]
    public async Task Given_a_link_holding_a_stale_key_When_tested_Then_it_is_refused()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());
        w.Studio.Env["HERMES_PEER_TOWER_KEY"] = "stale-key-0123456789";

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal(PeerTestOutcome.KeyRefused, test.Outcome);
        Assert.Equal("Tower refused the key Studio holds for it (scribe-bot)", test.Text);
    }

    [Fact]
    public async Task Given_a_profile_the_target_doesnt_serve_When_tested_Then_it_says_not_served()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());
        w.Tower.Served.Remove("scribe-bot");

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal(PeerTestOutcome.NotServed, test.Outcome);
        Assert.Equal("Tower doesn't serve agent 'scribe-bot' to peers", test.Text);
    }

    [Fact]
    public async Task Given_a_root_profile_member_When_tested_Then_the_lookup_goes_to_the_base_url()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower with { Profiles = ["default"] });

        // Then
        Assert.Equal(PeerTestOutcome.Works, test.Outcome);
        Assert.Equal([("http://tower-addr:8642", (string?)null)], w.Net.Lookups.Select(l => (l.Url, l.Profile)));
    }

    [Fact]
    public async Task Given_untestable_links_When_tested_Then_each_says_what_is_missing()
    {
        // Given
        var w = new World();
        var executor = w.Executor();

        // When
        var noLink = await executor.TestAsync(PeerWorld.Studio, PeerWorld.Tower);
        w.Studio.Peers["tower"] = new(PeerWorld.TowerUrl);
        var noKey = await executor.TestAsync(PeerWorld.Studio, PeerWorld.Tower);
        w.Studio.Env["HERMES_PEER_TOWER_KEY"] = "k-0123456789abcdef";
        w.Studio.Peers["tower"] = new("http://nowhere:1");
        var unreachable = await executor.TestAsync(PeerWorld.Studio, PeerWorld.Tower);
        var lookupsWhileUnreachable = w.Net.Lookups.Count;
        w.Studio.Peers["tower"] = new("");
        var emptyUrl = await executor.TestAsync(PeerWorld.Studio, PeerWorld.Tower);
        var offline = await new PeerLinkExecutor(_ => null, w.Net, _ => w.PlanAsync()).TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal((PeerTestOutcome.NoLink, "Studio has no link to Tower"), (noLink.Outcome, noLink.Text));
        Assert.Equal((PeerTestOutcome.NoKey, "Studio has no key for Tower"), (noKey.Outcome, noKey.Text));
        Assert.Equal((PeerTestOutcome.Unreachable, "Tower doesn't answer at http://nowhere:1 (checked from this Mac)"), (unreachable.Outcome, unreachable.Text));
        Assert.Equal((PeerTestOutcome.Failed, "Studio isn't connected"), (offline.Outcome, offline.Text));
        Assert.Equal(0, lookupsWhileUnreachable);
        Assert.Equal(PeerTestOutcome.NoLink, emptyUrl.Outcome);
        Assert.Empty(w.Net.Sends);
    }

    [Fact]
    public async Task Given_a_lookup_answering_an_odd_status_When_tested_Then_it_reports_the_status()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());
        w.Tower.LookupStatus = 503;

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal((PeerTestOutcome.Failed, "Tower answered HTTP 503 for scribe-bot"), (test.Outcome, test.Text));
    }

    [Fact]
    public async Task Given_a_lookup_that_gets_no_answer_When_tested_Then_it_is_unreachable()
    {
        // Given
        var w = new World();
        await w.Executor().LinkAsync(await w.PlanAsync());
        w.Tower.LookupStatus = 0;

        // When
        var test = await w.Executor().TestAsync(PeerWorld.Studio, PeerWorld.Tower);

        // Then
        Assert.Equal(PeerTestOutcome.Unreachable, test.Outcome);
    }

    [Fact]
    public void Given_new_keys_When_made_Then_they_are_long_random_hex()
    {
        // When
        var a = PeerLinkExecutor.NewKey();
        var b = PeerLinkExecutor.NewKey();

        // Then
        Assert.Equal(64, a.Length);
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.NotEqual(a, b);
    }
}

public class DashboardPeerApiTests
{
    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, string? Body, string? Home)> Sent = [];
        public Func<string, JsonNode?> Answer = _ => null;
        public Func<string, Exception?> Throw = _ => null;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Sent.Add(("GET", path, null, profileHome));
            if (Throw(path) is { } e) throw e;
            return Task.FromResult(new RestResponse(Answer(path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Sent.Add((method.Method, path, body?.ToJsonString(), profileHome));
            if (Throw(path) is { } e) throw e;
            return Task.FromResult(Answer(path));
        }

        public void Dispose() { }
    }

    private static (DashboardPeerApi Api, Rest Http) Make()
    {
        var rest = new Rest();
        return (new DashboardPeerApi(rest, p => p == "default" ? "/h/root" : $"/h/{p}"), rest);
    }

    [Fact]
    public async Task Given_the_root_config_When_read_Then_it_asks_the_default_profile_with_its_home()
    {
        // Given
        var (api, rest) = Make();
        rest.Answer = _ => JsonNode.Parse("""{"bot_peers":{"tower":{"url":"u"}}}""");

        // When
        var config = await api.ConfigAsync();

        // Then
        Assert.Equal("u", config!["bot_peers"]!["tower"]!["url"]!.GetValue<string>());
        Assert.Equal(("GET", "/api/config?profile=default", (string?)null, "/h/root"), rest.Sent.Single());
    }

    [Fact]
    public async Task Given_env_rows_When_key_presence_is_read_Then_only_is_set_is_kept()
    {
        // Given
        var (api, rest) = Make();
        rest.Answer = _ => JsonNode.Parse("""{"API_SERVER_KEY":{"is_set":true,"redacted_value":"abc…xyz"},"OTHER":{"is_set":false},"BAD":3}""");

        // When
        var keys = await api.KeysSetAsync("scribe");

        // Then
        Assert.Equal(new Dictionary<string, bool> { ["API_SERVER_KEY"] = true, ["OTHER"] = false }, keys);
        Assert.Equal(("GET", "/api/env?profile=scribe", (string?)null, "/h/scribe"), rest.Sent.Single());
    }

    [Fact]
    public async Task Given_a_reveal_When_called_Then_it_posts_key_and_profile_and_maps_404_and_429()
    {
        // Given
        var (api, rest) = Make();
        rest.Answer = _ => JsonNode.Parse("""{"key":"API_SERVER_HOST","value":"0.0.0.0"}""");

        // When
        var value = await api.RevealAsync("API_SERVER_HOST", "default");
        rest.Throw = _ => new GatewayRpcException("POST /api/env/reveal", 404, "not found");
        var missing = await api.RevealAsync("API_SERVER_HOST", "default");
        rest.Throw = _ => new GatewayRpcException("POST /api/env/reveal", 429, "Too many");

        // Then
        Assert.Equal("0.0.0.0", value);
        Assert.Null(missing);
        await Assert.ThrowsAsync<PeerRateLimitedException>(() => api.RevealAsync("API_SERVER_HOST", "default"));
        Assert.Equal(("POST", "/api/env/reveal?profile=default", """{"key":"API_SERVER_HOST","profile":"default"}""", "/h/root"), rest.Sent[0]);
        rest.Throw = _ => null;
        await api.RevealAsync("API_SERVER_KEY", "scribe");
        Assert.Equal(("POST", "/api/env/reveal?profile=scribe", """{"key":"API_SERVER_KEY","profile":"scribe"}""", "/h/scribe"), rest.Sent[^1]);
    }

    [Fact]
    public async Task Given_writes_When_called_Then_each_goes_to_its_route_with_the_profile()
    {
        // Given
        var (api, rest) = Make();
        rest.Answer = path => path.StartsWith("/api/config/raw", StringComparison.Ordinal) ? JsonNode.Parse("""{"yaml":"a: 1\n","path":"p"}""") : null;

        // When
        await api.SetEnvAsync("API_SERVER_KEY", "v", "scribe");
        await api.DeleteEnvAsync("HERMES_PEER_TOWER_KEY", "default");
        await api.MergeConfigAsync(new JsonObject { ["bot_peers"] = new JsonObject() });
        var raw = await api.RawConfigAsync();
        await api.SetRawConfigAsync("a: 2\n");
        await api.RestartGatewayAsync();
        await api.StartGatewayAsync();

        // Then
        Assert.Equal("a: 1\n", raw);
        Assert.Equal(
        [
            ("PUT", "/api/env?profile=scribe", """{"key":"API_SERVER_KEY","value":"v","profile":"scribe"}""", "/h/scribe"),
            ("DELETE", "/api/env?profile=default", """{"key":"HERMES_PEER_TOWER_KEY","profile":"default"}""", "/h/root"),
            ("PUT", "/api/config?profile=default", """{"config":{"bot_peers":{}},"profile":"default"}""", "/h/root"),
            ("GET", "/api/config/raw?profile=default", null, "/h/root"),
            ("PUT", "/api/config/raw?profile=default", """{"yaml_text":"a: 2\n","profile":"default"}""", "/h/root"),
            ("POST", "/api/gateway/restart?profile=default", null, "/h/root"),
            ("POST", "/api/gateway/start?profile=default", null, "/h/root"),
        ], rest.Sent);
    }

    [Fact]
    public async Task Given_a_delete_of_an_absent_key_When_called_Then_the_404_is_no_error()
    {
        // Given
        var (api, rest) = Make();
        rest.Throw = _ => new GatewayRpcException("DELETE /api/env", 404, "not found");

        // When
        var gone = await api.DeleteEnvAsync("HERMES_PEER_TOWER_KEY", "default");

        // Then
        Assert.False(gone);
    }
}

public class MemoryPeerMachineTests
{
    [Fact]
    public async Task Given_a_memory_machine_When_raw_config_round_trips_Then_peers_survive()
    {
        // Given
        var m = new MemoryPeerMachine("a") { Peers = { ["tower"] = new("http://t:1", "n"), ["lab"] = new("http://l:2") } };

        // When
        var raw = await m.RawConfigAsync();
        await m.SetRawConfigAsync(PeerConfigText.RemovePeer(raw, "tower")!);

        // Then
        Assert.Equal(["lab"], m.Peers.Keys);
        Assert.Equal("http://l:2", m.Peers["lab"].Url);
    }

    [Fact]
    public async Task Given_a_memory_machine_When_its_listener_settings_change_Then_they_apply_only_after_a_restart()
    {
        // Given
        var m = new MemoryPeerMachine("a");
        var net = new MemoryPeerNetwork { ["http://a:8642"] = m };
        m.Start();
        m.Env["API_SERVER_KEY"] = "k-0123456789abcdef";
        m.Env["API_SERVER_HOST"] = "0.0.0.0";

        // When
        var before = await net.HealthAsync("http://a:8642", default);
        await m.RestartGatewayAsync();
        var after = await net.HealthAsync("http://a:8642", default);

        // Then
        Assert.False(before);
        Assert.True(after);
    }
}
