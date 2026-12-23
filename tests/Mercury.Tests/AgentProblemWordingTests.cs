using System.Text.Json.Nodes;
using Mercury.Core.Groups.Store;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class AgentProblemWordingTests
{
    // The strings below are Hermes's own (runtime_provider.py, auth_codex.py, error_classifier.py, failure_reasons.py).
    [Fact]
    public void Given_hermes_missing_anthropic_credentials_error_When_worded_Then_it_says_not_signed_in_and_gives_the_fix()
    {
        // Given
        const string error = "No Anthropic credentials found. Run 'hermes auth add anthropic' to sign in, or set ANTHROPIC_TOKEN / ANTHROPIC_API_KEY.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to Anthropic", "hermes -p coder auth add anthropic"), wording);
    }

    [Fact]
    public void Given_a_missing_credentials_error_with_no_command_When_worded_Then_the_command_is_built_from_the_provider()
    {
        // Given
        const string error = "No Anthropic credentials found.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal("hermes -p coder auth add anthropic", wording.Command);
    }

    [Fact]
    public void Given_a_missing_credentials_error_for_a_provider_with_a_spaced_name_and_no_command_When_worded_Then_no_command_is_guessed()
    {
        // Given
        const string error = "No Acme Cloud credentials found.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal("Not signed in to Acme Cloud", wording.Reason);
        Assert.Null(wording.Command);
    }

    [Fact]
    public void Given_a_missing_credentials_error_for_a_known_provider_with_a_spaced_name_When_worded_Then_its_id_names_the_fix()
    {
        // Given / When
        var wording = AgentProblemWording.ForError("No Nous Portal credentials found.", "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to Nous Portal", "hermes -p coder auth add nous"), wording);
    }

    [Fact]
    public void Given_a_no_usable_credentials_error_naming_a_provider_When_worded_Then_the_provider_slug_names_the_fix()
    {
        // Given
        const string error = "No usable credentials found for provider 'openrouter'. Set OPENROUTER_API_KEY.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to openrouter", "hermes -p coder auth add openrouter"), wording);
    }

    [Fact]
    public void Given_hermes_codex_credentials_stored_error_with_an_oauth_command_When_worded_Then_the_command_keeps_its_type_flag()
    {
        // Given
        const string error = "No xAI OAuth credentials found. Run `hermes auth add xai-oauth --type oauth` first.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to xAI", "hermes -p coder auth add xai-oauth --type oauth"), wording);
    }

    [Fact]
    public void Given_a_codex_credentials_stored_error_When_worded_Then_it_is_not_signed_in_with_the_command_from_the_text()
    {
        // Given
        const string error = "No Codex credentials stored. Run `hermes auth add openai-codex` to authenticate.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to Codex", "hermes -p coder auth add openai-codex"), wording);
    }

    [Fact]
    public void Given_a_command_that_already_names_a_profile_When_worded_Then_it_uses_the_agent_profile_once()
    {
        // Given
        const string error = "No Anthropic credentials found. Run 'hermes -p other auth add anthropic' to sign in.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal("hermes -p coder auth add anthropic", wording.Command);
    }

    [Theory]
    [InlineData("Anthropic OAuth refresh token is invalid or expired", "Sign-in expired for Anthropic")]
    [InlineData("OAuth access token has been revoked (anthropic)", "Sign-in expired for Anthropic")]
    [InlineData("nous: reauth_required", "Sign-in expired for Nous Portal")]
    [InlineData("Codex refresh token was already consumed by another client", "Sign-in expired for Codex")]
    [InlineData("Session expired and no refresh token is available.", "Sign-in expired")]
    [InlineData("Anthropic: invalid_grant", "Sign-in expired for Anthropic")]
    [InlineData("Your sign-in has expired (nous)", "Sign-in expired for Nous Portal")]
    [InlineData("token revoked by the user", "Sign-in expired")]
    [InlineData("OAuth access token has been revoked by Claude", "Sign-in expired for Anthropic")]
    [InlineData("xAI: reauth_required", "Sign-in expired for xAI")]
    [InlineData("openrouter: token expired", "Sign-in expired for OpenRouter")]
    public void Given_an_expired_or_revoked_sign_in_error_When_worded_Then_it_says_the_sign_in_expired(string error, string reason)
    {
        // Given / When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(ProblemKind.SignInExpired, wording.Kind);
        Assert.Equal(reason, wording.Reason);
    }

    [Fact]
    public void Given_an_expired_sign_in_for_a_known_provider_When_worded_Then_the_fix_signs_in_again()
    {
        // Given / When
        var wording = AgentProblemWording.ForError("OAuth access token has been revoked (anthropic)", "coder");

        // Then
        Assert.Equal("hermes -p coder auth add anthropic", wording.Command);
    }

    [Fact]
    public void Given_an_expired_sign_in_for_no_known_provider_When_worded_Then_there_is_no_command()
    {
        // Given / When
        var wording = AgentProblemWording.ForError("Session expired and no refresh token is available.", "coder");

        // Then
        Assert.Null(wording.Command);
    }

    [Theory]
    [InlineData("Error code: 401 - {'type': 'error', 'error': {'type': 'authentication_error'}} (Anthropic)", "Anthropic rejected the sign-in")]
    [InlineData("invalid api key for openrouter", "OpenRouter rejected the sign-in")]
    [InlineData("HTTP 403 from the provider", "The provider rejected the sign-in")]
    [InlineData("authentication_error (Anthropic)", "Anthropic rejected the sign-in")]
    [InlineData("Error code: 403 (Anthropic)", "Anthropic rejected the sign-in")]
    [InlineData("Incorrect invalid_api_key supplied (openrouter)", "OpenRouter rejected the sign-in")]
    [InlineData("status code: 401 from the provider", "The provider rejected the sign-in")]
    public void Given_an_authentication_error_When_worded_Then_it_says_the_provider_rejected_the_sign_in(string error, string reason)
    {
        // Given / When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(ProblemKind.SignInRejected, wording.Kind);
        Assert.Equal(reason, wording.Reason);
    }

    [Theory]
    [InlineData("Error code: 429 - rate limited (Anthropic)", "Hit Anthropic's rate limit")]
    [InlineData("rate_limit_error: slow down", "Hit the provider's rate limit")]
    [InlineData("Error code: 429 (Anthropic)", "Hit Anthropic's rate limit")]
    [InlineData("HTTP 429 from the provider", "Hit the provider's rate limit")]
    public void Given_a_rate_limit_error_When_worded_Then_it_says_the_rate_limit_was_hit(string error, string reason)
    {
        // Given / When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.RateLimited, reason, null), wording);
    }

    [Fact]
    public void Given_an_error_that_is_both_revoked_and_authentication_error_When_worded_Then_expired_wins_over_rejected()
    {
        // Given
        const string error = "authentication_error: OAuth access token has been revoked (anthropic)";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(ProblemKind.SignInExpired, wording.Kind);
    }

    [Fact]
    public void Given_a_missing_credentials_error_that_also_mentions_authentication_When_worded_Then_not_signed_in_wins()
    {
        // Given
        const string error = "authentication_error. No Anthropic credentials found. Run 'hermes auth add anthropic'.";

        // When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(ProblemKind.NotSignedIn, wording.Kind);
    }

    [Fact]
    public void Given_an_authentication_error_that_also_mentions_a_rate_limit_When_worded_Then_authentication_wins()
    {
        // Given / When
        var wording = AgentProblemWording.ForError("401 unauthorized after rate limit retries", "coder");

        // Then
        Assert.Equal(ProblemKind.SignInRejected, wording.Kind);
    }

    [Theory]
    [InlineData("boom")]
    [InlineData("")]
    [InlineData(null)]
    public void Given_an_error_it_does_not_know_When_worded_Then_it_is_the_plain_unknown_reason(string? error)
    {
        // Given / When
        var wording = AgentProblemWording.ForError(error, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.Unknown, "A message sent to it didn't run", null), wording);
    }

    [Fact]
    public void Given_an_error_with_a_number_that_is_not_a_status_When_worded_Then_it_is_not_taken_for_a_status_code()
    {
        // Given / When
        var wording = AgentProblemWording.ForError("wrote 14290 bytes then stopped", "coder");

        // Then
        Assert.Equal(ProblemKind.Unknown, wording.Kind);
    }

    [Fact]
    public void Given_a_provider_with_no_sign_in_When_worded_Then_it_says_not_signed_in_with_the_fix_for_that_agent()
    {
        // Given
        var signIn = new SignInProblem("anthropic", "Anthropic", Expired: false);

        // When
        var wording = AgentProblemWording.ForSignIn(signIn, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.NotSignedIn, "Not signed in to Anthropic", "hermes -p coder auth add anthropic"), wording);
    }

    [Fact]
    public void Given_a_provider_whose_sign_in_expired_When_worded_Then_it_says_sign_in_expired()
    {
        // Given
        var signIn = new SignInProblem("nous", "Nous Portal", Expired: true);

        // When
        var wording = AgentProblemWording.ForSignIn(signIn, "coder");

        // Then
        Assert.Equal(new ProblemWording(ProblemKind.SignInExpired, "Sign-in expired for Nous Portal", "hermes -p coder auth add nous"), wording);
    }
}

