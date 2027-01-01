using Mercury.Core.Chat;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class ThisMachineParsingTests
{
    [Fact]
    public void Given_a_bare_stamp_and_a_this_machine_line_When_parsed_Then_the_sender_is_on_the_chats_own_machine_and_the_line_leaves_the_body()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Check the build.\n\nReply to: scribe (this machine)", false)!;

        // Then
        Assert.True(who.ThisMachine);
        Assert.Null(who.Machine);
        Assert.Equal(("scribe", "Check the build."), (who.Handle, who.Body));
    }

    [Fact]
    public void Given_a_this_machine_line_before_typed_constraints_When_parsed_Then_only_the_line_is_removed()
    {
        // Given
        const string text = "Message from 🤖 Scribe (@scribe): Check it.\n\nReply to: scribe (this machine)\n\nReply needed: pass or fail";

        // When
        var who = MessageAttribution.Of(text, false)!;

        // Then
        Assert.True(who.ThisMachine);
        Assert.Equal("Check it.\n\nReply needed: pass or fail", who.Body);
    }

    [Fact]
    public void Given_the_line_in_capitals_with_trailing_spaces_and_a_no_reply_tag_When_parsed_Then_all_three_are_read()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Coder (@coder): [no reply needed] Shipped.\n\nREPLY TO: coder (This Machine)  ", false)!;

        // Then
        Assert.True(who.ThisMachine);
        Assert.True(who.NoReplyNeeded);
        Assert.Equal("Shipped.", who.Body);
    }

    [Fact]
    public void Given_the_line_followed_by_the_delivery_ref_When_parsed_Then_the_line_is_still_found_and_the_ref_stays()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Hi.\n\nReply to: scribe (this machine)\n\n(ref am-1a2b3c4d)", false)!;

        // Then
        Assert.True(who.ThisMachine);
        Assert.Equal("Hi.\n\n(ref am-1a2b3c4d)", who.Body);
    }

    [Theory]
    [InlineData("Message from 🤖 Scribe (@scribe): Please reply to: scribe (this machine) today.")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: scribe (this machine) when done")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: scribe this machine")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: (this machine)")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: (this machine) scribe")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: scribe(this machine)")]
    [InlineData("Message from 🤖 Scribe (@scribe): Hi.\nReply to: scribe  \nThanks")]
    public void Given_text_that_only_looks_like_the_line_When_parsed_Then_it_is_not_a_hint_and_the_body_is_kept(string text)
    {
        // Given / When
        var who = MessageAttribution.Of(text, false)!;

        // Then
        Assert.False(who.ThisMachine);
        Assert.Null(who.Machine);
        Assert.Equal(text[(text.IndexOf("): ", StringComparison.Ordinal) + 3)..], who.Body);
    }

    [Fact]
    public void Given_a_stamp_reach_and_a_this_machine_line_When_parsed_Then_the_stamps_machine_wins_and_the_line_is_removed()
    {
        // Given / When
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@laptop/scribe): Hi.\n\nReply to: scribe (this machine)", false)!;

        // Then
        Assert.Equal("laptop", who.Machine);
        Assert.False(who.ThisMachine);
        Assert.Equal("Hi.", who.Body);
    }

    [Fact]
    public void Given_a_this_machine_line_then_a_peer_line_When_parsed_Then_the_last_line_decides()
    {
        // Given / When
        var last = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Hi.\n\nReply to: scribe (this machine)\n\nReply to: studio/scribe", false)!;
        var first = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Hi.\n\nReply to: studio/scribe\n\nReply to: scribe (this machine)", false)!;

        // Then
        Assert.Equal(("studio", false, "Hi.\n\nReply to: scribe (this machine)"), (last.Machine, last.ThisMachine, last.Body));
        Assert.Equal((null, true, "Hi.\n\nReply to: studio/scribe"), (first.Machine, first.ThisMachine, first.Body));
    }

    [Fact]
    public void Given_a_message_from_this_machine_When_made_a_card_Then_the_card_keeps_the_flag()
    {
        // Given
        var who = MessageAttribution.Of("Message from 🤖 Scribe (@scribe): Hi.\n\nReply to: scribe (this machine)", false)!;

        // When
        var card = AgentCard.From(who);

        // Then
        Assert.True(card.ThisMachine);
        Assert.Null(card.Machine);
    }

    [Fact]
    public void Given_a_plain_user_row_with_a_this_machine_line_When_parsed_Then_it_is_not_an_agent_message()
    {
        // Given / When / Then
        Assert.Null(MessageAttribution.Of("Can you check?\n\nReply to: scribe (this machine)", false));
    }
}

public class ThisMachineResolutionTests
{
    private static readonly (string Gateway, ProfileInfo Profile)[] Known =
    [
        ("local", new ProfileInfo("scribe", "/h1", "Scribe", "#112233", false, false)),
        ("studio", new ProfileInfo("scribe", "/h2", "Scribe", "#445566", false, false)),
        ("studio", new ProfileInfo("coder", "/h3", "Coder", "#778899", false, false)),
    ];

    private static readonly SenderMachine[] Machines =
    [
        new("local", "Laptop", ["Laptop"]),
        new("studio", "Studio", ["Studio", "studio-mac"]),
    ];

    [Fact]
    public void Given_a_handle_on_two_machines_and_a_chat_on_studio_When_the_sender_is_on_this_machine_Then_studios_agent_and_label_are_shown()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", null, Known, Machines, sameMachineGateway: "studio");

        // Then
        Assert.Equal(("studio", "scribe"), (view.Agent?.Gateway, view.Agent?.Profile.Name));
        Assert.Equal("Studio", view.Machine);
        Assert.False(view.MachineUnknown);
    }

    [Fact]
    public void Given_a_chat_on_the_local_machine_When_the_sender_is_on_this_machine_Then_the_local_agent_and_label_are_shown()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", null, Known, Machines, sameMachineGateway: "local");

        // Then
        Assert.Equal(("local", "scribe"), (view.Agent?.Gateway, view.Agent?.Profile.Name));
        Assert.Equal("Laptop", view.Machine);
    }

    [Fact]
    public void Given_this_machine_and_a_handle_its_roster_lacks_When_resolved_Then_the_label_shows_without_an_agent_or_a_guess_from_the_name()
    {
        // Given / When
        var view = AgentCard.ResolveSender("ghost", "Scribe", null, Known, Machines, sameMachineGateway: "studio");

        // Then
        Assert.Null(view.Agent);
        Assert.Equal("Studio", view.Machine);
        Assert.False(view.MachineUnknown);
    }

    [Fact]
    public void Given_this_machine_and_a_chat_on_a_machine_the_list_does_not_hold_When_resolved_Then_it_reads_as_before()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", null, Known, Machines, sameMachineGateway: "gone");

        // Then
        Assert.Null(view.Agent);
        Assert.Null(view.Machine);
        Assert.True(view.MachineUnknown);
    }

    [Fact]
    public void Given_a_machine_named_by_the_stamp_and_this_machine_When_resolved_Then_the_named_machine_wins()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", "laptop", Known, Machines, sameMachineGateway: "studio");

        // Then
        Assert.Equal("local", view.Agent?.Gateway);
        Assert.Equal("Laptop", view.Machine);
    }

    [Fact]
    public void Given_no_this_machine_flag_When_resolved_Then_a_two_machine_handle_is_still_unknown()
    {
        // Given / When
        var view = AgentCard.ResolveSender("scribe", "Scribe", null, Known, Machines);

        // Then
        Assert.True(view.MachineUnknown);
    }
}
