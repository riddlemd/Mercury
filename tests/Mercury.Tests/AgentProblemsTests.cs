using System.Text.Json.Nodes;
using Mercury.Core.Groups.Store;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class DeliveryReceiptsTests
{
    private const string Home = "/h/coder";
    private static readonly string Folder = DeliveryReceipts.FolderOf(Home);

    private sealed class Machine
    {
        public DateTimeOffset Clock = DateTimeOffset.Parse("2030-01-01T10:00:00Z");
        public MemoryMachineFiles Files { get; }
        public int Reads;

        public Machine(string home = "/h")
        {
            Files = new MemoryMachineFiles(home, () => Clock);
            Files.AfterRead += _ => Interlocked.Increment(ref Reads);
        }

        // A receipt as Hermes writes it; the file's change time is when it was written.
        public void Receipt(string id, string status, string? error = null, int minutes = 0, string? home = null)
        {
            Clock = DateTimeOffset.Parse("2030-01-01T10:00:00Z").AddMinutes(minutes);
            var json = new JsonObject { ["delivery_id"] = id, ["status"] = status, ["reply"] = "" };
            if (error is not null) json["error"] = error;
            Files.Put(StorePaths.Join(DeliveryReceipts.FolderOf(home ?? Home), id + ".json"), json.ToJsonString());
        }
    }

    [Fact]
    public async Task Given_a_failed_receipt_and_no_success_When_read_Then_it_is_the_problem_with_its_error_and_time()
    {
        // Given
        var m = new Machine();
        m.Receipt("d1", "failed", "No Anthropic credentials found", minutes: 5);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal(new DeliveryFailure("d1", "No Anthropic credentials found", DateTimeOffset.Parse("2030-01-01T10:05:00Z")), failure);
    }

    [Fact]
    public async Task Given_a_failure_followed_by_a_success_When_read_Then_there_is_no_problem()
    {
        // Given
        var m = new Machine();
        m.Receipt("bad", "failed", "boom", minutes: 1);
        m.Receipt("good", "settled", minutes: 2);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Null(failure);
    }

    [Fact]
    public async Task Given_a_success_followed_by_a_failure_When_read_Then_the_failure_is_the_problem()
    {
        // Given
        var m = new Machine();
        m.Receipt("good", "settled", minutes: 1);
        m.Receipt("bad", "failed", "boom", minutes: 2);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_failure_and_a_success_in_the_same_instant_When_read_Then_the_failure_stays_shown()
    {
        // Given
        var m = new Machine();
        m.Receipt("good", "settled", minutes: 3);
        m.Receipt("bad", "failed", "boom", minutes: 3);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_several_failures_When_read_Then_only_the_newest_is_reported()
    {
        // Given
        var m = new Machine();
        m.Receipt("older", "failed", "first", minutes: 1);
        m.Receipt("newest", "failed", "last", minutes: 9);
        m.Receipt("middle", "failed", "second", minutes: 4);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal(("newest", "last"), (failure?.DeliveryId, failure?.Error));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("queued")]
    [InlineData("claimed")]
    [InlineData("ambiguous")]
    [InlineData("settled")]
    public async Task Given_a_receipt_that_is_not_a_failure_When_read_Then_there_is_no_problem(string status)
    {
        // Given
        var m = new Machine();
        m.Receipt("d1", status, "ignored");

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Null(failure);
    }

    [Fact]
    public async Task Given_an_agent_that_never_received_a_delivery_When_read_Then_there_is_no_problem()
    {
        // Given
        var m = new Machine();

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Null(failure);
    }

    [Fact]
    public async Task Given_files_that_are_not_receipts_When_read_Then_they_are_skipped_and_the_real_failure_still_shows()
    {
        // Given
        var m = new Machine();
        m.Receipt("bad", "failed", "boom", minutes: 1);
        m.Clock = DateTimeOffset.Parse("2030-01-01T11:00:00Z");
        m.Files.Put(StorePaths.Join(Folder, ".lock"), "");
        m.Files.Put(StorePaths.Join(Folder, "broken.json"), "{ not json");
        m.Files.Put(StorePaths.Join(Folder, "list.json"), "[1, 2]");
        m.Files.Put(StorePaths.Join(Folder, "later.json.tmp"), """{"status":"failed","error":"half written"}""");
        var receipts = new DeliveryReceipts(m.Files);

        // When
        var failure = await receipts.LatestFailureAsync(Home);
        var reads = m.Reads;
        await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
        Assert.Equal(reads, m.Reads);
    }

    [Fact]
    public async Task Given_a_receipt_still_waiting_When_read_again_unchanged_Then_it_is_not_fetched_again()
    {
        // Given
        var m = new Machine();
        m.Receipt("d1", "queued");
        var receipts = new DeliveryReceipts(m.Files);
        await receipts.LatestFailureAsync(Home);
        var reads = m.Reads;

        // When
        await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Equal(reads, m.Reads);
    }

    [Fact]
    public async Task Given_two_failures_in_the_same_instant_When_read_Then_the_same_one_is_always_reported()
    {
        // Given
        var m = new Machine();
        m.Receipt("a-first", "failed", "one", minutes: 3);
        m.Receipt("b-second", "failed", "two", minutes: 3);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal("b-second", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_receipt_read_once_When_the_folder_is_read_again_Then_it_is_not_fetched_a_second_time()
    {
        // Given
        var m = new Machine();
        m.Receipt("bad", "failed", "boom");
        m.Receipt("good", "settled", minutes: -5);
        var stats = 0;
        m.Files.Fail = (op, _) => { if (op == "stat") stats++; return null; };
        var receipts = new DeliveryReceipts(m.Files);
        await receipts.LatestFailureAsync(Home);
        var (reads, statsBefore) = (m.Reads, stats);

        // When
        var failure = await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Equal((reads, statsBefore), (m.Reads, stats));
        Assert.Equal("bad", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_receipt_id_reused_after_its_file_was_removed_When_read_again_Then_the_new_content_counts()
    {
        // Given
        var m = new Machine();
        m.Receipt("same", "failed", "boom");
        var receipts = new DeliveryReceipts(m.Files);
        await receipts.LatestFailureAsync(Home);
        await m.Files.DeleteAsync(StorePaths.Join(Folder, "same.json"), false);
        await receipts.LatestFailureAsync(Home);
        m.Receipt("same", "settled", minutes: 4);

        // When
        var failure = await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Null(failure);
    }

    [Fact]
    public async Task Given_a_queued_receipt_that_later_fails_When_read_again_Then_the_failure_shows()
    {
        // Given
        var m = new Machine();
        m.Receipt("d1", "queued");
        var receipts = new DeliveryReceipts(m.Files);
        await receipts.LatestFailureAsync(Home);
        m.Receipt("d1", "failed", "boom", minutes: 2);

        // When
        var failure = await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Equal("d1", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_failed_receipt_that_is_later_removed_When_read_again_Then_the_problem_is_gone()
    {
        // Given
        var m = new Machine();
        m.Receipt("bad", "failed", "boom");
        var receipts = new DeliveryReceipts(m.Files);
        await receipts.LatestFailureAsync(Home);
        await m.Files.DeleteAsync(StorePaths.Join(Folder, "bad.json"), false);

        // When
        var failure = await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Null(failure);
    }

    [Fact]
    public async Task Given_a_machine_that_refuses_the_listing_When_read_Then_the_refusal_surfaces_for_the_caller_to_skip()
    {
        // Given
        var m = new Machine();
        m.Files.Fail = (op, _) => op == "list" ? "files are not available" : null;

        // When
        var read = new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        await Assert.ThrowsAsync<MachineFilesException>(() => read);
    }

    [Fact]
    public async Task Given_one_receipt_that_cannot_be_read_When_read_Then_the_others_still_count()
    {
        // Given
        var m = new Machine();
        m.Receipt("stuck", "failed", "unreadable");
        m.Receipt("bad", "failed", "boom", minutes: 3);
        m.Files.Fail = (op, path) => op == "read" && path.EndsWith("stuck.json") ? "too large to read whole" : null;

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(Home);

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_more_receipts_than_one_pass_reads_When_read_Then_one_pass_stops_at_the_cap_and_later_passes_finish()
    {
        // Given
        var m = new Machine();
        for (var i = 0; i < DeliveryReceipts.MaxReadsPerPass + 20; i++) m.Receipt($"d{i:000}", "settled", minutes: i);
        m.Receipt("zlast", "failed", "boom", minutes: 500);
        var receipts = new DeliveryReceipts(m.Files);

        // When
        await receipts.LatestFailureAsync(Home);
        var firstPass = m.Reads;
        var failure = await receipts.LatestFailureAsync(Home);

        // Then
        Assert.Equal(DeliveryReceipts.MaxReadsPerPass, firstPass);
        Assert.Equal("zlast", failure?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_windows_profile_home_When_read_Then_the_folder_is_looked_up_with_backslashes()
    {
        // Given
        var home = @"C:\Users\x\hermes\profiles\coder";
        var m = new Machine(@"C:\Users\x\hermes");
        m.Receipt("bad", "failed", "boom", home: home);

        // When
        var failure = await new DeliveryReceipts(m.Files).LatestFailureAsync(home);

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
        Assert.Equal(@"C:\Users\x\hermes\profiles\coder\runtime\bot_live_delivery", DeliveryReceipts.FolderOf(home));
    }

    [Fact]
    public async Task Given_two_agents_with_receipts_When_each_is_read_Then_one_agents_success_does_not_clear_the_others_failure()
    {
        // Given
        var m = new Machine();
        m.Receipt("bad", "failed", "boom", minutes: 1);
        m.Receipt("good", "settled", minutes: 9, home: "/h/other");
        var receipts = new DeliveryReceipts(m.Files);

        // When
        var failure = await receipts.LatestFailureAsync(Home);
        var other = await receipts.LatestFailureAsync("/h/other");
        var reads = m.Reads;
        await receipts.LatestFailureAsync(Home);
        await receipts.LatestFailureAsync("/h/other");

        // Then
        Assert.Equal("bad", failure?.DeliveryId);
        Assert.Null(other);
        Assert.Equal(reads, m.Reads);
    }
}

public class ProviderSignInTests
{
    private static JsonNode Options(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void Given_the_current_provider_has_no_credentials_When_checked_Then_it_says_the_agent_cannot_run_turns()
    {
        // Given
        var options = Options("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Equal(new SignInProblem("anthropic", "Anthropic", Expired: false), problem);
    }

    [Fact]
    public void Given_the_current_provider_is_signed_in_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
    }

    [Fact]
    public void Given_the_current_provider_needs_signing_in_again_When_checked_Then_it_says_the_sign_in_expired()
    {
        // Given
        var options = Options("""{"provider":"nous","providers":[{"slug":"nous","name":"Nous Portal","is_current":true,"authenticated":false,"reauth_required":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Equal(new SignInProblem("nous", "Nous Portal", Expired: true), problem);
    }

    [Fact]
    public void Given_only_another_provider_is_signed_out_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""{"provider":"anthropic","providers":[{"slug":"nous","name":"Nous Portal","is_current":false,"authenticated":false},{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
    }

    [Fact]
    public void Given_the_current_provider_is_missing_from_the_list_When_checked_Then_it_is_named_by_its_slug()
    {
        // Given
        var options = Options("""{"provider":"anthropic","providers":[{"slug":"nous","name":"Nous Portal","is_current":false,"authenticated":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Equal(new SignInProblem("anthropic", "anthropic", Expired: false), problem);
    }

    [Fact]
    public void Given_no_row_is_marked_current_but_the_provider_is_listed_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":false,"authenticated":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
    }

    [Fact]
    public void Given_no_provider_is_chosen_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""{"provider":"","providers":[]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
    }

    [Fact]
    public void Given_an_answer_that_is_not_a_provider_list_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""["nope"]""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
        Assert.Null(ProviderSignIn.Problem(null));
    }

    [Fact]
    public void Given_a_current_provider_row_that_does_not_say_whether_it_is_signed_in_When_checked_Then_there_is_no_problem()
    {
        // Given
        var options = Options("""{"provider":"local","providers":[{"slug":"local","name":"Local","is_current":true}]}""");

        // When
        var problem = ProviderSignIn.Problem(options);

        // Then
        Assert.Null(problem);
    }
}

public class AgentProblemTests
{
    private static readonly DeliveryFailure Failure = new("d1", "No Anthropic credentials found", DateTimeOffset.Parse("2030-01-01T10:00:00Z"));
    private static readonly SignInProblem AnthropicMissing = new("anthropic", "Anthropic", Expired: false);

    [Fact]
    public void Given_a_dismissed_delivery_and_nothing_else_When_filtered_Then_the_agent_has_no_problem()
    {
        // Given
        var problem = new AgentProblem("coder", Failure, null);

        // When
        var shown = problem.Without(new HashSet<string> { "d1" });

        // Then
        Assert.Null(shown);
    }

    [Fact]
    public void Given_a_dismissed_delivery_and_a_sign_in_problem_When_filtered_Then_only_the_sign_in_problem_stays()
    {
        // Given
        var problem = new AgentProblem("coder", Failure, AnthropicMissing);

        // When
        var shown = problem.Without(new HashSet<string> { "d1" });

        // Then
        Assert.Equal(new AgentProblem("coder", null, AnthropicMissing), shown);
    }

    [Fact]
    public void Given_a_different_delivery_dismissed_When_filtered_Then_the_failure_stays()
    {
        // Given
        var problem = new AgentProblem("coder", Failure, null);

        // When
        var shown = problem.Without(new HashSet<string> { "other" });

        // Then
        Assert.Same(problem, shown);
    }

    [Fact]
    public void Given_nothing_dismissed_When_a_problem_with_a_sign_in_issue_only_is_filtered_Then_it_stays()
    {
        // Given
        var problem = new AgentProblem("coder", null, AnthropicMissing);

        // When
        var shown = problem.Without(new HashSet<string>());

        // Then
        Assert.Same(problem, shown);
    }

    [Theory]
    [InlineData(20, "just now")]
    [InlineData(60, "1m ago")]
    [InlineData(5 * 60, "5m ago")]
    [InlineData(3 * 3600, "3h ago")]
    [InlineData(2 * 86400, "2d ago")]
    public void Given_a_time_When_worded_Then_it_reads_as_how_long_ago(int secondsAgo, string expected)
    {
        // Given
        var now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");

        // When
        var text = AgentProblem.When(now.AddSeconds(-secondsAgo), now);

        // Then
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Given_a_time_a_week_ago_When_worded_Then_it_is_a_date_without_ago()
    {
        // Given
        var now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");

        // When
        var text = AgentProblem.When(now.AddDays(-7), now);

        // Then
        Assert.DoesNotContain("ago", text);
        Assert.NotEmpty(text);
    }

    [Fact]
    public void Given_a_time_over_a_week_ago_When_worded_Then_it_is_a_date_without_ago()
    {
        // Given
        var now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");

        // When
        var text = AgentProblem.When(now.AddDays(-20), now);

        // Then
        Assert.DoesNotContain("ago", text);
        Assert.NotEmpty(text);
    }
}

public class ModelOptionsCacheTests
{
    private static readonly JsonNode Answer = JsonNode.Parse("""{"provider":"anthropic"}""")!;

    private static Func<CancellationToken, Task<JsonNode?>> Counting(Action hit) => _ => { hit(); return Task.FromResult<JsonNode?>(Answer); };

    [Fact]
    public async Task Given_an_answer_kept_When_asked_again_within_fifteen_minutes_Then_the_machine_is_not_asked()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var cache = new ModelOptionsCache(() => now);
        var reads = 0;
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // When
        now += TimeSpan.FromMinutes(14);
        var again = await cache.GetAsync("coder", Counting(() => reads++), default);

        // Then
        Assert.Equal(1, reads);
        Assert.Same(Answer, again);
    }

    [Fact]
    public async Task Given_an_answer_kept_When_fifteen_minutes_pass_Then_the_machine_is_asked_again()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var cache = new ModelOptionsCache(() => now);
        var reads = 0;
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // When
        now += TimeSpan.FromMinutes(15);
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // Then
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Given_two_agents_When_one_is_kept_Then_the_other_is_still_read()
    {
        // Given
        var cache = new ModelOptionsCache(() => DateTimeOffset.UnixEpoch);
        var reads = 0;
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // When
        await cache.GetAsync("writer", Counting(() => reads++), default);

        // Then
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Given_a_read_that_fails_When_asked_again_Then_it_is_read_again_at_once()
    {
        // Given
        var cache = new ModelOptionsCache(() => DateTimeOffset.UnixEpoch);
        var reads = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("coder", _ => { reads++; throw new HttpRequestException("down"); }, default));

        // When
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // Then
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Given_answers_kept_When_forgotten_Then_the_next_ask_reads_fresh()
    {
        // Given
        var cache = new ModelOptionsCache(() => DateTimeOffset.UnixEpoch);
        var reads = 0;
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // When
        cache.Forget();
        await cache.GetAsync("coder", Counting(() => reads++), default);

        // Then
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Given_a_sign_in_missing_in_the_kept_answer_When_scanned_from_the_cache_Then_the_problem_still_shows()
    {
        // Given
        var cache = new ModelOptionsCache(() => DateTimeOffset.UnixEpoch);
        var options = JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}""")!;
        var reads = 0;
        var scan = new MachineProblemScan(new MemoryMachineFiles("/h"), (profile, ct) => cache.GetAsync(profile, _ => { reads++; return Task.FromResult<JsonNode?>(options); }, ct));
        await scan.ScanAsync([new AgentHome("coder", "/h/coder")]);

        // When
        var found = await scan.ScanAsync([new AgentHome("coder", "/h/coder")]);

        // Then
        Assert.Equal(1, reads);
        Assert.NotNull(found.Single().SignIn);
    }
}

public class MachineProblemScanTests
{
    private static readonly AgentHome Coder = new("coder", "/h/coder");
    private static readonly AgentHome Writer = new("writer", "/h/writer");

    private static Func<string, CancellationToken, Task<JsonNode?>> SignedIn() =>
        (_, _) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}"""));

    private static void Failed(MemoryMachineFiles files, string home, string id, string error)
    {
        var json = new JsonObject { ["delivery_id"] = id, ["status"] = "failed", ["error"] = error };
        files.Put(StorePaths.Join(DeliveryReceipts.FolderOf(home), id + ".json"), json.ToJsonString());
    }

    [Fact]
    public async Task Given_one_agent_with_a_failed_delivery_When_scanned_Then_only_that_agent_has_a_problem()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Failed(files, Coder.Home, "d1", "boom");

        // When
        var found = await new MachineProblemScan(files, SignedIn()).ScanAsync([Coder, Writer]);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal(("coder", "d1", null), (problem.Profile, problem.Delivery?.DeliveryId, problem.SignIn));
    }

    [Fact]
    public async Task Given_an_agent_with_no_sign_in_When_scanned_Then_the_sign_in_problem_is_reported_for_it()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Task<JsonNode?> Options(string profile, CancellationToken _) => Task.FromResult<JsonNode?>(JsonNode.Parse(profile == "coder"
            ? """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}"""
            : """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}"""));

        // When
        var found = await new MachineProblemScan(files, Options).ScanAsync([Coder, Writer]);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal(("coder", new SignInProblem("anthropic", "Anthropic", Expired: false)), (problem.Profile, problem.SignIn));
    }

    [Fact]
    public async Task Given_an_agent_with_both_problems_When_scanned_Then_one_entry_carries_both()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Failed(files, Coder.Home, "d1", "boom");
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"x","providers":[]}"""));

        // When
        var found = await new MachineProblemScan(files, Options).ScanAsync([Coder]);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal(("d1", new SignInProblem("x", "x", Expired: false)), (problem.Delivery?.DeliveryId, problem.SignIn));
    }

    [Fact]
    public async Task Given_a_machine_whose_files_api_refuses_When_scanned_Then_it_is_skipped_quietly_and_sign_in_still_reports()
    {
        // Given
        var files = new MemoryMachineFiles("/h") { Fail = (_, _) => "not available on this version" };
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}"""));

        // When
        var found = await new MachineProblemScan(files, Options).ScanAsync([Coder]);

        // Then
        var problem = Assert.Single(found);
        Assert.Null(problem.Delivery);
        Assert.NotNull(problem.SignIn);
    }

    [Fact]
    public async Task Given_a_sign_in_lookup_that_fails_When_scanned_Then_the_delivery_problem_still_shows()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Failed(files, Coder.Home, "d1", "boom");
        Task<JsonNode?> Options(string _, CancellationToken __) => throw new HttpRequestException("down");

        // When
        var found = await new MachineProblemScan(files, Options).ScanAsync([Coder]);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal(("d1", null), (problem.Delivery?.DeliveryId, problem.SignIn));
    }

    [Fact]
    public async Task Given_one_agent_whose_listing_fails_When_scanned_Then_the_other_agents_problem_still_shows()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Failed(files, Writer.Home, "d1", "boom");
        files.Fail = (op, path) => op == "list" && path.Contains("/coder/") ? "refused" : null;

        // When
        var found = await new MachineProblemScan(files, SignedIn()).ScanAsync([Coder, Writer]);

        // Then
        Assert.Equal("writer", Assert.Single(found).Profile);
    }

    [Fact]
    public async Task Given_mercury_is_closing_When_a_scan_is_cancelled_Then_the_cancel_is_not_swallowed()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        using var closing = new CancellationTokenSource();
        Task<JsonNode?> Options(string _, CancellationToken ct) { closing.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult<JsonNode?>(null); }

        // When
        var scan = new MachineProblemScan(files, Options).ScanAsync([Coder], closing.Token);

        // Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
    }

    [Fact]
    public async Task Given_a_sign_in_lookup_that_times_out_When_scanned_Then_it_is_skipped_not_thrown()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Failed(files, Coder.Home, "d1", "boom");
        Task<JsonNode?> Options(string _, CancellationToken __) => throw new TaskCanceledException();

        // When
        var found = await new MachineProblemScan(files, Options).ScanAsync([Coder]);

        // Then
        Assert.Equal("d1", Assert.Single(found).Delivery?.DeliveryId);
    }
}

public class DismissedDeliveryTests
{
    [Fact]
    public void Given_a_dismissed_delivery_When_the_layout_is_reloaded_Then_it_stays_dismissed()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new Mercury.Core.Shell.ShellLayoutStore(path).Update(l => l.DismissDelivery("d1").DismissDelivery("d2").DismissDelivery("d1"));

            // When
            var reloaded = new Mercury.Core.Shell.ShellLayoutStore(path);

            // Then
            Assert.Equal(["d1", "d2"], reloaded.Layout.DismissedDeliveries.Order());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_a_fresh_layout_When_read_Then_no_delivery_is_dismissed()
    {
        // Given / When
        var layout = new Mercury.Core.Shell.ShellLayout();

        // Then
        Assert.Empty(layout.DismissedDeliveries);
    }
}