public class AgentProblemNoticeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");
    private static readonly SignInProblem Missing = new("anthropic", "Anthropic", Expired: false);

    private static DeliveryFailure Failure(string error, int hoursAgo = 10, string id = "d1") => new(id, error, Now.AddHours(-hoursAgo));

    private static ProblemNotice Notice(AgentProblem problem) => problem.Notice("h1", "Coder", "Orchard", Now);

    [Fact]
    public void Given_only_a_missing_sign_in_When_a_notice_is_made_Then_it_names_the_agent_the_machine_and_the_fix()
    {
        // Given
        var problem = new AgentProblem("coder", null, Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("Coder can't run messages", notice.Title);
        Assert.Equal("Not signed in to Anthropic", notice.Tooltip);
        var item = Assert.Single(notice.Items);
        Assert.Equal("Not signed in to Anthropic on Orchard.", item.Text);
        Assert.Equal(["hermes -p coder auth add anthropic"], notice.Commands);
        Assert.Null(notice.Raw);
    }

    [Fact]
    public void Given_a_failed_delivery_with_missing_credentials_When_a_notice_is_made_Then_the_sentence_says_what_happened_and_how_long_ago()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("No Anthropic credentials found. Run 'hermes auth add anthropic' to sign in."), null);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("Coder can't run messages", notice.Title);
        var item = Assert.Single(notice.Items);
        Assert.Equal("Not signed in to Anthropic on Orchard. A message sent to it 10h ago didn't run.", item.Text);
        Assert.Equal(["hermes -p coder auth add anthropic"], notice.Commands);
    }

    [Fact]
    public void Given_a_failed_delivery_When_a_notice_is_made_Then_the_raw_error_is_only_in_the_details()
    {
        // Given
        const string raw = "No Anthropic credentials found. Run 'hermes auth add anthropic' to sign in.";
        var problem = new AgentProblem("coder", Failure(raw), null);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal(raw, notice.Raw);
        Assert.DoesNotContain("No Anthropic credentials found", notice.Title + notice.Tooltip + Assert.Single(notice.Items).Text);
    }

    [Fact]
    public void Given_a_raw_error_with_surrounding_blank_space_When_a_notice_is_made_Then_the_details_are_trimmed_and_an_empty_one_is_none()
    {
        // Given / When
        var padded = Notice(new AgentProblem("coder", Failure("  \n boom \n"), null));
        var empty = Notice(new AgentProblem("coder", Failure("   "), null));

        // Then
        Assert.Equal("boom", padded.Raw);
        Assert.Null(empty.Raw);
    }

    [Fact]
    public void Given_an_unknown_failure_When_a_notice_is_made_Then_the_title_and_sentence_stay_plain()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("boom", hoursAgo: 3), null);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("A message to Coder didn't run", notice.Title);
        Assert.Equal("A message sent to it didn't run", notice.Tooltip);
        Assert.Equal("A message sent to it 3h ago didn't run on Orchard.", Assert.Single(notice.Items).Text);
        Assert.Empty(notice.Commands);
        Assert.Equal("boom", notice.Raw);
    }

    [Fact]
    public void Given_a_rate_limited_failure_When_a_notice_is_made_Then_the_title_says_rate_limited_and_there_is_no_command()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("Error code: 429 (Anthropic)", hoursAgo: 0), null);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("Coder is being rate limited", notice.Title);
        Assert.Equal("Hit Anthropic's rate limit on Orchard. A message sent to it just now didn't run.", Assert.Single(notice.Items).Text);
        Assert.Empty(notice.Commands);
    }

    [Fact]
    public void Given_a_sign_in_problem_and_a_rate_limited_delivery_When_a_notice_is_made_Then_the_sign_in_is_listed_first_and_the_title_says_cannot_run()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("Error code: 429 (Anthropic)"), Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("Coder can't run messages", notice.Title);
        Assert.Equal(["Not signed in to Anthropic on Orchard.", "Hit Anthropic's rate limit. A message sent to it 10h ago didn't run."], notice.Items.Select(i => i.Text));
        Assert.Equal("Not signed in to Anthropic · Hit Anthropic's rate limit", notice.Tooltip);
    }

    [Fact]
    public void Given_a_sign_in_problem_and_a_delivery_that_failed_for_the_same_reason_When_a_notice_is_made_Then_the_reason_and_command_are_not_repeated()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("No Anthropic credentials found. Run 'hermes auth add anthropic' to sign in."), Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal(["Not signed in to Anthropic on Orchard.", "A message sent to it 10h ago didn't run."], notice.Items.Select(i => i.Text));
        Assert.Equal(["hermes -p coder auth add anthropic"], notice.Commands);
        Assert.Equal("Not signed in to Anthropic", notice.Tooltip);
    }

    [Fact]
    public void Given_a_sign_in_problem_and_an_unknown_failure_When_a_notice_is_made_Then_the_failure_sentence_has_no_machine()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("boom"), Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal("A message sent to it 10h ago didn't run.", notice.Items[1].Text);
    }

    [Fact]
    public void Given_two_problems_with_different_fixes_When_a_notice_is_made_Then_both_commands_are_listed_in_order_and_copied_together()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("No usable credentials found for provider 'openrouter'."), Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal(["hermes -p coder auth add anthropic", "hermes -p coder auth add openrouter"], notice.Commands);
        Assert.Equal("hermes -p coder auth add anthropic\nhermes -p coder auth add openrouter", notice.CopyText);
    }

    [Fact]
    public void Given_a_delivery_and_a_sign_in_problem_When_a_notice_is_made_Then_each_item_dismisses_by_its_own_key()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("boom", id: "d9"), Missing);

        // When
        var notice = Notice(problem);

        // Then
        Assert.Equal(["sign-in:h1:coder:anthropic:missing", "d9"], notice.DismissKeys);
    }

    [Fact]
    public void Given_an_expired_sign_in_When_its_key_is_made_Then_it_differs_from_the_missing_one_so_a_change_shows_again()
    {
        // Given
        var expired = new SignInProblem("anthropic", "Anthropic", Expired: true);

        // When / Then
        Assert.NotEqual(Missing.DismissKey("h1", "coder"), expired.DismissKey("h1", "coder"));
        Assert.NotEqual(Missing.DismissKey("h1", "coder"), Missing.DismissKey("h2", "coder"));
        Assert.NotEqual(Missing.DismissKey("h1", "coder"), Missing.DismissKey("h1", "writer"));
        Assert.NotEqual(Missing.DismissKey("h1", "coder"), new SignInProblem("nous", "Nous Portal", false).DismissKey("h1", "coder"));
    }

    [Fact]
    public void Given_a_dismissed_sign_in_and_a_live_delivery_When_filtered_Then_only_the_delivery_stays()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("boom"), Missing);

        // When
        var shown = problem.Without(new HashSet<string> { Missing.DismissKey("h1", "coder") }, "h1");

        // Then
        Assert.Null(shown!.SignIn);
        Assert.Equal("d1", shown.Delivery?.DeliveryId);
    }

    [Fact]
    public void Given_a_dismissed_sign_in_alone_When_filtered_Then_the_agent_has_no_problem()
    {
        // Given
        var problem = new AgentProblem("coder", null, Missing);

        // When
        var shown = problem.Without(new HashSet<string> { Missing.DismissKey("h1", "coder") }, "h1");

        // Then
        Assert.Null(shown);
    }

    [Fact]
    public void Given_a_sign_in_dismissed_on_another_machine_When_filtered_Then_this_agents_sign_in_stays()
    {
        // Given
        var problem = new AgentProblem("coder", null, Missing);

        // When
        var shown = problem.Without(new HashSet<string> { Missing.DismissKey("h2", "coder") }, "h1");

        // Then
        Assert.Same(problem, shown);
    }

    [Fact]
    public void Given_a_sign_in_dismissed_as_missing_that_has_since_expired_When_filtered_Then_it_shows_again()
    {
        // Given
        var problem = new AgentProblem("coder", null, new SignInProblem("anthropic", "Anthropic", Expired: true));

        // When
        var shown = problem.Without(new HashSet<string> { Missing.DismissKey("h1", "coder") }, "h1");

        // Then
        Assert.Same(problem, shown);
    }

    [Fact]
    public void Given_both_dismissed_When_filtered_Then_nothing_is_left()
    {
        // Given
        var problem = new AgentProblem("coder", Failure("boom"), Missing);

        // When
        var shown = problem.Without(new HashSet<string> { "d1", Missing.DismissKey("h1", "coder") }, "h1");

        // Then
        Assert.Null(shown);
    }
}

