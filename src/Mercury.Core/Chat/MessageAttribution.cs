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
public sealed record Attribution(AttributionKind Kind, string Sender, string Body, string? Handle = null, bool NoReplyNeeded = false, string? Machine = null, bool ThisMachine = false);

/// <summary>
/// User rows written by someone other than the person at this desk. Two shapes reach a chat as user rows:
/// <list type="bullet">
/// <item>In a chat shared by a messaging room, every inbound message is labelled <c>[Name] text</c>
/// (<c>gateway/session.py</c> <c>label_shared_sender</c>; on Slack <c>[Name | Slack user &lt;@id&gt;] text</c>).</item>
/// <item>Agent relays: <c>Message from 🤖 name (@handle): text</c> or the legacy <c>[Message from agent 'name'] text</c>
/// (Hermes desktop's <c>AGENT_MESSAGE_RE</c>, <c>thread/user-message.tsx</c>), in any chat. The handle may carry the sender's
/// machine as a reach (<c>@laptop/scribe</c>), and the body may end with the Mercury plugin's <c>Reply to: laptop/scribe</c>
/// line, or a <c>Reply to: scribe (this machine)</c> line (a sender on the chat's own machine); each says where the sender is (<c>docs/agent-delivery-protocol.md</c> § The sender's address), and the line leaves the body.
/// A bare handle is what Hermes's own <c>message_agent</c> and older plugins send, so it stays a first-class form.</item>
/// </list>
/// </summary>
public static partial class MessageAttribution
{
    // The handle may carry the sender's machine as a reach ("@laptop/scribe", the Mercury plugin's stamp across machines) or a
    // relay connection ("@scribe@studio", Hermes's Desktop relay).
    [GeneratedRegex(@"^(?:Message from (?:🤖\s*)?(?<name>[^:\n]{1,64}?)(?:\s*\(@(?:(?<machine>[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63})/)?(?<handle>[a-z0-9][a-z0-9_-]{0,63})(?:@[a-zA-Z0-9][a-zA-Z0-9_-]{0,63})?\))?:\s*|\[Message from agent '(?<legacy>[^']{1,64})'\]\s*)(?<body>[\s\S]*)$")]
    private static partial Regex AgentMessage();

    // The Mercury plugin's last line on a message_agent call: to a peer, how the receiving machine reaches the sender
    // ("Reply to: laptop/scribe"); to an agent on the sender's own machine, "Reply to: scribe (this machine)".
    [GeneratedRegex(@"^[ \t]*Reply to:[ \t]*(?:(?<machine>[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63})/[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}|(?<own>[a-zA-Z0-9][a-zA-Z0-9_-]{0,63})[ \t]+\(this machine\))[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
    private static partial Regex ReplyToLine();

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
            var sender = (relay.Groups["name"].Success ? relay.Groups["name"].Value : relay.Groups["legacy"].Value).Trim();
            var body = relay.Groups["body"].Value.Trim();
            var tag = NoReplyTag().Match(body);
            if (tag.Success) body = body[tag.Length..];
            var (rest, hint, own) = WithoutReplyTo(body);
            var named = relay.Groups["machine"].Success;
            return new Attribution(AttributionKind.Agent, sender.Length > 0 ? sender : "agent", rest,
                relay.Groups["handle"].Success ? relay.Groups["handle"].Value : null, tag.Success, named ? relay.Groups["machine"].Value : hint, !named && own);
        }
        if (messagingChat && SenderLabel().Match(text) is { Success: true } labelled)
        {
            // Slack adds the speaker's verifiable id after the name: "[Name | Slack user <@U…>]".
            var name = labelled.Groups[1].Value.Split(" | ", 2)[0].Trim();
            if (name.Length > 0) return new Attribution(AttributionKind.Sender, name, labelled.Groups[2].Value);
        }
        return null;
    }

    /// <summary>The body without its last <c>Reply to:</c> line, and what that line says: its machine (<c>machine/profile</c>), or
    /// that the sender is on this chat's own machine (<c>handle (this machine)</c>). Null and false when there is no such line.</summary>
    private static (string Body, string? Machine, bool ThisMachine) WithoutReplyTo(string body)
    {
        if (ReplyToLine().Match(body) is not { Success: true } line) return (body, null, false);
        var before = body[..line.Index].TrimEnd();
        var after = body[(line.Index + line.Length)..].TrimStart('\r', '\n');
        return (before.Length == 0 ? after : after.Length == 0 ? before : before + "\n\n" + after,
            line.Groups["machine"].Success ? line.Groups["machine"].Value : null, line.Groups["own"].Success);
    }
}
