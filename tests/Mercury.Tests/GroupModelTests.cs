using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class GroupResolverTests
{
    private static GroupMember Member(string machine, string profile = "scribe") =>
        new(profile, machine, [], $"{machine.ToLowerInvariant()}/{profile}");

    private static AgentFacts Agent(string name, bool working = false, string? label = null) =>
        new(name, label ?? name, "red", working, new BotChatInfo("root", "tip", "hi", DateTimeOffset.FromUnixTimeSeconds(500), 3));

    private static HostFacts Host(string id, string label, bool connected = true, params AgentFacts[] agents) =>
        new(id, label, id == "local", connected, agents);

    private static readonly string[] ThisMac = ["Laptop.local"];

    [Theory]
    [InlineData("laptop")]
    [InlineData("LAPTOP")]
    [InlineData("Laptop.local")]
    [InlineData("This device")]
    [InlineData("this DEVICE")]
    public void Given_a_machine_naming_this_mac_When_resolved_Then_it_binds_to_the_local_host(string machine)
    {
        // Given
        var hosts = new[] { Host("local", "This device", true, Agent("scribe")), Host("g1", "Tower", true, Agent("scribe")) };

        // When
        var view = GroupResolver.Resolve(Member(machine), hosts, ThisMac);

        // Then
        Assert.Equal("local", view.HostId);
        Assert.Equal(MemberState.Idle, view.State);
    }

    [Fact]
    public void Given_a_remote_label_When_resolved_Then_it_binds_case_insensitively_to_that_remote()
    {
        // Given
        var hosts = new[] { Host("local", "This device", true, Agent("scribe")), Host("g1", "Tower", true, Agent("scribe", working: true, label: "Scribe Bot")) };

        // When
        var view = GroupResolver.Resolve(Member("tOWER"), hosts, ThisMac);

        // Then
        Assert.Equal(("g1", "Tower", MemberState.Working, "Scribe Bot"), (view.HostId, view.HostLabel, view.State, view.AgentLabel));
        Assert.Equal("tip", view.BotChat!.OpenId);
    }

    [Fact]
    public void Given_a_machine_no_host_carries_When_resolved_Then_the_member_is_not_connected()
    {
        // When
        var view = GroupResolver.Resolve(Member("Elsewhere"), [Host("local", "This device", true, Agent("scribe"))], ThisMac);

        // Then
        Assert.Null(view.HostId);
        Assert.Equal(MemberState.NotConnected, view.State);
        Assert.Equal("not connected in Mercury", view.StateText);
    }

    [Fact]
    public void Given_a_member_view_When_asked_for_its_initial_Then_it_is_the_profiles_first_letter_whatever_the_agent_label()
    {
        // Given
        var member = new GroupMember("scribe-bot", "Tower", [], "");
        BotChatInfo? none = null;

        // Then
        Assert.Equal("S", new MemberView(member, "g1", "Tower", "scribe-bot", "zed", "red", MemberState.Idle, none).Initial);
        Assert.Equal("S", new MemberView(member, null, null, null, null, null, MemberState.NotConnected, none).Initial);
        Assert.Equal("7", new MemberView(member with { Profile = "-7up" }, null, null, null, null, null, MemberState.NotConnected, none).Initial);
        Assert.Equal("?", new MemberView(member with { Profile = "" }, null, null, null, null, null, MemberState.NotConnected, none).Initial);
    }

    [Fact]
    public void Given_a_known_machine_that_is_down_When_resolved_Then_the_member_is_offline()
    {
        // When
        var view = GroupResolver.Resolve(Member("Tower"), [Host("g1", "Tower", false)], ThisMac);

        // Then
        Assert.Equal(("g1", MemberState.Offline), (view.HostId, view.State));
    }

    [Fact]
    public void Given_a_member_the_member_check_found_missing_When_marked_Then_it_reads_agent_not_found_and_offline_or_gated_members_stay_as_they_are()
    {
        // Given: the profile is there, but holds another agent
        var view = GroupResolver.Resolve(Member("Tower", "scribe"), [Host("g1", "Tower", true, Agent("scribe"))], ThisMac);
        var offline = GroupResolver.Resolve(Member("Tower", "scribe"), [Host("g1", "Tower", false)], ThisMac);

        // When
        var missing = GroupResolver.NotFound(view);

        // Then
        Assert.Equal((MemberState.AgentMissing, (string?)null, (BotChatInfo?)null), (missing.State, missing.ProfileName, missing.BotChat));
        Assert.Equal("agent not found on Tower", missing.StateText);
        Assert.Same(offline, GroupResolver.NotFound(offline));
    }

    [Fact]
    public void Given_a_machine_without_that_profile_When_resolved_Then_the_agent_is_missing()
    {
        // When
        var view = GroupResolver.Resolve(Member("Tower", "ghost"), [Host("g1", "Tower", true, Agent("scribe"))], ThisMac);

        // Then
        Assert.Equal(("g1", MemberState.AgentMissing), (view.HostId, view.State));
        Assert.Equal("agent not found on Tower", view.StateText);
    }

    [Fact]
    public void Given_a_profile_named_in_another_case_When_resolved_Then_it_still_matches()
    {
        // When
        var view = GroupResolver.Resolve(Member("Tower", "SCRIBE"), [Host("g1", "Tower", true, Agent("scribe"))], ThisMac);

        // Then
        Assert.Equal("scribe", view.ProfileName);
    }
}

