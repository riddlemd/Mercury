using System.Text.RegularExpressions;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Plugin;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class PluginGateTests
{
    private static GatewayEndpoint Endpoint() => new()
    {
        ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"],
    };

    private static (GatewayService, FakeTransport) Gateway()
    {
        var transport = new FakeTransport();
        transport.AutoAnswer();
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult { State = "ready", Endpoint = Endpoint() }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        return (new GatewayService(new GatewayTarget.Local(), connector), transport);
    }

    [Fact]
    public async Task Given_a_gated_machine_When_a_chat_of_it_asks_for_its_session_Then_there_is_none_and_nothing_is_sent_for_it()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        var (remote, remoteWire) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs) { Blocked = id => id == "studio" };
        hub.AddGateway("studio", remote);
        var remoteTab = tabs.OpenSession(new SessionRef("default", "gated-session", "studio"), "b");
        var localTab = tabs.OpenSession(new SessionRef("default", "a"), "a");

        // When
        var session = hub.Get(remoteTab.Id);
        hub.EnsureOpen(remoteTab.Id);
        await Task.Delay(50);

        // Then
        Assert.Null(session);
        Assert.NotNull(hub.Get(localTab.Id));
        Assert.DoesNotContain(remoteWire.AllSent, f => f.ToJsonString().Contains("gated-session", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_a_gated_machine_When_its_gate_opens_and_the_hub_reopens_it_Then_its_chats_get_their_sessions()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        var (remote, _) = Gateway();
        await local.ConnectAsync();
        var gated = true;
        using var hub = new ChatHub(local, tabs) { Blocked = id => gated && id == "studio" };
        hub.AddGateway("studio", remote);
        var tab = tabs.OpenSession(new SessionRef("default", "b", "studio"), "b");
        var ready = new List<Guid>();
        hub.SessionReady += ready.Add;
        await remote.ConnectAsync();
        var readyWhileGated = ready.Contains(tab.Id);

        // When
        gated = false;
        hub.Reopen("studio");

        // Then
        Assert.False(readyWhileGated);
        Assert.Contains(tab.Id, ready);
        Assert.NotNull(hub.Get(tab.Id));
    }

    [Fact]
    public void Given_a_connected_machine_without_the_plugin_When_a_member_is_resolved_Then_it_reads_no_rules_plugin_missing_and_cannot_be_messaged()
    {
        // Given
        var hosts = new[] { new HostFacts("tower", "Tower", false, true, [new AgentFacts("scribe", "Scribe", "#fff", false, null)]) { PluginMissing = true } };

        // When
        var view = GroupResolver.Resolve(new GroupMember("Scribe", "scribe", "Tower", [], "tower/scribe"), hosts, []);

        // Then
        Assert.Equal(MemberState.PluginMissing, view.State);
        Assert.Equal("no rules: plugin missing", view.StateText);
        Assert.Null(view.ProfileName);
        Assert.Equal(("tower", "Tower", "Scribe"), (view.HostId, view.HostLabel, view.AgentLabel));
        Assert.False(view.Online);
        Assert.Equal("Scribe: no rules: plugin missing.", GroupComposer.CannotSend(view, "hi"));
    }

    [Fact]
    public void Given_an_offline_machine_without_the_plugin_When_a_member_is_resolved_Then_it_reads_offline()
    {
        // Given
        var hosts = new[] { new HostFacts("tower", "Tower", false, false, []) { PluginMissing = true } };

        // When
        var view = GroupResolver.Resolve(new GroupMember("Scribe", "scribe", "Tower", [], "tower/scribe"), hosts, []);

        // Then
        Assert.Equal(MemberState.Offline, view.State);
    }
}

public class RulesBudgetTests
{
    private static RulesEntry E(string group, string member, string rules, string machine = "m1", string profile = "scribe") => new(group, member, machine, profile, rules);

    [Fact]
    public void Given_a_members_rules_over_the_limit_When_checked_Then_the_warning_names_the_member()
    {
        // Given
        var entry = E("Studio", "Ann", new string('a', RulesBudget.MemberLimit + 1));
        // When
        var warnings = RulesBudget.Check([entry], [entry]);
        // Then
        var w = Assert.Single(warnings);
        Assert.Equal("Ann", w.Member);
        Assert.StartsWith("Would be cut for Ann", w.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_one_group_far_over_the_budget_When_checked_Then_only_the_cut_warning_shows()
    {
        // Given
        var entry = E("Studio", "Ann", new string('a', 7600));
        // When
        var warnings = RulesBudget.Check([entry], [entry]);
        // Then
        Assert.StartsWith("Would be cut for Ann", Assert.Single(warnings).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_rules_exactly_at_the_limit_When_checked_Then_there_is_no_warning()
    {
        // Given
        var entry = E("Studio", "Ann", new string('a', RulesBudget.MemberLimit));
        // When / Then
        Assert.Empty(RulesBudget.Check([entry], [entry]));
    }

    [Fact]
    public void Given_one_profile_whose_groups_together_exceed_the_budget_When_checked_Then_the_warning_names_the_member_and_the_groups()
    {
        // Given
        var studio = E("Studio", "Ann", new string('a', 3780));
        var lab = E("Lab", "Ann (lab)", new string('b', 3780));
        var other = E("Lab", "Bo", new string('c', 3780), profile: "bo");
        // When
        var warnings = RulesBudget.Check([studio], [studio, lab, other]);
        // Then
        var w = Assert.Single(warnings);
        Assert.Equal("Ann", w.Member);
        Assert.Contains("Lab", w.Text, StringComparison.Ordinal);
        Assert.Contains("Studio", w.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_same_profile_name_on_another_machine_When_checked_Then_its_groups_are_not_added()
    {
        // Given
        var studio = E("Studio", "Ann", new string('a', 3780));
        var lab = E("Lab", "Ann", new string('b', 3780), machine: "m2");
        // When / Then
        Assert.Empty(RulesBudget.Check([studio], [studio, lab]));
    }

    [Fact]
    public void Given_two_groups_that_fit_together_When_checked_Then_there_is_no_warning()
    {
        // Given
        var studio = E("Studio", "Ann", new string('a', 3000));
        var lab = E("Lab", "Ann", new string('b', 3000));
        // When / Then
        Assert.Empty(RulesBudget.Check([studio], [studio, lab]));
    }

    [Fact]
    public void Given_a_profile_named_in_another_case_When_checked_Then_its_groups_count_together()
    {
        // Given
        var studio = E("Studio", "Ann", new string('a', 3780));
        var lab = E("Lab", "Ann", new string('b', 3780), profile: "Scribe");
        // When / Then
        Assert.Single(RulesBudget.Check([studio], [studio, lab]));
    }

    [Fact]
    public void Given_the_plugins_own_constants_When_compared_Then_Mercurys_budget_matches_them()
    {
        // Given
        var rules = MercuryPluginPackage.Files.Single(f => f.Name == "rules.py").Text;
        // When
        var total = int.Parse(Regex.Match(rules, @"^TOTAL_CHARS = (\d+)", RegexOptions.Multiline).Groups[1].Value);
        var max = int.Parse(Regex.Match(rules, @"^MAX_CHARS = (\d+)", RegexOptions.Multiline).Groups[1].Value);
        var lead = Regex.Match(rules, "^LEAD = \"(.*)\"$", RegexOptions.Multiline).Groups[1].Value;
        // Then
        Assert.Equal(RulesBudget.TotalChars, total);
        Assert.Equal(RulesBudget.Lead, lead);
        Assert.True(RulesBudget.MemberLimit < max);
    }
}
