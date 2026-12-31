using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum AttributionKind
{
    /// <summary>Another participant of a messaging conversation (the gateway's <c>[Name] text</c> label).</summary>
    Sender,

    /// <summary>An agent-to-agent delivery (<c>Message from 🤖 name: …</c>).</summary>
    Agent,
}

/// <summary>Who really wrote a user row that isn't the person's own message, and the text without the label.</summary>
public sealed record Attribution(AttributionKind Kind, string Sender, string Body, string? Handle = null, bool NoReplyNeeded = false);

/// <summary>
/// User rows written by someone other than the person at this desk. Two shapes reach a chat as user rows:
/// <list type="bullet">
/// <item>In a chat shared by a messaging room, every inbound message is labelled <c>[Name] text</c>
/// (<c>gateway/session.py</c> <c>label_shared_sender</c>; on Slack <c>[Name | Slack user &lt;@id&gt;] text</c>).</item>
/// <item>Agent relays: <c>Message from 🤖 name (@handle): text</c> or the legacy <c>[Message from agent 'name'] text</c>
/// (Hermes desktop's <c>AGENT_MESSAGE_RE</c>, <c>thread/user-message.tsx</c>), in any chat.</item>
/// </list>
/// </summary>
public static partial class MessageAttribution
{
    [GeneratedRegex(@"^(?:Message from (?:🤖\s*)?([^:\n]{1,64}?)(?:\s*\(@([a-z0-9][a-z0-9_-]{0,63})(?:@[a-zA-Z0-9][a-zA-Z0-9_-]{0,63})?\))?:\s*|\[Message from agent '([^']{1,64})'\]\s*)([\s\S]*)$")]
    private static partial Regex AgentMessage();

    // Senders open a message with this tag when they expect no answer; the card shows it as a tag instead of body text.
    [GeneratedRegex(@"^\[\s*no reply needed\s*\]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex NoReplyTag();

    [GeneratedRegex(@"^\[([^\[\]\r\n]{1,80})\] ([\s\S]+)$")]
    private static partial Regex SenderLabel();

    /// <summary>The row's real author, or null when it is the person's own message. Sender labels count only in a
    /// messaging-origin chat (<paramref name="messagingChat"/>), where the gateway writes them.</summary>
    public static Attribution? Of(string text, bool messagingChat)
    {
        if (AgentMessage().Match(text) is { Success: true } relay)
        {
            var sender = (relay.Groups[1].Success ? relay.Groups[1].Value : relay.Groups[3].Value).Trim();
            var body = relay.Groups[4].Value.Trim();
            var tag = NoReplyTag().Match(body);
            return new Attribution(AttributionKind.Agent, sender.Length > 0 ? sender : "agent", tag.Success ? body[tag.Length..] : body,
                relay.Groups[2].Success ? relay.Groups[2].Value : null, tag.Success);
        }
        if (messagingChat && SenderLabel().Match(text) is { Success: true } labelled)
        {
            // Slack adds the speaker's verifiable id after the name: "[Name | Slack user <@U…>]".
            var name = labelled.Groups[1].Value.Split(" | ", 2)[0].Trim();
            if (name.Length > 0) return new Attribution(AttributionKind.Sender, name, labelled.Groups[2].Value);
        }
        return null;
    }
}