public class GroupTimelineTests
{
    private static readonly GroupMember Mac = new("scribe-mac", "Laptop", [], "laptop/scribe-mac");
    private static readonly GroupMember Bot = new("scribe-bot", "Tower", [], "tower/scribe-bot");
    private static readonly GroupMember Third = new("editor", "Tower", [], "tower/editor");

    private static JsonObject Call(string target, string message, double at, string id = "c1") => new()
    {
        ["role"] = "tool", ["name"] = "message_agent", ["tool_call_id"] = id, ["timestamp"] = at,
        ["args"] = new JsonObject { ["target"] = target, ["message"] = message },
        ["content"] = "{\"status\":\"queued\",\"delivery_id\":\"d-" + id + "\",\"to\":\"@" + target + "\"}",
    };

    private static JsonObject Prompt(string text, double at, long row) => new() { ["role"] = "user", ["row_id"] = row, ["timestamp"] = at, ["text"] = text };

    private static JsonObject Reply(string text, double at, long row) => new() { ["role"] = "assistant", ["row_id"] = row, ["timestamp"] = at, ["text"] = text };

    private static List<ChatMessage> Chat(params JsonObject[] rows) => TranscriptBuilder.Build(rows);

    [Fact]
    public void Given_a_call_to_another_member_When_built_Then_the_exchange_is_a_sent_item_linking_to_its_message()
    {
        // Given
        var mac = Chat(Prompt("tell the bot", 100, 1), Call("tower/scribe-bot", "Run the Windows build.", 110), Reply("Sent.", 120, 3));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, null]);

        // Then
        var item = Assert.Single(items);
        Assert.Equal((0, "Run the Windows build."), (item.From, item.Text));
        Assert.Equal([1], item.To);
        Assert.NotNull(item.Letter);
        Assert.Equal(0, item.Source.Member);
        Assert.Equal(mac[1].Id, item.Source.MessageId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(110), item.At);
    }

    [Fact]
    public void Given_a_call_to_someone_who_is_no_member_When_built_Then_it_is_left_out()
    {
        // Given
        var mac = Chat(Call("hermes", "unrelated", 110), Call("scribe-mac", "to myself", 115, "c2"));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, null]);

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_a_message_from_a_member_When_built_Then_it_is_a_received_item_and_one_from_a_stranger_is_not()
    {
        // Given
        var bot = Chat(
            Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): Please re-run the tests.", 200, 5),
            Prompt("Message from 🤖 Some Other Bot (@other): hello", 210, 6),
            Prompt("a plain message from the person", 220, 7));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [null, bot]);

        // Then
        var item = Assert.Single(items);
        Assert.Equal((0, "Please re-run the tests."), (item.From, item.Text));
        Assert.Equal([1], item.To);
        Assert.Null(item.Letter);
        Assert.Equal(1, item.Source.Member);
    }

    [Fact]
    public void Given_a_sender_named_by_display_name_only_When_built_Then_the_agent_label_alias_matches_it()
    {
        // Given
        var bot = Chat(Prompt("Message from 🤖 Riftway Prime: hi", 200, 5));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [null, bot], [["Riftway Prime"], []]);

        // Then
        Assert.Equal(0, Assert.Single(items).From);
    }

    [Fact]
    public void Given_a_sent_message_and_its_arrival_in_the_other_chat_When_built_Then_it_shows_once_with_both_links()
    {
        // Given
        var mac = Chat(Call("scribe-bot", "Please re-run the tests.\n\nThanks", 110));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): Please re-run the tests.\n\nThanks", 112, 9));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, bot]);

        // Then
        var item = Assert.Single(items);
        Assert.NotNull(item.Letter);
        Assert.Equal(0, item.Source.Member);
        Assert.Equal((1, bot[0].Id), (item.Delivered!.Member, item.Delivered.MessageId));
    }

    [Fact]
    public void Given_a_relay_naming_a_sender_without_its_handle_When_built_Then_only_its_agents_own_label_matches_never_a_group_display_name()
    {
        // Given: an arrival that names the sender as "Scribe (mac)" with no @handle
        var mac = Chat(Call("scribe-bot", "ping", 100, "c1"));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac): ping", 101, 1));

        // When
        var bare = GroupTimeline.Build([Mac, Bot], [mac, bot]);
        var aliased = GroupTimeline.Build([Mac, Bot], [mac, bot], [["Scribe (mac)"], []]);

        // Then
        Assert.Null(Assert.Single(bare).Delivered);
        Assert.Equal((1, bot[0].Id), (Assert.Single(aliased).Delivered!.Member, Assert.Single(aliased).Delivered!.MessageId));
    }

    [Fact]
    public void Given_the_same_text_sent_twice_When_built_Then_each_arrival_pairs_with_its_own_send()
    {
        // Given
        var mac = Chat(Call("scribe-bot", "ping", 100, "c1"), Call("scribe-bot", "ping", 500, "c2"));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 101, 1), Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 501, 2));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, bot]);

        // Then
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.NotNull(i.Delivered));
        Assert.Equal([bot[0].Id, bot[1].Id], items.Select(i => i.Delivered!.MessageId));
    }

    [Fact]
    public void Given_exchanges_in_both_chats_When_built_Then_they_merge_oldest_first()
    {
        // Given
        var mac = Chat(Call("scribe-bot", "second", 300, "c2"), Call("editor", "third", 400, "c3"));
        var bot = Chat(Prompt("Message from 🤖 Editor (@editor): first", 200, 1));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Third], [mac, bot, null]);

        // Then
        Assert.Equal(["first", "second", "third"], items.Select(i => i.Text));
        Assert.Equal([2, 0, 0], items.Select(i => i.From));
    }

    [Fact]
    public void Given_a_sender_whose_name_differs_but_whose_handle_is_a_members_When_built_Then_the_handle_decides()
    {
        // Given
        var bot = Chat(Prompt("Message from 🤖 Totally Different (@scribe-mac): hi", 200, 5));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [null, bot]);

        // Then
        Assert.Equal(0, Assert.Single(items).From);
    }

    [Fact]
    public void Given_the_same_words_from_another_member_or_to_another_member_When_built_Then_they_do_not_pair_up()
    {
        // Given: Scribe (mac) sent "ping" to the Bot; the Editor received "ping" from the Bot, and the Bot received "ping" from the Editor.
        var mac = Chat(Call("scribe-bot", "ping", 100));
        var editor = Chat(Prompt("Message from 🤖 Scribe Bot (@scribe-bot): ping", 101, 1), Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 103, 3));
        var bot = Chat(Prompt("Message from 🤖 Editor (@editor): ping", 102, 2));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Third], [mac, bot, editor]);

        // Then
        Assert.Equal(4, items.Count);
        Assert.All(items, i => Assert.Null(i.Delivered));
    }

    [Fact]
    public void Given_an_arrival_with_other_words_than_the_send_When_built_Then_both_show()
    {
        // Given
        var mac = Chat(Call("scribe-bot", "ping", 100));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): something else", 101, 1));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, bot]);

        // Then
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void Given_an_arrival_dated_long_before_the_send_When_built_Then_it_is_not_that_sends_delivery()
    {
        // Given
        var mac = Chat(Call("scribe-bot", "ping", 10_000));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 100, 1));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, bot]);

        // Then
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void Given_a_message_to_two_members_When_built_Then_one_item_lists_both_recipients()
    {
        // Given
        var mac = Chat(Call("scribe-bot, editor", "all hands", 110));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Third], [mac, null, null]);

        // Then
        Assert.Equal([1, 2], Assert.Single(items).To);
    }

    [Fact]
    public void Given_two_names_for_one_member_in_a_call_When_built_Then_it_lists_that_member_once()
    {
        // Given
        var mac = Chat(Call("scribe-bot, Scribe Bot", "hi", 110));

        // When
        var items = GroupTimeline.Build([Mac, Bot], [mac, null]);

        // Then
        Assert.Equal([1], Assert.Single(items).To);
    }

    [Fact]
    public void Given_a_cancel_call_When_built_Then_it_is_not_an_exchange()
    {
        // Given
        var cancel = Call("scribe-bot", "x", 110);
        cancel["args"]!["cancel"] = true;

        // When
        var items = GroupTimeline.Build([Mac, Bot], [Chat(cancel), null]);

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_no_transcripts_When_built_Then_the_timeline_is_empty()
    {
        Assert.Empty(GroupTimeline.Build([Mac, Bot], [null, null]));
    }
}

