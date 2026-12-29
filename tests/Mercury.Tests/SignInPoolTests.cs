using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

internal static class PoolJson
{
    public const string Pkce = "manual:hermes_pkce";

    // One pool row as Hermes lists it.
    public static JsonObject Row(int index, string id, string label = "work", string source = Pkce, int priority = 0, string? status = "ok", int requests = 0, string auth = "oauth") => new()
    {
        ["index"] = index, ["id"] = id, ["label"] = label, ["auth_type"] = auth, ["source"] = source, ["priority"] = priority,
        ["last_status"] = status, ["request_count"] = requests, ["token_preview"] = "sk-ant-…", ["has_refresh"] = true,
    };

    public static JsonNode Pool(string provider, params JsonObject[] rows) => new JsonObject
    {
        ["providers"] = new JsonArray(new JsonObject { ["provider"] = provider, ["entries"] = new JsonArray([.. rows.Select(r => (JsonNode)r)]) }),
    };
}

public class SignInPoolRulesTests
{
    private static readonly SignInProblem Missing = new("anthropic", "Anthropic", Expired: false);
    private static readonly SignInProblem Expired = new("anthropic", "Anthropic", Expired: true);

    private static IReadOnlyList<PoolRow> Rows(params JsonObject[] rows) => SignInPool.Parse(PoolJson.Pool("anthropic", rows));

