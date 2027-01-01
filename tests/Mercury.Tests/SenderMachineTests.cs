using Mercury.Core.Chat;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class SenderMachineParsingTests
{
    [Fact]
    public void Given_a_stamp_that_carries_the_senders_reach_When_parsed_Then_the_machine_and_handle_are_read_apart()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@laptop/scribe): Check the build.", false)!;

        // Then
        Assert.Equal(("Scribe", "scribe", "laptop", "Check the build."), (who.Sender, who.Handle, who.Machine, who.Body));
    }

    [Fact]
    public void Given_a_reply_to_line_before_the_typed_constraints_When_parsed_Then_it_is_the_machine_hint_and_leaves_the_body()
    {
        // Given
        const string text = "Message from 🤖 Scribe (@scribe): Check the build.\n\nReply to: studio/scribe\n\nConstraints: read only.";

        // When
        var who = MessageAttribution.Of(text, false)!;

        // Then
        Assert.Equal("studio", who.Machine);
        Assert.Equal("scribe", who.Handle);
        Assert.Equal("Check the build.\n\nConstraints: read only.", who.Body);
    }

    [Fact]
    public void Given_a_reply_to_line_at_the_end_of_a_no_reply_message_When_parsed_Then_both_are_taken_out_of_the_body()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Coder (@coder): [no reply needed] Shipped.\n\nReply to: Studio/coder  ", false)!;

        // Then
        Assert.True(who.NoReplyNeeded);
        Assert.Equal("Studio", who.Machine);
        Assert.Equal("Shipped.", who.Body);
    }

    [Theory]
    [InlineData("Message from 🤖 Scribe (@scribe): Please reply to: laptop/scribe today.")]
    [InlineData("Message from 🤖 Scribe (@scribe): Please reply to: laptop/scribe")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: laptop/scribe when done")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: everyone")]
    [InlineData("Message from 🤖 Scribe (@scribe): Reply to: the person who asked")]
    [InlineData("Message from 🤖 Scribe (@scribe): Plain text.")]
    public void Given_no_reply_to_line_or_a_bare_stamp_When_parsed_Then_the_machine_is_unknown_and_the_body_is_kept(string text)
    {
        // Given / When
        var who = MessageAttribution.Of(text, false)!;

        // Then
        Assert.Null(who.Machine);
        Assert.Equal(text[(text.IndexOf("): ", StringComparison.Ordinal) + 3)..], who.Body);
    }

    [Fact]
    public void Given_a_stamp_reach_and_a_different_reply_to_line_When_parsed_Then_the_stamp_wins_and_the_line_is_still_removed()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@laptop/scribe): Hi.\n\nReply to: studio/scribe", false)!;

        // Then
        Assert.Equal("laptop", who.Machine);
        Assert.Equal("Hi.", who.Body);
    }

    [Fact]
    public void Given_a_reply_to_line_that_opens_the_body_When_parsed_Then_the_text_after_it_starts_the_body()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Reply to: laptop/scribe\n\nHello.", false)!;

        // Then
        Assert.Equal(("laptop", "Hello."), (who.Machine, who.Body));
    }

    [Fact]
    public void Given_two_reply_to_lines_When_parsed_Then_the_last_one_is_the_hint_and_only_it_is_removed()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Reply to: laptop/scribe\nwas quoted.\n\nReply to: studio/scribe", false)!;

        // Then
        Assert.Equal("studio", who.Machine);
        Assert.Equal("Reply to: laptop/scribe\nwas quoted.", who.Body);
    }

    [Fact]
    public void Given_a_message_with_its_machine_When_made_a_card_Then_the_card_keeps_the_machine()
    {
        // Given
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@laptop/scribe): Hi.", false)!;

        // When
        var card = AgentCard.From(who);

        // Then
        Assert.Equal(("laptop", "scribe", "Message from Scribe"), (card.Machine, card.Handle, card.Title));
    }

    [Fact]
    public void Given_a_plain_user_row_with_a_reply_to_line_When_parsed_Then_it_is_not_an_agent_message()
    {
        // Given / When / Then
        Assert.Null(MessageAttribution.Of("Can you check?\n\nReply to: laptop/scribe", false));
    }
}

