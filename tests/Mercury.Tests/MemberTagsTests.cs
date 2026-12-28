using System.Text.Json.Nodes;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class MemberTagsTests
{
    private static string Tags(string text) => string.Join(",", MemberTags.Normalize(text));

    [Theory]
    [InlineData("macOS", "macos")]
    [InlineData("osx", "macos")]
    [InlineData("Darwin", "macos")]
    [InlineData("Mac OS X", "macos")]
    [InlineData("Windows", "windows")]
    [InlineData("win", "windows")]
    [InlineData("windows11", "windows")]
    [InlineData("Windows 11", "windows")]
    [InlineData("Ubuntu 22.04", "linux")]
    [InlineData("linux-x64", "linux,x64")]
    [InlineData("linux-arm64 (Docker)", "linux,arm64,docker")]
    [InlineData("linux (Docker, arm64)", "linux,arm64,docker")]
    [InlineData("gpu-cuda", "gpu,cuda")]
    [InlineData("amd64", "x64")]
    [InlineData("x86_64", "x64")]
    [InlineData("x86-64", "x64")]
    [InlineData("aarch64", "arm64")]
    [InlineData("i386", "x86")]
    [InlineData("i686", "x86")]
    [InlineData("armv7l", "arm")]
    [InlineData("Apple Silicon", "arm64")]
    [InlineData("nvidia", "gpu,cuda")]
    [InlineData("cuda", "gpu,cuda")]
    [InlineData("Metal", "gpu,metal")]
    [InlineData("rocm", "gpu,rocm")]
    [InlineData("npu", "npu")]
    [InlineData("WSL2", "wsl")]
    [InlineData("Virtual Machine", "vm")]
    [InlineData("android", "android")]
    [InlineData("iPhone", "ios")]
    public void Given_free_text_When_normalized_Then_it_becomes_the_canonical_tags(string text, string expected)
    {
        Assert.Equal(expected, Tags(text));
    }

    [Theory]
    [InlineData("my rig", "my-rig")]
    [InlineData("Build Farm!", "build-farm")]
    [InlineData("web", "web")]
    [InlineData("linux gpu-farm", "linux,gpu,farm")]
    public void Given_words_outside_the_vocabulary_When_normalized_Then_they_become_slugged_custom_tags(string text, string expected)
    {
        Assert.Equal(expected, Tags(text));
    }

    [Theory]
    [InlineData("linux and docker", "linux,docker")]
    [InlineData("Linux with Docker on 64 bit", "linux,docker,64")]
    [InlineData("linux my rig", "linux,my,rig")]
    public void Given_filler_words_and_several_unknown_words_When_normalized_Then_filler_is_dropped_and_each_unknown_word_is_its_own_tag_beside_known_ones(string text, string expected)
    {
        Assert.Equal(expected, Tags(text));
    }

    [Fact]
    public void Given_a_very_long_custom_word_When_normalized_Then_the_tag_is_cut_to_32_characters()
    {
        Assert.Equal(32, Assert.Single(MemberTags.Normalize(new string('a', 80))).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(",, ,")]
    [InlineData("---")]
    public void Given_nothing_usable_When_normalized_Then_there_are_no_tags(string text)
    {
        Assert.Empty(MemberTags.Normalize(text));
    }

    [Fact]
    public void Given_the_same_thing_said_twice_When_normalized_Then_each_tag_appears_once()
    {
        Assert.Equal("macos", Tags("macOS, mac, darwin"));
        Assert.Equal("gpu,cuda", Tags("cuda, nvidia, gpu"));
    }

    [Fact]
    public void Given_tags_in_any_order_When_normalized_Then_they_run_os_architecture_hardware_environment_custom()
    {
        Assert.Equal("windows,macos,x64,arm64,gpu,cuda,docker,vm", Tags("vm, docker, cuda, arm64, x64, macos, windows"));
        Assert.Equal("linux,arm64,docker,rig", Tags("rig, docker, arm64, linux"));
        Assert.Equal("zeta,alpha", Tags("zeta, alpha"));
    }

    [Fact]
    public void Given_a_list_of_items_When_normalized_Then_each_item_is_read_and_the_result_is_merged_in_display_order()
    {
        Assert.Equal(["linux", "x64", "docker"], MemberTags.NormalizeAll(["docker", "Linux-x64"]));
    }

    [Theory]
    [InlineData("macos")]
    [InlineData("linux")]
    [InlineData("arm64")]
    [InlineData("gpu")]
    [InlineData("docker")]
    [InlineData("my-rig")]
    public void Given_a_canonical_tag_When_normalized_again_Then_it_is_unchanged(string tag)
    {
        Assert.Equal([tag], MemberTags.Normalize(tag));
    }

    [Theory]
    [InlineData("windows", TagCategory.Os)]
    [InlineData("android", TagCategory.Os)]
    [InlineData("ios", TagCategory.Os)]
    [InlineData("x86", TagCategory.Architecture)]
    [InlineData("arm", TagCategory.Architecture)]
    [InlineData("npu", TagCategory.Hardware)]
    [InlineData("rocm", TagCategory.Hardware)]
    [InlineData("wsl", TagCategory.Environment)]
    [InlineData("farm", TagCategory.Custom)]
    public void Given_a_tag_When_its_category_is_asked_Then_the_vocabulary_answers_and_unknown_tags_are_custom(string tag, TagCategory expected)
    {
        Assert.Equal(expected, MemberTags.CategoryOf(tag));
    }

    [Fact]
    public void Given_the_vocabulary_When_listed_Then_it_holds_the_documented_tags_by_category()
    {
        Assert.Equal(["windows", "macos", "linux", "android", "ios"], MemberTags.Vocabulary.Where(t => t.Category == TagCategory.Os).Select(t => t.Tag));
        Assert.Equal(["x64", "x86", "arm64", "arm"], MemberTags.Vocabulary.Where(t => t.Category == TagCategory.Architecture).Select(t => t.Tag));
        Assert.Equal(["gpu", "cuda", "metal", "rocm", "npu"], MemberTags.Vocabulary.Where(t => t.Category == TagCategory.Hardware).Select(t => t.Tag));
        Assert.Equal(["docker", "wsl", "vm"], MemberTags.Vocabulary.Where(t => t.Category == TagCategory.Environment).Select(t => t.Tag));
    }

    // ---- completions ----

    [Fact]
    public void Given_typed_letters_When_completions_are_asked_Then_vocabulary_tags_and_aliases_that_start_with_them_match()
    {
        Assert.Equal(["docker"], MemberTags.Complete("do", []).Select(t => t.Tag));
        Assert.Equal(["cuda"], MemberTags.Complete("CUD", []).Select(t => t.Tag));
        Assert.Equal(["macos"], MemberTags.Complete("dar", []).Select(t => t.Tag));
        Assert.Equal(["x64"], MemberTags.Complete("amd", []).Select(t => t.Tag));
        Assert.Equal(["cuda"], MemberTags.Complete("nvi", []).Select(t => t.Tag));
    }

    [Fact]
    public void Given_chosen_tags_When_completions_are_asked_Then_they_are_left_out_and_nothing_typed_lists_the_rest_by_category()
    {
        var all = MemberTags.Complete("", ["linux", "gpu"]).Select(t => t.Tag).ToList();
        Assert.DoesNotContain("linux", all);
        Assert.DoesNotContain("gpu", all);
        Assert.Equal("windows", all[0]);
        Assert.Equal("docker", all.Single(t => t == "docker"));
        Assert.True(all.IndexOf("x64") > all.IndexOf("ios") && all.IndexOf("cuda") > all.IndexOf("arm") && all.IndexOf("docker") > all.IndexOf("npu"));
        Assert.Empty(MemberTags.Complete("zzz", []));
    }

    // ---- suggestions from what a machine reports ----

    [Theory]
    [InlineData("Darwin", "arm64", "macOS-14.5-arm64-arm-64bit", "macos,arm64,gpu,metal")]
    [InlineData("Darwin", "x86_64", null, "macos,x64,gpu,metal")]
    [InlineData("Windows", "AMD64", "Windows-11-10.0.22631-SP0", "windows,x64")]
    [InlineData("Linux", "x86_64", "Linux-6.1.0-x86_64-with-glibc2.36", "linux,x64")]
    [InlineData("Linux", "aarch64", "Linux-5.15.0-microsoft-standard-WSL2-aarch64-with-glibc2.35", "linux,arm64,wsl")]
    [InlineData("Linux", "x86_64", "Linux-4.4.0-19041-Microsoft-x86_64-with-glibc2.31", "linux,x64,wsl")]
    [InlineData("Linux", "x86_64", "Linux-6.6.0-wsl-x86_64", "linux,x64,wsl")]
    [InlineData("Windows", "AMD64", "Windows-10-Microsoft-Store", "windows,x64")]
    [InlineData("FreeBSD", "amd64", null, "x64")]
    [InlineData(null, null, null, "")]
    public void Given_a_machines_reported_system_When_tags_are_suggested_Then_os_and_architecture_come_from_it_and_nothing_is_invented(string? os, string? arch, string? platform, string expected)
    {
        Assert.Equal(expected, string.Join(",", MemberTags.Suggest(new HostSystem(os, arch, platform))));
    }

    [Fact]
    public void Given_the_stats_route_answer_When_read_Then_os_arch_and_platform_come_from_its_fields()
    {
        var host = HostSystem.FromStats(JsonNode.Parse("""{"os":"Linux","os_release":"6.1","platform":"Linux-6.1-x86_64","arch":"x86_64","hostname":"h","cpu_count":8}"""));

        Assert.Equal(new HostSystem("Linux", "x86_64", "Linux-6.1-x86_64", "h"), host);
        Assert.Equal("linux,x64", string.Join(",", MemberTags.Suggest(host)));
        Assert.Equal(new HostSystem(null, null, null), HostSystem.FromStats(JsonNode.Parse("[1]")));
        Assert.Equal(new HostSystem(null, null, null), HostSystem.FromStats(null));
    }

    [Theory]
    [InlineData(System.Runtime.InteropServices.Architecture.X64, "x64")]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm64, "arm64")]
    [InlineData(System.Runtime.InteropServices.Architecture.X86, "x86")]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm, "arm")]
    [InlineData(System.Runtime.InteropServices.Architecture.Wasm, null)]
    public void Given_a_runtime_architecture_When_named_Then_it_is_the_matching_architecture_tag(System.Runtime.InteropServices.Architecture architecture, string? expected)
    {
        Assert.Equal(expected, HostSystem.ArchitectureName(architecture));
    }

    [Fact]
    public void Given_this_machine_When_its_system_is_read_Then_it_has_an_os_and_an_architecture_tag()
    {
        var tags = MemberTags.Suggest(HostSystem.Local());

        Assert.Contains(tags, t => MemberTags.CategoryOf(t) == TagCategory.Os);
        Assert.Contains(tags, t => MemberTags.CategoryOf(t) == TagCategory.Architecture);
    }
}

