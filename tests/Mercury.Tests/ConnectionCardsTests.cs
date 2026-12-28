using Mercury.Core.Gateway.Health;
using Mercury.Core.Peers;
using Mercury.Core.Shell;

namespace Mercury.Tests;

/// <summary>The Connections page's per-machine cards: pill, reachability line, one row per other machine, summary, open default.</summary>
public class ConnectionCardsTests
{
    private static readonly PeerMachine Anvil = new("g2", "Anvil", "anvil", ["scribe-anvil"]);
    private const string AnvilUrl = "http://anvil-addr:8642";

    private static IReadOnlyList<ConnectionCard> Cards(Dictionary<string, MachinePeerState> states, Dictionary<string, MachineHealth>? health = null, PeerMachine[]? machines = null) =>
        ConnectionCards.Build(PeerWorld.PlanAll(machines ?? PeerWorld.Both, states), states, health);

    private static ConnectionCard Of(IReadOnlyList<ConnectionCard> cards, string host) => cards.Single(c => c.HostId == host);

    private static MachineHealth Sick(GatewayIssueKind kind, bool canRestart = true, string? raw = null, string? subject = null) =>
        new([new GatewayIssue(kind, IssueSeverity.Red, subject, raw)], canRestart);

    private static MachinePeerState Studio(IEnumerable<string>? keys = null, IDictionary<string, PeerEntry>? peers = null) =>
        PeerWorld.State("local", PeerWorld.StudioUrl, keys: keys ?? ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_TOWER_KEY"],
            peers: peers ?? new Dictionary<string, PeerEntry> { ["tower"] = new(PeerWorld.TowerUrl) }, profileKeys: new Dictionary<string, bool> { ["scribe-mac"] = true });