public class SenderMachineResolutionTests
{
    private static readonly (string Gateway, ProfileInfo Profile)[] Known =
    [
        ("local", new ProfileInfo("scribe", "/h1", "Scribe", "#112233", false, false)),
        ("local", new ProfileInfo("default", "/h0", "Hermes", "#000000", true, false)),
        ("studio", new ProfileInfo("scribe", "/h2", "Scribe", "#445566", false, false)),
        ("studio", new ProfileInfo("coder", "/h3", "Coder", "#778899", false, false)),
    ];

    private static readonly SenderMachine[] Machines =
    [
        new("local", "Laptop", ["Laptop"]),
        new("studio", "Studio", ["Studio", "studio-mac"]),
    ];

    [Fact]
    public void Given_a_machine_that_matches_a_host_label_in_any_case_When_resolved_Then_that_machines_agent_and_label_are_used()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", "laptop", Known, Machines);

        // Then
        Assert.Equal(("local", "scribe"), (view.Agent?.Gateway, view.Agent?.Profile.Name));
        Assert.Equal("Laptop", view.Machine);
        Assert.False(view.MachineUnknown);
    }

    [Fact]
    public void Given_a_machine_that_matches_a_hosts_peer_name_When_resolved_Then_it_picks_that_machine_not_the_first_match()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", "STUDIO-MAC", Known, Machines);

        // Then
        Assert.Equal("studio", view.Agent?.Gateway);
        Assert.Equal("Studio", view.Machine);
    }

    [Fact]
    public void Given_a_machine_no_host_knows_When_resolved_Then_the_raw_machine_shows_and_no_agent_is_guessed()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", "tower", Known, Machines);

        // Then
        Assert.Null(view.Agent);
        Assert.Equal("tower", view.Machine);
        Assert.False(view.MachineUnknown);
    }

    [Fact]
    public void Given_a_known_machine_that_lists_no_such_agent_When_resolved_Then_the_machine_shows_without_an_agent()
    {
        // Given / When
        var view = AgentCard.ResolveSender("coder", "Coder", "laptop", Known, Machines);

        // Then
        Assert.Null(view.Agent);
        Assert.Equal("Laptop", view.Machine);
    }

    [Fact]
    public void Given_a_known_machine_where_the_handle_is_missing_but_the_name_matches_When_resolved_Then_no_agent_is_guessed_by_name()
    {
        // Given / When
        var view = AgentCard.ResolveSender("ghost", "Scribe", "laptop", Known, Machines);

        // Then
        Assert.Null(view.Agent);
        Assert.Equal("Laptop", view.Machine);
    }

    [Fact]
    public void Given_the_default_agents_handle_and_its_machine_When_resolved_Then_the_default_profile_there_is_found()
    {
        // Given / When
        var view = AgentCard.ResolveSender("hermes", "Hermes", "laptop", Known, Machines);

        // Then
        Assert.Equal(("local", "default"), (view.Agent?.Gateway, view.Agent?.Profile.Name));
    }

    [Fact]
    public void Given_no_machine_and_a_handle_on_two_machines_When_resolved_Then_the_machine_is_unknown_and_no_agent_is_picked()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", null, Known, Machines);

        // Then
        Assert.Null(view.Agent);
        Assert.Null(view.Machine);
        Assert.True(view.MachineUnknown);
    }

    [Fact]
    public void Given_no_machine_and_a_handle_on_one_machine_When_resolved_Then_it_resolves_as_before()
    {
        // Given / When
        var view = AgentCard.ResolveSender("coder", "Coder", null, Known, Machines);

        // Then
        Assert.Equal(("studio", "coder"), (view.Agent?.Gateway, view.Agent?.Profile.Name));
        Assert.Null(view.Machine);
        Assert.False(view.MachineUnknown);
    }

    [Fact]
    public void Given_no_machine_and_an_unknown_handle_When_resolved_Then_the_display_name_still_finds_the_agent()
    {
        // Given / When
        var view = AgentCard.ResolveSender("nobody", "Coder", null, Known, Machines);

        // Then
        Assert.Equal("coder", view.Agent?.Profile.Name);
        Assert.False(view.MachineUnknown);
    }
}