    [Fact]
    public void Given_a_pool_listing_When_parsed_Then_the_anthropic_rows_carry_their_fields()
    {
        // Given
        var body = new JsonObject
        {
            ["providers"] = new JsonArray(
                new JsonObject { ["provider"] = "openrouter", ["entries"] = new JsonArray(PoolJson.Row(1, "zzz")) },
                new JsonObject { ["provider"] = "anthropic", ["entries"] = new JsonArray(PoolJson.Row(2, "abc123", "Work", "hermes_pkce", 3, "dead", 7)) }),
        };

        // When
        var rows = SignInPool.Parse(body);

        // Then
        Assert.Equal(new PoolRow(2, "abc123", "Work", "oauth", "hermes_pkce", 3, "dead", 7), Assert.Single(rows));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"providers":[{"provider":"anthropic"}]}""")]
    [InlineData("""{"providers":[{"provider":"anthropic","entries":[{"index":1}]}]}""")]
    [InlineData("""{"providers":"x"}""")]
    public void Given_a_listing_that_is_not_a_pool_When_parsed_Then_there_are_no_rows(string json)
    {
        // Given
        var body = JsonNode.Parse(json);

        // When
        var rows = SignInPool.Parse(body);

        // Then
        Assert.Empty(rows);
    }

    [Fact]
    public void Given_a_dead_hermes_login_When_stale_rows_are_found_Then_it_is_listed()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "old", status: "dead"), PoolJson.Row(2, "new", status: "ok"));

        // When
        var stale = SignInPool.Stale(rows);

        // Then
        Assert.Equal(["old"], stale.Select(r => r.Id));
    }

    [Fact]
    public void Given_the_plain_pkce_source_When_stale_rows_are_found_Then_it_counts_as_a_hermes_login()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "old", source: "hermes_pkce", status: "dead"));

        // When
        var stale = SignInPool.Stale(rows);

        // Then
        Assert.Equal(["old"], stale.Select(r => r.Id));
    }

    [Fact]
    public void Given_dead_rows_that_are_not_hermes_logins_When_stale_rows_are_found_Then_none_are_listed()
    {
        // Given
        var rows = Rows(
            PoolJson.Row(1, "cc", source: "claude_code", status: "dead"),
            PoolJson.Row(2, "key", source: "manual", status: "dead", auth: "api_key"),
            PoolJson.Row(3, "keyp", source: PoolJson.Pkce, status: "dead", auth: "api_key"));

        // When
        var stale = SignInPool.Stale(rows);

        // Then
        Assert.Empty(stale);
    }

    [Fact]
    public void Given_a_rate_limited_login_When_stale_rows_are_found_Then_it_is_kept_because_it_recovers()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "busy", status: "exhausted"), PoolJson.Row(2, "fresh", status: null));

        // When
        var stale = SignInPool.Stale(rows);

        // Then
        Assert.Empty(stale);
    }

    [Fact]
    public void Given_two_logins_and_only_one_ever_used_When_unused_copies_are_found_Then_the_unused_one_is_listed()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", requests: 0, priority: 0), PoolJson.Row(2, "b", requests: 40, priority: 1));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Equal(["a"], unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_two_logins_that_were_both_used_When_unused_copies_are_found_Then_none_are_listed()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", requests: 3), PoolJson.Row(2, "b", requests: 40));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Empty(unused);
    }

    [Fact]
    public void Given_one_login_When_unused_copies_are_found_Then_none_are_listed_even_if_never_used()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", requests: 0));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Empty(unused);
    }

    [Fact]
    public void Given_equal_use_When_unused_copies_are_found_Then_the_lowest_priority_number_is_kept()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", priority: 2), PoolJson.Row(2, "b", priority: 0), PoolJson.Row(3, "c", priority: 1));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Equal(["a", "c"], unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_equal_use_and_priority_When_unused_copies_are_found_Then_the_first_listed_is_kept()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a"), PoolJson.Row(2, "b"));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Equal(["b"], unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_the_busiest_login_is_listed_last_When_unused_copies_are_found_Then_it_is_the_one_kept()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", priority: 0, requests: 0), PoolJson.Row(2, "b", priority: 1, requests: 0), PoolJson.Row(3, "c", priority: 2, requests: 9));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Equal(["a", "b"], unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_login_with_use_next_to_a_copy_with_no_use_but_better_priority_When_unused_copies_are_found_Then_use_wins()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "a", priority: 0, requests: 0), PoolJson.Row(2, "b", priority: 5, requests: 1));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Equal(["a"], unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_no_live_hermes_login_When_unused_copies_are_found_Then_none_are_listed()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "cc", source: "claude_code"), PoolJson.Row(2, "dead", status: "dead"));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Empty(unused);
        Assert.Empty(SignInPool.Unused([]));
    }

    [Fact]
    public void Given_a_row_with_no_label_When_parsed_Then_its_id_stands_in_for_the_label()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "abc123", label: ""));

        // When
        var rows = SignInPool.Parse(body);

        // Then
        Assert.Equal("abc123", Assert.Single(rows).Label);
    }

    [Fact]
    public void Given_a_claude_code_row_and_one_hermes_login_When_unused_copies_are_found_Then_nothing_is_a_duplicate()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "cc", source: "claude_code"), PoolJson.Row(2, "h"), PoolJson.Row(3, "key", source: "manual", auth: "api_key"));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Empty(unused);
    }

    [Fact]
    public void Given_a_dead_login_beside_a_live_one_When_unused_copies_are_found_Then_the_dead_one_is_left_to_the_stale_cleanup()
    {
        // Given
        var rows = Rows(PoolJson.Row(1, "dead", status: "dead"), PoolJson.Row(2, "live"));

        // When
        var unused = SignInPool.Unused(rows);

        // Then
        Assert.Empty(unused);
    }

    [Fact]
    public void Given_three_logins_with_a_claude_code_row_When_the_cleanup_is_read_Then_it_counts_only_the_hermes_logins()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "cc", source: "claude_code"), PoolJson.Row(2, "a", requests: 5), PoolJson.Row(3, "b"), PoolJson.Row(4, "c", source: "hermes_pkce"));

        // When
        var cleanup = SignInPool.Cleanup(body, null);

        // Then
        Assert.NotNull(cleanup);
        Assert.Equal(3, cleanup.Total);
        Assert.Equal(["b", "c"], cleanup.Unused.Select(r => r.Id));
        Assert.Empty(cleanup.Stale);
    }

    [Fact]
    public void Given_a_dead_login_and_an_anthropic_sign_in_problem_When_the_cleanup_is_read_Then_the_stale_row_is_offered()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "old", status: "dead"));

        // When
        var expired = SignInPool.Cleanup(body, Expired);
        var missing = SignInPool.Cleanup(body, Missing);

        // Then
        Assert.Equal(["old"], expired!.Stale.Select(r => r.Id));
        Assert.Equal(["old"], missing!.Stale.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_dead_login_and_no_sign_in_problem_When_the_cleanup_is_read_Then_there_is_nothing_to_offer()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "old", status: "dead"));

        // When
        var cleanup = SignInPool.Cleanup(body, null);

        // Then
        Assert.Null(cleanup);
    }

    [Fact]
    public void Given_a_dead_login_and_another_providers_sign_in_problem_When_the_cleanup_is_read_Then_there_is_nothing_to_offer()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "old", status: "dead"));

        // When
        var cleanup = SignInPool.Cleanup(body, new SignInProblem("openrouter", "OpenRouter", Expired: false));

        // Then
        Assert.Null(cleanup);
    }

    [Fact]
    public void Given_unused_copies_and_another_providers_sign_in_problem_When_the_cleanup_is_read_Then_only_the_copies_are_offered()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "dead", status: "dead"), PoolJson.Row(2, "a", requests: 4), PoolJson.Row(3, "b"));

        // When
        var cleanup = SignInPool.Cleanup(body, new SignInProblem("openrouter", "OpenRouter", Expired: false));

        // Then
        Assert.Empty(cleanup!.Stale);
        Assert.Equal(["b"], cleanup.Unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_pool_with_nothing_to_clean_When_the_cleanup_is_read_Then_it_is_null()
    {
        // Given
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "a", requests: 3), PoolJson.Row(2, "cc", source: "claude_code"));

        // When
        var cleanup = SignInPool.Cleanup(body, Expired);

        // Then
        Assert.Null(cleanup);
    }

    [Fact]
    public void Given_different_unused_copies_When_the_dismiss_key_is_made_Then_it_differs_and_names_the_agent()
    {
        // Given
        SignInCleanup Make(params string[] ids) => SignInPool.Cleanup(PoolJson.Pool("anthropic", [PoolJson.Row(1, "keep", requests: 9), .. ids.Select((id, i) => PoolJson.Row(i + 2, id))]), null)!;

        // When
        var one = Make("a").DismissKey("laptop", "helper");
        var same = Make("a").DismissKey("laptop", "helper");
        var other = Make("b").DismissKey("laptop", "helper");
        var machine = Make("a").DismissKey("studio", "helper");
        var agent = Make("a").DismissKey("laptop", "writer");

        // Then
        Assert.Equal(one, same);
        Assert.Equal(4, new[] { one, other, machine, agent }.Distinct().Count());
    }

    [Fact]
    public void Given_the_same_rows_listed_twice_When_cleanups_are_compared_Then_they_are_equal()
    {
        // Given
        SignInCleanup Make() => SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a"), PoolJson.Row(3, "old", status: "dead")), Expired)!;

        // When
        var (first, second) = (Make(), Make());

        // Then
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Given_cleanups_that_list_the_same_rows_but_count_a_different_total_When_compared_Then_they_are_not_equal()
    {
        // Given
        var two = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a")), null)!;
        var three = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a"), PoolJson.Row(3, "other", requests: 4)), null)!;

        // When / Then
        Assert.Equal(two.Unused, three.Unused);
        Assert.NotEqual(two, three);
    }

    [Fact]
    public void Given_cleanups_that_differ_in_a_list_When_compared_Then_they_are_not_equal()
    {
        // Given
        var one = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a")), null)!;
        var other = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "b")), null)!;
        var staleOne = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "x", status: "dead")), Expired)!;
        var staleOther = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "y", status: "dead")), Expired)!;

        // When / Then
        Assert.NotEqual(one, other);
        Assert.NotEqual(staleOne, staleOther);
    }
}

public class SignInPoolRemovalTests
{
    // A pool the test can watch: Hermes re-numbers rows after each removal, and every call is recorded.
    private sealed class Pool(params JsonObject[] rows)
    {
        public List<JsonObject> Rows = [.. rows];
        public readonly List<string> Deleted = [];
        public readonly List<int> Indexes = [];
        public int Lists;
        public Func<Pool, int, Task>? OnDelete;
        public bool Stuck;

        public Task<JsonNode?> ListAsync(CancellationToken _)
        {
            Lists++;
            var numbered = Rows.Select((r, i) => { var c = (JsonObject)r.DeepClone(); c["index"] = i + 1; return c; }).ToArray();
            return Task.FromResult<JsonNode?>(PoolJson.Pool("anthropic", numbered));
        }

        public async Task DeleteAsync(int index, CancellationToken _)
        {
            Indexes.Add(index);
            var row = Rows[index - 1];
            Deleted.Add((string)row["id"]!);
            if (OnDelete is not null) await OnDelete(this, index);
            if (!Stuck) Rows.Remove(row);
        }
    }

    [Fact]
    public async Task Given_two_unused_copies_When_removed_Then_each_is_deleted_by_its_index_at_that_moment()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "a"), PoolJson.Row(2, "b", priority: 1), PoolJson.Row(3, "keep", priority: 2, requests: 8));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["a", "b"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal(2, removed);
        Assert.Equal(["a", "b"], pool.Deleted);
        Assert.Equal([1, 1], pool.Indexes);
        Assert.Equal(["keep"], pool.Rows.Select(r => (string)r["id"]!));
        Assert.True(pool.Lists >= 3);
    }

    [Fact]
    public async Task Given_the_list_shifted_since_the_card_was_drawn_When_removed_Then_the_row_is_found_by_id_not_by_old_index()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "new", requests: 5), PoolJson.Row(2, "copy"));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["copy"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal(1, removed);
        Assert.Equal([2], pool.Indexes);
        Assert.Equal(["copy"], pool.Deleted);
    }

    [Fact]
    public async Task Given_a_copy_was_used_since_the_card_was_drawn_When_removed_Then_it_is_left_alone()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "a", requests: 4), PoolJson.Row(2, "b", requests: 1));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["b"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal((0, 0), (removed, pool.Deleted.Count));
    }

    [Fact]
    public async Task Given_a_row_that_was_not_on_the_card_When_removed_Then_it_is_left_alone_even_if_it_looks_unused()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "listed"), PoolJson.Row(3, "unlisted"));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["listed"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal(["listed"], pool.Deleted);
        Assert.Equal(1, removed);
    }

    [Fact]
    public async Task Given_a_dead_login_and_a_claude_code_row_When_the_stale_cleanup_runs_Then_only_the_dead_hermes_login_goes()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "cc", source: "claude_code", status: "dead"), PoolJson.Row(2, "old", status: "dead"), PoolJson.Row(3, "live", requests: 2));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Stale, ["cc", "old", "live"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal(1, removed);
        Assert.Equal(["old"], pool.Deleted);
    }

    [Fact]
    public async Task Given_a_stale_login_that_came_back_to_life_When_the_stale_cleanup_runs_Then_it_is_kept()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "old", status: "ok"));

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Stale, ["old"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task Given_a_removal_that_fails_midway_When_removed_Then_the_error_surfaces_and_later_rows_are_not_tried()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a"), PoolJson.Row(3, "b"))
        {
            OnDelete = (_, _) => throw new HttpRequestException("500"),
        };

        // When
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => SignInPool.RemoveAsync(CleanupKind.Unused, ["a", "b"], pool.ListAsync, pool.DeleteAsync));

        // Then
        Assert.Equal("500", failure.Message);
        Assert.Equal(["a"], pool.Deleted);
    }

    [Fact]
    public async Task Given_a_delete_that_does_not_take_effect_When_removed_Then_it_stops_instead_of_looping()
    {
        // Given
        var pool = new Pool(PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a")) { Stuck = true };

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["a"], pool.ListAsync, pool.DeleteAsync);

        // Then
        Assert.Equal((1, 1), (removed, pool.Deleted.Count));
    }

    [Fact]
    public async Task Given_a_listing_that_cannot_be_read_When_removed_Then_nothing_is_deleted()
    {
        // Given
        var deleted = 0;

        // When
        var removed = await SignInPool.RemoveAsync(CleanupKind.Unused, ["a"], _ => Task.FromResult<JsonNode?>(null), (_, _) => { deleted++; return Task.CompletedTask; });

        // Then
        Assert.Equal((0, 0), (removed, deleted));
    }

    [Fact]
    public async Task Given_the_user_stops_it_When_removed_Then_it_stops_before_the_next_delete()
    {
        // Given
        using var stop = new CancellationTokenSource();
        var pool = new Pool(PoolJson.Row(1, "keep", requests: 9), PoolJson.Row(2, "a"), PoolJson.Row(3, "b"))
        {
            OnDelete = (_, _) => { stop.Cancel(); return Task.CompletedTask; },
        };

        // When
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SignInPool.RemoveAsync(CleanupKind.Unused, ["a", "b"], pool.ListAsync, pool.DeleteAsync, stop.Token));

        // Then
        Assert.Equal(["a"], pool.Deleted);
    }
}

public class SignInCleanupProblemTests
{
    private static readonly SignInProblem Expired = new("anthropic", "Anthropic", Expired: true);

    private static SignInCleanup Copies() => SignInPool.Cleanup(PoolJson.Pool("anthropic",
        PoolJson.Row(1, "keep1", label: "main", requests: 30), PoolJson.Row(2, "a1b2c3", label: "work account"), PoolJson.Row(3, "d4e5f6", label: "work account")), null)!;

    private static SignInCleanup Stale() => SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "dead01", label: "old login", status: "dead")), Expired)!;

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2030-01-01T10:00:00Z");

    [Fact]
    public void Given_unused_copies_When_the_notice_is_made_Then_it_names_the_count_the_agent_and_each_row_to_remove()
    {
        // Given
        var problem = new AgentProblem("helper", null, null, null, Copies());

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal("3 Anthropic sign-ins on Helper", notice.Title);
        Assert.Equal("3 Anthropic sign-ins", notice.Tooltip);
        var item = Assert.Single(notice.Items);
        Assert.Equal(ProblemKind.DuplicateSignIns, item.Kind);
        Assert.Contains("copy left by signing in again", item.Text);
        Assert.Contains("keep them if they are different accounts", item.Text);
        Assert.Null(item.Command);
        Assert.Equal(["work account · a1b2c3 · never used", "work account · d4e5f6 · never used"], notice.Rows);
        Assert.Empty(notice.Commands);
    }

    [Fact]
    public void Given_unused_copies_When_the_notice_is_made_Then_its_dismiss_key_is_the_cleanups()
    {
        // Given
        var copies = Copies();
        var problem = new AgentProblem("helper", null, null, null, copies);

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal([copies.DismissKey("laptop", "helper")], notice.DismissKeys);
    }

    [Fact]
    public void Given_an_expired_sign_in_with_a_dead_row_When_the_notice_is_made_Then_the_auth_add_command_stays_and_the_row_is_listed()
    {
        // Given
        var problem = new AgentProblem("helper", null, Expired, null, Stale());

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal("Helper can't run messages", notice.Title);
        Assert.Equal(["hermes -p helper auth add anthropic"], notice.Commands);
        Assert.Equal(["old login · dead01 · expired"], notice.Rows);
        Assert.Single(notice.Items);
    }

    [Fact]
    public void Given_an_expired_sign_in_and_unused_copies_When_the_notice_is_made_Then_both_items_show_and_title_is_the_sign_in_one()
    {
        // Given
        var cleanup = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "dead01", label: "old", status: "dead"), PoolJson.Row(2, "k", requests: 3), PoolJson.Row(3, "c1", label: "copy")), Expired)!;
        var problem = new AgentProblem("helper", null, Expired, null, cleanup);

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal("Helper can't run messages", notice.Title);
        Assert.Equal([ProblemKind.SignInExpired, ProblemKind.DuplicateSignIns], notice.Items.Select(i => i.Kind));
        Assert.Equal(["old · dead01 · expired", "copy · c1 · never used"], notice.Rows);
    }

    [Fact]
    public void Given_copies_beside_a_memory_problem_When_the_notice_is_made_Then_the_title_says_the_agent_needs_attention()
    {
        // Given
        var memory = new HonchoMismatch("helper", "hermes_old", "hermes_helper", "/p/honcho.json", "h");
        var problem = new AgentProblem("helper", null, null, memory, Copies());

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal("Helper needs attention", notice.Title);
        Assert.Equal(2, notice.Items.Count);
    }

    [Fact]
    public void Given_the_copies_were_dismissed_When_the_problem_is_filtered_Then_nothing_is_left()
    {
        // Given
        var copies = Copies();
        var problem = new AgentProblem("helper", null, null, null, copies);

        // When
        var left = problem.Without(new HashSet<string> { copies.DismissKey("laptop", "helper") }, "laptop");

        // Then
        Assert.Null(left);
    }

    [Fact]
    public void Given_copies_dismissed_for_another_agent_When_the_problem_is_filtered_Then_it_stays()
    {
        // Given
        var copies = Copies();
        var problem = new AgentProblem("helper", null, null, null, copies);

        // When
        var left = problem.Without(new HashSet<string> { copies.DismissKey("laptop", "writer") }, "laptop");

        // Then
        Assert.Same(problem, left);
    }

    [Fact]
    public void Given_copies_dismissed_beside_an_expired_sign_in_with_a_dead_row_When_filtered_Then_the_sign_in_and_its_cleanup_stay()
    {
        // Given
        var cleanup = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "dead01", status: "dead"), PoolJson.Row(2, "k", requests: 3), PoolJson.Row(3, "c1")), Expired)!;
        var problem = new AgentProblem("helper", null, Expired, null, cleanup);

        // When
        var left = problem.Without(new HashSet<string> { cleanup.DismissKey("laptop", "helper") }, "laptop");

        // Then
        Assert.NotNull(left?.SignIn);
        Assert.Equal(["dead01"], left!.Cleanup!.Stale.Select(r => r.Id));
        Assert.Empty(left.Cleanup.Unused);
    }

    [Fact]
    public void Given_an_expired_sign_in_and_only_copies_dismissed_When_filtered_Then_the_sign_in_stays_and_no_cleanup_is_left()
    {
        // Given
        var cleanup = SignInPool.Cleanup(PoolJson.Pool("anthropic", PoolJson.Row(1, "k", requests: 3), PoolJson.Row(2, "c1")), Expired)!;
        var problem = new AgentProblem("helper", null, Expired, null, cleanup);

        // When
        var left = problem.Without(new HashSet<string> { cleanup.DismissKey("laptop", "helper") }, "laptop");

        // Then
        Assert.NotNull(left?.SignIn);
        Assert.Null(left!.Cleanup);
    }

    [Fact]
    public void Given_copies_beside_a_dismissed_delivery_When_filtered_Then_the_copies_remain()
    {
        // Given
        var delivery = new DeliveryFailure("d1", "boom", Now);
        var problem = new AgentProblem("helper", delivery, null, null, Copies());

        // When
        var left = problem.Without(new HashSet<string> { "d1" }, "laptop");

        // Then
        Assert.Null(left!.Delivery);
        Assert.Equal(["a1b2c3", "d4e5f6"], left.Cleanup!.Unused.Select(r => r.Id));
    }

    [Fact]
    public void Given_dead_rows_and_copies_but_no_sign_in_problem_When_the_notice_is_made_Then_only_the_copies_are_listed()
    {
        // Given
        var cleanup = new SignInCleanup([new PoolRow(1, "dead01", "old", "oauth", PoolJson.Pkce, 0, "dead", 0)], Copies().Unused, 3);
        var problem = new AgentProblem("helper", null, null, null, cleanup);

        // When
        var notice = problem.Notice("laptop", "Helper", "Laptop", Now);

        // Then
        Assert.Equal(["work account · a1b2c3 · never used", "work account · d4e5f6 · never used"], notice.Rows);
    }

    [Fact]
    public void Given_the_sign_in_notice_was_dismissed_When_only_a_dead_row_remained_Then_nothing_is_left()
    {
        // Given
        var problem = new AgentProblem("helper", null, Expired, null, Stale());

        // When
        var left = problem.Without(new HashSet<string> { Expired.DismissKey("laptop", "helper") }, "laptop");

        // Then
        Assert.Null(left);
    }

    [Fact]
    public void Given_an_expired_sign_in_with_a_dead_row_and_nothing_dismissed_When_filtered_Then_the_problem_is_unchanged()
    {
        // Given
        var problem = new AgentProblem("helper", null, Expired, null, Stale());

        // When
        var left = problem.Without(new HashSet<string>(), "laptop");

        // Then
        Assert.Same(problem, left);
    }

    [Fact]
    public async Task Given_an_agent_with_unused_copies_When_scanned_Then_the_problem_carries_the_cleanup()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var body = PoolJson.Pool("anthropic", PoolJson.Row(1, "k", requests: 3), PoolJson.Row(2, "c1"));
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}"""));
        Task<JsonNode?> Pool(string _, CancellationToken __) => Task.FromResult<JsonNode?>(body);

        // When
        var found = await new MachineProblemScan(files, Options, Pool).ScanAsync([new AgentHome("coder", "/h/profiles/coder")]);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal(["c1"], problem.Cleanup!.Unused.Select(r => r.Id));
    }

    [Fact]
    public async Task Given_an_expired_sign_in_and_a_dead_row_When_scanned_Then_the_sign_in_problem_carries_the_stale_row()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false,"reauth_required":true}]}"""));
        Task<JsonNode?> Pool(string _, CancellationToken __) => Task.FromResult<JsonNode?>(PoolJson.Pool("anthropic", PoolJson.Row(1, "dead01", status: "dead")));

        // When
        var found = await new MachineProblemScan(files, Options, Pool).ScanAsync([new AgentHome("coder", "/h/profiles/coder")]);

        // Then
        var problem = Assert.Single(found);
        Assert.True(problem.SignIn!.Expired);
        Assert.Equal(["dead01"], problem.Cleanup!.Stale.Select(r => r.Id));
    }

    [Fact]
    public async Task Given_a_pool_that_cannot_be_read_When_scanned_Then_the_other_problems_still_show()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}"""));
        Task<JsonNode?> Pool(string _, CancellationToken __) => throw new HttpRequestException("404");

        // When
        var found = await new MachineProblemScan(files, Options, Pool).ScanAsync([new AgentHome("coder", "/h/profiles/coder")]);

        // Then
        var problem = Assert.Single(found);
        Assert.NotNull(problem.SignIn);
        Assert.Null(problem.Cleanup);
    }

    [Fact]
    public async Task Given_a_healthy_agent_with_one_login_When_scanned_Then_there_is_no_problem()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        Task<JsonNode?> Options(string _, CancellationToken __) => Task.FromResult<JsonNode?>(JsonNode.Parse("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}"""));
        Task<JsonNode?> Pool(string _, CancellationToken __) => Task.FromResult<JsonNode?>(PoolJson.Pool("anthropic", PoolJson.Row(1, "k", requests: 3)));

        // When
        var found = await new MachineProblemScan(files, Options, Pool).ScanAsync([new AgentHome("coder", "/h/profiles/coder")]);

        // Then
        Assert.Empty(found);
    }
}

