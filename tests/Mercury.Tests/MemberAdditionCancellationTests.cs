using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;

namespace Mercury.Tests;

/// <summary>An HTTP timeout is a <see cref="TaskCanceledException"/>, an <see cref="OperationCanceledException"/>: an addition must end
/// Stopped when the person stopped it and Failed (or Done with a note) when the machine timed out, never stay Running.</summary>
public class MemberAdditionCancellationTests
{
    private const string Group = "---\ngroup: Studio\nmembers:\n  - name: Scribe\n    profile: scribe\n    machine: Laptop\n    platforms: [macOS]\n    reach: laptop/scribe\n---\n\n## Board\n### Scribe\n- Now: x\n";

    private sealed class ScriptedText(string text) : IGroupText
    {
        public string Text { get; private set; } = text;

        public Func<CancellationToken, Task<string>>? Read { get; set; }

        public Func<Task<string?>>? EditFirst { get; set; }

        public Task<string> ReadAsync(CancellationToken ct = default) => Read is { } read ? read(ct) : Task.FromResult(Text);

        public async Task<string?> EditAsync(Func<string, string> edit, string action, string detail, CancellationToken ct = default)
        {
            if (EditFirst is { } first) return await first().ConfigureAwait(false);
            Text = edit(Text);
            return null;
        }
    }

    private sealed class NoRest : IRestClient
    {
        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) => throw new InvalidOperationException("an existing agent needs no request");

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) => throw new InvalidOperationException("an existing agent needs no request");

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static AgentsClient Client() => new(new NoRest(), new NoRpc(), local: false);

    private static AddMemberRequest Existing() =>
        new("studio", "Studio", "tower", "Tower", "Desk", "helper", "Helper", ["Windows"], CreateNew: false, null, null, null);

    private static TaskCanceledException HttpTimeout() => new("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing.");

    [Fact]
    public async Task Given_the_group_file_read_times_out_When_run_Then_it_failed_and_is_not_running()
    {
        // Given
        var text = new ScriptedText(Group) { Read = _ => throw HttpTimeout() };
        var addition = new MemberAddition(Existing(), Client(), () => Task.CompletedTask, text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("didn't answer in time", addition.Error);
    }

    [Fact]
    public async Task Given_the_person_stops_during_the_group_file_read_When_run_Then_it_ends_stopped_with_nothing_changed()
    {
        // Given
        var reading = new TaskCompletionSource();
        var text = new ScriptedText(Group) { Read = async ct => { reading.SetResult(); await Task.Delay(Timeout.Infinite, ct); return ""; } };
        var addition = new MemberAddition(Existing(), Client(), () => Task.CompletedTask, text);
        var run = addition.RunAsync();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        addition.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Equal(Group, text.Text);
        Assert.Contains("not changed", addition.Error);
    }

    [Fact]
    public async Task Given_the_group_file_write_times_out_When_run_Then_it_failed_and_is_not_running()
    {
        // Given
        var text = new ScriptedText(Group) { EditFirst = () => throw HttpTimeout() };
        var addition = new MemberAddition(Existing(), Client(), () => Task.CompletedTask, text);

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal(CreationState.Failed, addition.State);
        Assert.Contains("didn't answer in time", addition.Error);
    }

    [Fact]
    public async Task Given_the_rules_file_write_times_out_When_run_Then_the_member_is_added_and_the_detail_says_the_rules_follow_later()
    {
        // Given
        var text = new ScriptedText(Group);
        var addition = new MemberAddition(Existing(), Client(), () => Task.CompletedTask, text, _ => throw HttpTimeout());

        // When
        await addition.RunAsync();

        // Then
        Assert.Equal((CreationState.Done, (string?)null), (addition.State, addition.Error));
        Assert.Contains("didn't answer in time", addition.Detail);
        Assert.Contains("helper", text.Text);
    }

    [Fact]
    public async Task Given_the_person_stops_during_the_rules_file_write_When_run_Then_it_ends_stopped_and_says_the_member_is_already_in_the_group()
    {
        // Given
        var writing = new TaskCompletionSource();
        var text = new ScriptedText(Group);
        var addition = new MemberAddition(Existing(), Client(), () => Task.CompletedTask, text, async ct => { writing.SetResult(); await Task.Delay(Timeout.Infinite, ct); });
        var run = addition.RunAsync();
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        addition.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, addition.State);
        Assert.Contains("already in the group", addition.Error);
        Assert.Contains("helper", text.Text);
    }
}