public class FixedSignInFailureTests
{
    private static readonly AgentHome Coder = new("coder", "/h/coder");

    private const string SignedIn = """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true}]}""";
    private const string SignedOut = """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":false}]}""";
    private const string NeedsReauth = """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true,"authenticated":true,"reauth_required":true}]}""";
    private const string Silent = """{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","is_current":true}]}""";

    private static MemoryMachineFiles Failed(string error)
    {
        var files = new MemoryMachineFiles("/h");
        var json = new JsonObject { ["delivery_id"] = "d1", ["status"] = "failed", ["error"] = error };
        files.Put(StorePaths.Join(DeliveryReceipts.FolderOf(Coder.Home), "d1.json"), json.ToJsonString());
        return files;
    }

    private static Task<IReadOnlyList<AgentProblem>> Scan(MemoryMachineFiles files, string? options) =>
        new MachineProblemScan(files, (_, _) => options is null ? throw new HttpRequestException("down") : Task.FromResult<JsonNode?>(JsonNode.Parse(options))).ScanAsync([Coder]);

    [Theory]
    [InlineData("No Anthropic credentials found. Run 'hermes auth add anthropic' to sign in.")]
    [InlineData("OAuth access token has been revoked (anthropic)")]
    [InlineData("Error code: 401 authentication_error (Anthropic)")]
    public async Task Given_a_sign_in_failure_When_the_provider_is_signed_in_again_Then_the_failure_no_longer_shows(string error)
    {
        // Given
        var files = Failed(error);

        // When
        var found = await Scan(files, SignedIn);

        // Then
        Assert.Empty(found);
    }