public class HostInfoClientTests
{
    [Fact]
    public async Task Given_a_machine_that_reports_its_system_When_read_Then_the_stats_route_is_the_only_call_and_the_system_comes_back()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/system/stats", """{"os":"Windows","arch":"AMD64","platform":"Windows-10-10.0.19045-SP0"}""");

        // When
        var host = await new HostInfoClient(rest).ReadAsync();

        // Then
        Assert.Equal(new HostSystem("Windows", "AMD64", "Windows-10-10.0.19045-SP0"), host);
        Assert.Equal(["GET /api/system/stats"], rest.Routes);
    }

    [Fact]
    public async Task Given_a_cancelled_read_When_it_is_interrupted_Then_the_cancellation_is_not_swallowed()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/system/stats", new TaskCanceledException());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // When / Then
        await Assert.ThrowsAsync<TaskCanceledException>(() => new HostInfoClient(rest).ReadAsync(cts.Token));
    }

    [Fact]
    public async Task Given_a_timeout_or_a_refused_credential_When_read_Then_nothing_is_suggested()
    {
        Assert.Null(await new HostInfoClient(new ScriptedRest().On("GET", "/api/system/stats", new TaskCanceledException())).ReadAsync());
        Assert.Null(await new HostInfoClient(new ScriptedRest().On("GET", "/api/system/stats", new Mercury.Core.Gateway.GatewayAuthException("refused"))).ReadAsync());
    }

    [Fact]
    public async Task Given_a_machine_whose_gateway_has_no_stats_route_When_read_Then_nothing_is_suggested_and_nothing_throws()
    {
        // Given: an unscripted route answers 404 like an older gateway
        var rest = new ScriptedRest();

        // When
        var host = await new HostInfoClient(rest).ReadAsync();

        // Then
        Assert.Null(host);
    }
}

public class TagEditorStateTests
{
    private static string Tags(TagEditorState s) => string.Join(",", s.Tags);

    [Fact]
    public void Given_text_typed_When_a_tag_is_picked_from_the_menu_Then_it_is_added_and_the_typed_text_is_cleared()
    {
        // Given
        var editor = new TagEditorState(["macos"]);
        editor.Typed("lin");

        // When
        var changed = editor.Pick("linux");

        // Then
        Assert.True(changed);
        Assert.Equal("macos,linux", Tags(editor));
        Assert.Equal("", editor.Text);
    }

    [Fact]
    public void Given_text_typed_When_a_tag_already_chosen_is_picked_Then_nothing_changes_but_the_typed_text_is_cleared()
    {
        // Given
        var editor = new TagEditorState(["linux"]);
        editor.Typed("lin");

        // When
        var changed = editor.Pick("linux");

        // Then
        Assert.False(changed);
        Assert.Equal("linux", Tags(editor));
        Assert.Equal("", editor.Text);
    }

    [Fact]
    public void Given_typed_text_When_enter_is_pressed_Then_it_becomes_tags_and_the_box_empties()
    {
        // Given
        var editor = new TagEditorState([]);

        // When
        editor.Typed("Linux-ARM64 (Docker)");
        var changed = editor.Commit();

        // Then
        Assert.True(changed);
        Assert.Equal("linux,arm64,docker", Tags(editor));
        Assert.Equal("", editor.Text);
    }

    [Fact]
    public void Given_a_comma_typed_When_the_text_changes_Then_what_came_before_it_is_added_and_the_rest_stays_in_the_box()
    {
        // Given
        var editor = new TagEditorState([]);

        // When
        var changed = editor.Typed("my rig, gp");

        // Then
        Assert.True(changed);
        Assert.Equal("my-rig", Tags(editor));
        Assert.Equal("gp", editor.Text);
    }

    [Fact]
    public void Given_a_trailing_comma_When_typed_Then_the_last_word_is_added_and_the_box_is_empty()
    {
        var editor = new TagEditorState([]);

        editor.Typed("docker,");

        Assert.Equal("docker", Tags(editor));
        Assert.Equal("", editor.Text);
    }

    [Fact]
    public void Given_several_commas_When_typed_Then_everything_before_the_last_comma_is_added()
    {
        var editor = new TagEditorState([]);

        editor.Typed("docker, linux, gp");

        Assert.Equal("linux,docker", Tags(editor));
        Assert.Equal("gp", editor.Text);
    }

    [Fact]
    public void Given_a_tag_written_in_another_case_When_removed_Then_it_still_goes()
    {
        var editor = new TagEditorState(["x64"]);

        Assert.True(editor.Remove(" X64 "));
        Assert.Empty(editor.Tags);
    }

    [Fact]
    public void Given_an_empty_box_When_enter_is_pressed_Then_nothing_changes()
    {
        var editor = new TagEditorState(["linux"]);

        Assert.False(editor.Commit());
        Assert.False(editor.Typed("  ") || editor.Commit());
        Assert.Equal("linux", Tags(editor));
    }

    [Fact]
    public void Given_a_tag_already_there_When_it_is_added_again_Then_nothing_changes()
    {
        var editor = new TagEditorState(["linux"]);

        Assert.False(editor.Add("Linux"));
        Assert.Equal("linux", Tags(editor));
    }

    [Fact]
    public void Given_a_tag_that_implies_another_When_it_is_added_Then_both_are_there_and_the_list_stays_in_display_order()
    {
        var editor = new TagEditorState(["docker", "linux"]);

        editor.Add("cuda");

        Assert.Equal("linux,gpu,cuda,docker", Tags(editor));
    }

    [Fact]
    public void Given_tags_When_one_is_removed_Then_only_it_goes_and_an_unknown_tag_removes_nothing()
    {
        var editor = new TagEditorState(["linux", "x64", "docker"]);

        Assert.True(editor.Remove("x64"));
        Assert.False(editor.Remove("x64"));
        Assert.Equal("linux,docker", Tags(editor));
    }

    [Fact]
    public void Given_an_empty_box_When_backspace_is_pressed_Then_the_last_tag_goes_but_not_while_text_is_typed()
    {
        var editor = new TagEditorState(["linux", "docker"]);
        editor.Typed("x");

        Assert.False(editor.Backspace());
        editor.Typed("");
        Assert.True(editor.Backspace());
        Assert.Equal("linux", Tags(editor));
    }

    [Fact]
    public void Given_offered_suggestions_When_some_are_already_chosen_Then_only_the_rest_are_shown()
    {
        var editor = new TagEditorState(["macos"]);

        Assert.Equal(["arm64", "metal"], editor.Remaining(["macos", "arm64", "metal"]));
        editor.Add("arm64");
        Assert.Equal(["metal"], editor.Remaining(["macos", "arm64", "metal"]));
    }

    [Fact]
    public void Given_text_typed_When_the_menu_is_asked_Then_it_lists_completions_not_already_chosen()
    {
        var editor = new TagEditorState(["docker"]);

        editor.Typed("d");

        Assert.DoesNotContain("docker", editor.Completions.Select(t => t.Tag));
        Assert.Contains("macos", editor.Completions.Select(t => t.Tag));
    }
}