    private static MachinePeerState Tower(IEnumerable<string>? keys = null, bool? reachable = true, string? address = PeerWorld.TowerUrl) =>
        PeerWorld.State("g1", address, ApiBind.Any, reachable, keys ?? ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl) }, new Dictionary<string, bool> { ["scribe-bot"] = true });

    private static Dictionary<string, MachinePeerState> Pair(MachinePeerState? studio = null, MachinePeerState? tower = null) =>
        new() { ["local"] = studio ?? Studio(), ["g1"] = tower ?? Tower() };

    [Fact]
    public void Given_two_machines_linked_both_ways_When_cards_are_built_Then_each_is_ready_folded_and_summarised()
    {
        // Given
        var states = Pair();

        // When
        var cards = Cards(states);

        // Then
        Assert.Equal(["local", "g1"], cards.Select(c => c.HostId));
        var studio = Of(cards, "local");
        Assert.Equal((CardTone.Ok, "Ready"), (studio.Tone, studio.Pill));
        Assert.Equal("1 of 1 send · 1 of 1 receive", studio.Summary);
        Assert.False(studio.OpenByDefault);
        Assert.Equal(new CardSelf(true, "API server answers · key set · agents have keys", FixKind.None), studio.Self);
        var row = Assert.Single(studio.Rows);
        Assert.Equal(("g1", "Tower", MarkKind.Works, MarkKind.Works, (string?)null, FixKind.None), (row.HostId, row.Label, row.Sends, row.Receives, row.Reason, row.Fix));
    }

    [Fact]
    public void Given_three_machines_When_the_others_hold_no_key_for_this_one_Then_it_sends_to_both_and_receives_from_none()
    {
        // Given
        var studio = Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_TOWER_KEY", "HERMES_PEER_ANVIL_KEY"],
            peers: new Dictionary<string, PeerEntry> { ["tower"] = new(PeerWorld.TowerUrl), ["anvil"] = new(AnvilUrl) });
        var tower = PeerWorld.State("g1", PeerWorld.TowerUrl, ApiBind.Any, true, ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_ANVIL_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl), ["anvil"] = new(AnvilUrl) }, new Dictionary<string, bool> { ["scribe-bot"] = true });
        var anvil = PeerWorld.State("g2", AnvilUrl, ApiBind.Any, true, ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_TOWER_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl), ["tower"] = new(PeerWorld.TowerUrl) }, new Dictionary<string, bool> { ["scribe-anvil"] = true });
        var states = new Dictionary<string, MachinePeerState> { ["local"] = studio, ["g1"] = tower, ["g2"] = anvil };

        // When
        var card = Of(Cards(states, machines: [PeerWorld.Studio, PeerWorld.Tower, Anvil]), "local");

        // Then
        Assert.Equal("2 of 2 send · 0 of 2 receive", card.Summary);
        Assert.Equal(["Tower", "Anvil"], card.Rows.Select(r => r.Label));
        Assert.All(card.Rows, r => Assert.Equal((MarkKind.Works, MarkKind.Fixable), (r.Sends, r.Receives)));
    }

    [Fact]
    public void Given_this_machine_has_no_link_to_another_When_cards_are_built_Then_the_row_offers_Add_link_and_the_card_is_amber_and_open()
    {
        // Given
        var states = Pair(studio: Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>()));

        // When
        var card = Of(Cards(states), "local");

        // Then
        var row = Assert.Single(card.Rows);
        Assert.Equal((MarkKind.Fixable, MarkKind.Works), (row.Sends, row.Receives));
        Assert.Equal("Studio has no link to Tower", row.Reason);
        Assert.Equal((FixKind.AddLink, "Add link"), (row.Fix, row.FixLabel));
        Assert.Equal((CardTone.Warn, "Needs links"), (card.Tone, card.Pill));
        Assert.True(card.OpenByDefault);
    }

    [Fact]
    public void Given_the_other_machine_cannot_send_here_for_lack_of_a_link_When_cards_are_built_Then_this_card_shows_the_missing_receive_with_the_fix()
    {
        // Given
        var states = Pair(studio: Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>()));

        // When
        var tower = Of(Cards(states), "g1");

        // Then
        var row = Assert.Single(tower.Rows);
        Assert.Equal((MarkKind.Works, MarkKind.Fixable), (row.Sends, row.Receives));
        Assert.Equal("Studio has no link to Tower", row.Reason);
        Assert.Equal(FixKind.AddLink, row.Fix);
        Assert.Equal("Needs links", tower.Pill);
    }

    [Fact]
    public void Given_a_link_pointing_at_the_wrong_address_When_cards_are_built_Then_the_fix_reads_Fix_link()
    {
        // Given
        var states = Pair(studio: Studio(peers: new Dictionary<string, PeerEntry> { ["tower"] = new("http://elsewhere:1") }));

        // When
        var row = Of(Cards(states), "local").Rows.Single();

        // Then
        Assert.Equal(MarkKind.Fixable, row.Sends);
        Assert.Equal((FixKind.AddLink, "Fix link"), (row.Fix, row.FixLabel));
        Assert.Equal($"Studio points 'tower' at http://elsewhere:1, but Tower answers at {PeerWorld.TowerUrl}", row.Reason);
    }

    [Fact]
    public void Given_the_other_machine_has_no_API_server_key_When_cards_are_built_Then_this_row_waits_for_its_server_and_the_other_card_says_it_cannot_be_reached()
    {
        // Given
        var states = Pair(tower: Tower(keys: ["API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"]));

        // When
        var cards = Cards(states);

        // Then
        var studio = Of(cards, "local");
        var studioRow = studio.Rows.Single();
        Assert.Equal((MarkKind.Waiting, MarkKind.Works, "waits for Tower's API server", FixKind.None), (studioRow.Sends, studioRow.Receives, studioRow.Reason, studioRow.Fix));
        Assert.Equal((CardTone.Ok, "Ready", false), (studio.Tone, studio.Pill, studio.OpenByDefault));
        Assert.Equal("0 of 1 send · 1 of 1 receive", studio.Summary);
        var tower = Of(cards, "g1");
        Assert.Equal((CardTone.Bad, "Others can't reach it", true), (tower.Tone, tower.Pill, tower.OpenByDefault));
        Assert.Equal(new CardSelf(false, "Tower has no API server key", FixKind.SetUp), tower.Self);
    }

    [Fact]
    public void Given_several_target_problems_When_cards_are_built_Then_the_line_names_the_first_and_counts_the_rest()
    {
        // Given
        var states = PeerWorld.Fresh();

        // When
        var tower = Of(Cards(states), "g1");

        // Then
        Assert.Equal("Tower has no API server key (+2 more)", tower.Self.Text);
        Assert.Equal(FixKind.SetUp, tower.Self.Fix);
    }

    [Fact]
    public void Given_neither_machine_has_an_API_server_key_When_cards_are_built_Then_both_rows_wait_for_both_servers()
    {
        // Given
        var states = Pair(studio: Studio(keys: ["API_SERVER_HOST", "HERMES_PEER_TOWER_KEY"]), tower: Tower(keys: ["API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"]));

        // When
        var cards = Cards(states);

        // Then
        Assert.All(cards, c => Assert.Equal("waits for both API servers", c.Rows.Single().Reason));
        Assert.All(cards, c => Assert.Equal(CardTone.Bad, c.Tone));
    }

    [Fact]
    public void Given_the_other_machine_runs_in_limited_mode_When_cards_are_built_Then_it_gets_the_limited_pill_and_Show_fix_and_this_row_blames_it()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.LimitedMode) };

        // When
        var cards = Cards(Pair(), health);

        // Then
        var tower = Of(cards, "g1");
        Assert.Equal((CardTone.Bad, "Limited mode"), (tower.Tone, tower.Pill));
        Assert.Equal(new CardSelf(false, "Only serve's stand-in is running, so there's no API server.", FixKind.ShowFix), tower.Self);
        var studio = Of(cards, "local");
        var row = studio.Rows.Single();
        Assert.Equal((MarkKind.Waiting, MarkKind.Waiting, "Tower is in limited mode"), (row.Sends, row.Receives, row.Reason));
        Assert.Equal(CardTone.Ok, studio.Tone);
        Assert.Equal("0 of 1 send · 0 of 1 receive", studio.Summary);
    }

    [Fact]
    public void Given_this_machine_runs_in_limited_mode_When_cards_are_built_Then_the_other_machine_sees_it_cannot_send_here_though_the_link_reads_fine()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["local"] = Sick(GatewayIssueKind.LimitedMode) };

        // When
        var tower = Of(Cards(Pair(), health), "g1");

        // Then
        var row = tower.Rows.Single();
        Assert.Equal((MarkKind.Waiting, MarkKind.Waiting, "Studio is in limited mode"), (row.Sends, row.Receives, row.Reason));
        Assert.Equal(CardTone.Ok, tower.Tone);
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_When_cards_are_built_Then_the_card_says_so_and_a_row_blames_its_gateway()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.NotRunning) };

        // When
        var cards = Cards(Pair(), health);

        // Then
        var tower = Of(cards, "g1");
        Assert.Equal((CardTone.Bad, "Gateway not running"), (tower.Tone, tower.Pill));
        Assert.Equal(new CardSelf(false, "Tower's gateway isn't running, so no other machine can reach it.", FixKind.ShowFix), tower.Self);
        Assert.Equal("Tower's gateway isn't running", Of(cards, "local").Rows.Single().Reason);
    }

    [Theory]
    [InlineData(true, FixKind.RestartGateway)]
    [InlineData(false, FixKind.ShowFix)]
    public void Given_the_API_server_platform_failed_When_cards_are_built_Then_restart_is_offered_only_when_a_service_can_bring_it_back(bool canRestart, FixKind expected)
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.PlatformFailed, canRestart, "port 8642 was still in use", "api_server") };

        // When
        var tower = Of(Cards(Pair(), health), "g1");

        // Then
        Assert.Equal((CardTone.Bad, "API server down"), (tower.Tone, tower.Pill));
        Assert.Equal(new CardSelf(false, "API server isn't running: port 8642 was still in use", expected), tower.Self);
    }

    [Fact]
    public void Given_another_platform_failed_When_cards_are_built_Then_the_machine_still_counts_as_reachable()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.PlatformFailed, subject: "telegram") };

        // When
        var tower = Of(Cards(Pair(), health), "g1");

        // Then
        Assert.Equal("Ready", tower.Pill);
        Assert.True(tower.Self.Ok);
    }

    [Theory]
    [InlineData(true, FixKind.RestartGateway)]
    [InlineData(false, FixKind.None)]
    public void Given_an_API_server_that_does_not_answer_When_cards_are_built_Then_restart_is_offered_only_with_a_service(bool canRestart, FixKind expected)
    {
        // Given
        var states = Pair(tower: Tower(reachable: false));
        var health = new Dictionary<string, MachineHealth> { ["g1"] = new([], canRestart) };

        // When
        var tower = Of(Cards(states, health), "g1");

        // Then
        Assert.Equal(new CardSelf(false, $"Tower's API server doesn't answer at {PeerWorld.TowerUrl}", expected), tower.Self);
        Assert.Equal("Others can't reach it", tower.Pill);
    }

    [Fact]
    public void Given_a_machine_that_is_offline_When_cards_are_built_Then_it_is_muted_and_the_other_row_waits_for_it()
    {
        // Given
        var states = Pair();
        states["g1"] = MachinePeerState.Offline("g1", "couldn't read its settings (timed out)");

        // When
        var cards = Cards(states);

        // Then
        var tower = Of(cards, "g1");
        Assert.Equal((CardTone.Muted, "Offline"), (tower.Tone, tower.Pill));
        Assert.Equal(new CardSelf(false, "couldn't read its settings (timed out)", FixKind.None), tower.Self);
        Assert.True(tower.OpenByDefault);
        var row = Of(cards, "local").Rows.Single();
        Assert.Equal((MarkKind.Waiting, MarkKind.Waiting, "waits for Tower"), (row.Sends, row.Receives, row.Reason));
        Assert.Equal((false, false), (row.CanTest, row.CanUnlink));
    }

    [Fact]
    public void Given_an_offline_machine_with_no_reason_When_cards_are_built_Then_the_line_says_Mercury_is_not_connected()
    {
        // Given
        var states = Pair();
        states["g1"] = MachinePeerState.Offline("g1");

        // When
        var tower = Of(Cards(states), "g1");

        // Then
        Assert.Equal("Mercury isn't connected to it", tower.Self.Text);
    }

    [Fact]
    public void Given_an_API_server_that_does_not_answer_and_no_health_read_When_cards_are_built_Then_no_restart_is_offered()
    {
        // Given
        var states = Pair(tower: Tower(reachable: false));

        // When
        var tower = Of(Cards(states), "g1");

        // Then
        Assert.Equal(FixKind.None, tower.Self.Fix);
    }

    [Fact]
    public void Given_a_failed_platform_that_is_not_the_API_server_When_cards_are_built_Then_the_other_row_still_works()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.PlatformFailed, subject: "telegram") };

        // When
        var row = Of(Cards(Pair(), health), "local").Rows.Single();

        // Then
        Assert.Equal((MarkKind.Works, MarkKind.Works, (string?)null), (row.Sends, row.Receives, row.Reason));
    }

    [Fact]
    public void Given_the_other_machines_API_server_platform_failed_When_cards_are_built_Then_sending_to_it_waits_but_receiving_from_it_works()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = Sick(GatewayIssueKind.PlatformFailed, subject: "api_server") };

        // When
        var row = Of(Cards(Pair(), health), "local").Rows.Single();

        // Then
        Assert.Equal((MarkKind.Waiting, MarkKind.Works, "waits for Tower's API server"), (row.Sends, row.Receives, row.Reason));
    }

    [Fact]
    public void Given_two_target_problems_When_cards_are_built_Then_the_line_counts_one_more()
    {
        // Given
        var tower = PeerWorld.State("g1", PeerWorld.TowerUrl, ApiBind.Unset, true, ["HERMES_PEER_STUDIO_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl) }, new Dictionary<string, bool> { ["scribe-bot"] = true });

        // When
        var card = Of(Cards(Pair(tower: tower)), "g1");

        // Then
        Assert.Equal("Tower has no API server key (+1 more)", card.Self.Text);
    }

    [Theory]
    [InlineData(ApiBind.Unset, false)]
    [InlineData(ApiBind.Unset, null)]
    [InlineData(ApiBind.Loopback, false)]
    public void Given_a_server_that_listens_only_locally_with_a_key_When_cards_are_built_Then_the_fix_is_the_plans_setup_not_a_restart(ApiBind bind, bool? reachable)
    {
        // Given
        var tower = PeerWorld.State("g1", PeerWorld.TowerUrl, bind, reachable, ["API_SERVER_KEY", "HERMES_PEER_STUDIO_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl) }, new Dictionary<string, bool> { ["scribe-bot"] = true });
        var health = new Dictionary<string, MachineHealth> { ["g1"] = new([], true) };

        // When
        var card = Of(Cards(Pair(tower: tower), health), "g1");

        // Then
        Assert.Equal(("Tower's API server listens only on that machine", FixKind.SetUp), (card.Self.Text, card.Self.Fix));
    }

    [Fact]
    public void Given_an_agent_without_a_key_and_a_server_that_was_not_probed_When_cards_are_built_Then_the_fix_is_the_plans_setup_not_a_restart()
    {
        // Given
        var tower = PeerWorld.State("g1", PeerWorld.TowerUrl, ApiBind.Any, null, ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl) }, new Dictionary<string, bool> { ["scribe-bot"] = false });
        var health = new Dictionary<string, MachineHealth> { ["g1"] = new([], true) };

        // When
        var card = Of(Cards(Pair(tower: tower), health), "g1");

        // Then
        Assert.Equal(("Tower's agent 'scribe-bot' has no API key of its own", FixKind.SetUp), (card.Self.Text, card.Self.Fix));
    }

    [Fact]
    public void Given_a_server_with_no_key_that_does_not_answer_When_cards_are_built_Then_the_fix_is_the_plans_setup_not_a_restart()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["g1"] = new([], true) };

        // When
        var card = Of(Cards(Pair(tower: Tower(keys: ["API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY"], reachable: false)), health), "g1");

        // Then
        Assert.Equal(("Tower has no API server key", FixKind.SetUp), (card.Self.Text, card.Self.Fix));
    }

    [Fact]
    public void Given_a_problem_with_no_step_on_this_machine_but_steps_on_another_When_cards_are_built_Then_this_line_has_no_Set_up_button()
    {
        // Given
        var states = Pair(studio: Studio(keys: ["API_SERVER_HOST"]), tower: Tower(address: null));

        // When
        var cards = Cards(states);

        // Then
        Assert.Equal(new CardSelf(false, "Tower's address is unknown", FixKind.None), Of(cards, "g1").Self);
        Assert.Equal(FixKind.SetUp, Of(cards, "local").Self.Fix);
    }

    [Fact]
    public void Given_three_machines_and_one_that_cannot_be_set_up_When_cards_are_built_Then_only_the_row_with_a_step_offers_the_fix()
    {
        // Given
        var studio = Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>());
        var anvil = PeerWorld.State("g2", null, ApiBind.Any, true, ["API_SERVER_KEY", "API_SERVER_HOST", "HERMES_PEER_STUDIO_KEY", "HERMES_PEER_TOWER_KEY"],
            new Dictionary<string, PeerEntry> { ["studio"] = new(PeerWorld.StudioUrl), ["tower"] = new(PeerWorld.TowerUrl) }, new Dictionary<string, bool> { ["scribe-anvil"] = true });
        var states = new Dictionary<string, MachinePeerState> { ["local"] = studio, ["g1"] = Tower(), ["g2"] = anvil };

        // When
        var rows = Of(Cards(states, machines: [PeerWorld.Studio, PeerWorld.Tower, Anvil]), "local").Rows;

        // Then
        Assert.Equal(("Tower", MarkKind.Fixable, FixKind.AddLink), (rows[0].Label, rows[0].Sends, rows[0].Fix));
        Assert.Equal(("Anvil", MarkKind.Waiting, FixKind.None, MarkKind.Works, "Studio has no link to Anvil"), (rows[1].Label, rows[1].Sends, rows[1].Fix, rows[1].Receives, rows[1].Reason));
    }

    [Fact]
    public void Given_two_different_machines_each_blocking_one_direction_When_cards_are_built_Then_the_row_names_both_in_plain_words()
    {
        // Given
        var health = new Dictionary<string, MachineHealth> { ["local"] = Sick(GatewayIssueKind.LimitedMode), ["g1"] = Sick(GatewayIssueKind.NotRunning) };

        // When
        var row = Of(Cards(Pair(), health), "local").Rows.Single();

        // Then
        Assert.Equal("Studio is in limited mode · Tower's gateway isn't running", row.Reason);
    }

    [Fact]
    public void Given_neither_machine_has_a_link_When_cards_are_built_Then_the_row_names_both_missing_links()
    {
        // Given
        var tower = PeerWorld.State("g1", PeerWorld.TowerUrl, ApiBind.Any, true, ["API_SERVER_KEY", "API_SERVER_HOST"], new Dictionary<string, PeerEntry>(), new Dictionary<string, bool> { ["scribe-bot"] = true });
        var states = Pair(studio: Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>()), tower: tower);

        // When
        var row = Of(Cards(states), "local").Rows.Single();

        // Then
        Assert.Equal((MarkKind.Fixable, MarkKind.Fixable, "Studio has no link to Tower · Tower has no link to Studio"), (row.Sends, row.Receives, row.Reason));
    }

    [Fact]
    public void Given_a_plan_that_holds_no_link_for_a_pair_When_cards_are_built_Then_neither_direction_works_and_no_action_is_offered()
    {
        // Given
        var plan = new PeerPlan(PeerWorld.Both, [], [], []);

        // When
        var row = ConnectionCards.Build(plan, Pair(), null).First().Rows.Single();

        // Then
        Assert.Equal((MarkKind.Waiting, MarkKind.Waiting, (string?)null, FixKind.None, false, false), (row.Sends, row.Receives, row.Reason, row.Fix, row.CanTest, row.CanUnlink));
    }

    [Fact]
    public void Given_a_missing_link_and_a_target_that_cannot_be_set_up_When_cards_are_built_Then_the_row_waits_with_no_fix_button()
    {
        // Given
        var states = Pair(studio: Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>()), tower: Tower(address: null));

        // When
        var cards = Cards(states);

        // Then
        var row = Of(cards, "local").Rows.Single();
        Assert.Equal((MarkKind.Waiting, FixKind.None, "Studio has no link to Tower"), (row.Sends, row.Fix, row.Reason));
        Assert.Equal(new CardSelf(false, "Tower's address is unknown", FixKind.None), Of(cards, "g1").Self);
    }

    [Fact]
    public void Given_links_with_and_without_an_entry_When_cards_are_built_Then_Test_needs_a_reachable_pair_and_Unlink_needs_an_entry()
    {
        // Given
        var withEntry = Pair();
        var withoutEntry = Pair(studio: Studio(keys: ["API_SERVER_KEY", "API_SERVER_HOST"], peers: new Dictionary<string, PeerEntry>()));

        // When
        var linked = Of(Cards(withEntry), "local").Rows.Single();
        var missing = Of(Cards(withoutEntry), "local").Rows.Single();

        // Then
        Assert.Equal((true, true), (linked.CanTest, linked.CanUnlink));
        Assert.Equal((true, false), (missing.CanTest, missing.CanUnlink));
    }

    [Fact]
    public void Given_a_group_of_one_machine_When_cards_are_built_Then_its_card_has_no_rows_and_no_summary()
    {
        // Given
        var states = new Dictionary<string, MachinePeerState> { ["local"] = Studio() };

        // When
        var card = Assert.Single(Cards(states, machines: [PeerWorld.Studio]));

        // Then
        Assert.Empty(card.Rows);
        Assert.Equal("", card.Summary);
        Assert.Equal("Ready", card.Pill);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, false, false)]
    [InlineData(false, null, false)]
    [InlineData(false, true, true)]
    public void Given_a_card_and_the_persons_choice_When_asked_if_it_is_open_Then_the_choice_wins_over_the_default(bool openByDefault, bool? choice, bool expected)
    {
        // Given
        var self = new CardSelf(true, "", FixKind.None);
        var card = new ConnectionCard("h", "H", CardTone.Ok, "Ready", "", self, [], openByDefault);

        // When
        var open = card.IsOpen(choice);

        // Then
        Assert.Equal(expected, open);
    }

    [Fact]
    public void Given_two_groups_with_a_machine_each_When_choice_keys_are_made_Then_they_differ_per_group_and_per_machine()
    {
        // When
        var keys = new[] { ConnectionCards.ChoiceKey("g1", "a"), ConnectionCards.ChoiceKey("g2", "a"), ConnectionCards.ChoiceKey("g1", "b") };

        // Then
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Equal(ConnectionCards.ChoiceKey("g1", "a"), ConnectionCards.ChoiceKey("g1", "a"));
    }

    [Fact]
    public void Given_a_card_opened_and_another_folded_by_hand_When_the_app_restarts_Then_both_choices_are_kept_and_a_second_choice_replaces_the_first()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.SetConnectionCard("g/a", true).SetConnectionCard("g/b", false));

            // When
            var reloaded = new ShellLayoutStore(path);
            var changed = reloaded.Layout.SetConnectionCard("g/a", false);

            // Then
            Assert.True(reloaded.Layout.ConnectionCardChoices["g/a"]);
            Assert.False(reloaded.Layout.ConnectionCardChoices["g/b"]);
            Assert.False(changed.ConnectionCardChoices["g/a"]);
            Assert.False(new ShellLayout().ConnectionCardChoices.ContainsKey("g/a"));
        }
        finally { File.Delete(path); }
    }
}