    [Fact]
    public async Task Given_a_sign_in_failure_When_the_provider_is_still_signed_out_Then_the_failure_stays()
    {
        // Given
        var files = Failed("No Anthropic credentials found.");

        // When
        var found = await Scan(files, SignedOut);

        // Then
        Assert.Equal("d1", Assert.Single(found).Delivery?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_sign_in_failure_When_the_provider_says_reauth_is_required_Then_the_failure_stays()
    {
        // Given
        var files = Failed("OAuth access token has been revoked (anthropic)");

        // When
        var found = await Scan(files, NeedsReauth);

        // Then
        Assert.Equal("d1", Assert.Single(found).Delivery?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_sign_in_failure_When_the_provider_row_does_not_say_it_is_signed_in_Then_the_failure_stays()
    {
        // Given
        var files = Failed("No Anthropic credentials found.");

        // When
        var found = await Scan(files, Silent);

        // Then
        Assert.Single(found);
    }

    [Fact]
    public async Task Given_a_sign_in_failure_When_the_sign_in_lookup_fails_Then_the_failure_stays()
    {
        // Given
        var files = Failed("No Anthropic credentials found.");

        // When
        var found = await Scan(files, null);

        // Then
        Assert.Single(found);
    }

    [Theory]
    [InlineData("Error code: 429 (Anthropic)")]
    [InlineData("boom")]
    public async Task Given_a_failure_that_is_not_about_signing_in_When_the_provider_is_signed_in_Then_the_failure_stays(string error)
    {
        // Given
        var files = Failed(error);

        // When
        var found = await Scan(files, SignedIn);

        // Then
        Assert.Equal("d1", Assert.Single(found).Delivery?.DeliveryId);
    }

    [Fact]
    public async Task Given_a_fixed_sign_in_failure_When_scanned_Then_nothing_is_dismissed_and_a_later_sign_out_shows_it_again()
    {
        // Given
        var files = Failed("No Anthropic credentials found.");
        await Scan(files, SignedIn);

        // When
        var found = await Scan(files, SignedOut);

        // Then
        var problem = Assert.Single(found);
        Assert.Equal("d1", problem.Delivery?.DeliveryId);
    }

    [Fact]
    public void Given_a_current_provider_signed_in_When_asked_Then_it_is_signed_in()
    {
        // Given / When / Then
        Assert.True(ProviderSignIn.IsSignedIn(JsonNode.Parse(SignedIn)));
        Assert.False(ProviderSignIn.IsSignedIn(JsonNode.Parse(SignedOut)));
        Assert.False(ProviderSignIn.IsSignedIn(JsonNode.Parse(NeedsReauth)));
        Assert.False(ProviderSignIn.IsSignedIn(JsonNode.Parse(Silent)));
        Assert.False(ProviderSignIn.IsSignedIn(JsonNode.Parse("""{"provider":"anthropic","providers":[]}""")));
        Assert.False(ProviderSignIn.IsSignedIn(null));
    }

    [Fact]
    public void Given_an_open_sign_in_failure_When_a_notice_is_made_Then_it_says_the_message_will_not_run_again_by_itself()
    {
        // Given
        var now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");
        var problem = new AgentProblem("coder", new DeliveryFailure("d1", "No Anthropic credentials found.", now.AddHours(-1)), null);

        // When
        var notice = problem.Notice("h1", "Coder", "Orchard", now);

        // Then
        Assert.Equal("That message won't run again by itself. Send it again once signed in.", notice.Hint);
    }

    [Theory]
    [InlineData("Error code: 429 (Anthropic)")]
    [InlineData("boom")]
    public void Given_a_failure_that_is_not_about_signing_in_When_a_notice_is_made_Then_there_is_no_hint(string error)
    {
        // Given
        var now = DateTimeOffset.Parse("2030-03-01T12:00:00Z");
        var problem = new AgentProblem("coder", new DeliveryFailure("d1", error, now.AddHours(-1)), null);

        // When
        var notice = problem.Notice("h1", "Coder", "Orchard", now);

        // Then
        Assert.Null(notice.Hint);
    }

    [Fact]
    public void Given_only_a_sign_in_problem_and_no_failed_message_When_a_notice_is_made_Then_there_is_no_hint()
    {
        // Given
        var problem = new AgentProblem("coder", null, new SignInProblem("anthropic", "Anthropic", Expired: false));

        // When
        var notice = problem.Notice("h1", "Coder", "Orchard", DateTimeOffset.Parse("2030-03-01T12:00:00Z"));

        // Then
        Assert.Null(notice.Hint);
    }
}