public class SignInPoolClientTests
{
    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, string? Home)> Calls = [];

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path, profileHome));
            return Task.FromResult(new RestResponse(path == "/api/profiles" ? JsonNode.Parse("""{"profiles":[{"name":"coder","path":"/h/profiles/coder"}]}""") : PoolJson.Pool("anthropic", PoolJson.Row(1, "a")), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path, profileHome));
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(new JsonObject());
    }

    [Fact]
    public async Task Given_an_agent_When_its_pool_is_listed_Then_the_route_names_the_agent()
    {
        // Given
        var rest = new Rest();
        var client = new AgentsClient(rest, new NoRpc(), local: false);

        // When
        var body = await client.CredentialPoolAsync("my agent");

        // Then
        Assert.Equal(("GET", "/api/credentials/pool?profile=my%20agent", null), rest.Calls[^1]);
        Assert.Single(SignInPool.Parse(body));
    }

    [Fact]
    public async Task Given_an_agent_When_a_pool_row_is_removed_Then_the_route_names_provider_index_and_agent()
    {
        // Given
        var rest = new Rest();
        var client = new AgentsClient(rest, new NoRpc(), local: false);

        // When
        await client.RemoveCredentialAsync("coder", "openrouter", 2);

        // Then
        Assert.Equal(("DELETE", "/api/credentials/pool/openrouter/2?profile=coder", null), rest.Calls[^1]);
    }
}