public class GroupWatchTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1000);

    [Fact]
    public void Given_the_first_sight_of_a_group_When_checked_Then_it_is_read_and_a_later_exchange_is_unread()
    {
        // Given
        var watch = new GroupWatch();

        // Then
        Assert.False(watch.IsUnread("studio", T0, viewing: false));
        Assert.False(watch.IsUnread("studio", T0, viewing: false));
        Assert.True(watch.IsUnread("studio", T0.AddMinutes(1), viewing: false));
    }

    [Fact]
    public void Given_an_unread_group_When_it_is_on_screen_Then_it_reads_and_stays_read()
    {
        // Given
        var watch = new GroupWatch();
        watch.IsUnread("studio", T0, false);
        Assert.True(watch.IsUnread("studio", T0.AddMinutes(1), false));

        // When
        var viewing = watch.IsUnread("studio", T0.AddMinutes(1), viewing: true);

        // Then
        Assert.False(viewing);
        Assert.False(watch.IsUnread("studio", T0.AddMinutes(1), false));
    }

    [Fact]
    public void Given_a_group_first_seen_with_one_member_read_When_a_late_member_brings_its_copy_of_an_old_exchange_Then_it_stays_read()
    {
        // Given
        var watch = new GroupWatch();
        watch.IsUnread("studio", T0, viewing: false, read: new HashSet<string> { "coder" });

        // When
        var late = watch.IsUnread("studio", T0.AddSeconds(4), viewing: false, read: new HashSet<string> { "coder", "tester" });

        // Then
        Assert.False(late);
        Assert.False(watch.IsUnread("studio", T0.AddSeconds(4), viewing: false, read: new HashSet<string> { "coder", "tester" }));
        Assert.True(watch.IsUnread("studio", T0.AddMinutes(1), viewing: false, read: new HashSet<string> { "coder", "tester" }));
    }

    [Fact]
    public void Given_a_member_that_went_offline_and_came_back_When_its_old_copy_returns_Then_it_stays_read()
    {
        // Given
        var watch = new GroupWatch();
        var both = new HashSet<string> { "coder", "tester" };
        watch.IsUnread("studio", T0.AddSeconds(4), viewing: false, read: both);
        watch.IsUnread("studio", T0, viewing: false, read: new HashSet<string> { "coder" });

        // When
        var back = watch.IsUnread("studio", T0.AddSeconds(4), viewing: false, read: both);

        // Then
        Assert.False(back);
    }

    [Fact]
    public void Given_a_new_member_read_alongside_a_shorter_read_When_checked_again_Then_the_mark_never_moves_back()
    {
        // Given
        var watch = new GroupWatch();
        watch.IsUnread("studio", T0.AddSeconds(4), viewing: false, read: new HashSet<string> { "coder" });
        watch.IsUnread("studio", T0, viewing: false, read: new HashSet<string> { "coder", "tester" });

        // When
        var between = watch.IsUnread("studio", T0.AddSeconds(2), viewing: false, read: new HashSet<string> { "coder", "tester" });

        // Then
        Assert.False(between);
    }

    [Fact]
    public void Given_a_group_read_while_on_screen_When_a_newer_exchange_arrives_after_Then_it_is_unread()
    {
        // Given
        var watch = new GroupWatch();
        var both = new HashSet<string> { "coder", "tester" };
        watch.IsUnread("studio", T0, viewing: false, read: both);
        watch.IsUnread("studio", T0, viewing: true);

        // When
        var later = watch.IsUnread("studio", T0.AddMinutes(1), viewing: false, read: both);

        // Then
        Assert.True(later);
    }

    [Fact]
    public void Given_a_group_with_no_exchange_When_checked_Then_it_is_never_unread()
    {
        Assert.False(new GroupWatch().IsUnread("studio", null, false));
    }
}

public class GroupComposerTests
{
    private static MemberView View(MemberState state, string? host = "g1") =>
        new(new GroupMember("scribe-bot", "Tower", [], "tower/scribe-bot"), host, "Tower", "scribe-bot", "Scribe Bot", "red", state, null);

    [Theory]
    [InlineData(MemberState.Idle, "hello", null)]
    [InlineData(MemberState.Working, "hello", null)]
    [InlineData(MemberState.Idle, "   ", "Write a message first")]
    [InlineData(MemberState.NotConnected, "hello", "not connected in Mercury")]
    [InlineData(MemberState.Offline, "hello", "offline")]
    [InlineData(MemberState.AgentMissing, "hello", "agent not found on Tower")]
    public void Given_a_member_and_text_When_checked_Then_the_reason_it_cannot_be_sent_is_named(MemberState state, string text, string? reason)
    {
        // When
        var why = GroupComposer.CannotSend(View(state), text);

        // Then
        if (reason is null) Assert.Null(why);
        else Assert.Contains(reason, why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Given_no_member_chosen_When_checked_Then_it_asks_for_one()
    {
        Assert.Contains("Pick", GroupComposer.CannotSend(null, "hello"));
    }
}
