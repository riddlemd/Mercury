using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class MachineFactsTests
{
    private const string Wsl = """
        {"machine":{"os_family":"linux","os_release":"5.15","native_arch":"amd64","cpu_model":"x","ram_gb":32,"gpu_class":"nvidia","wsl":true,"container":false},
         "machine_kind":"PC","has_nvidia_gpu":true,"nvidia_platform":"discrete","locale":"en-US"}
        """;

    [Fact]
    public void Given_a_machine_facts_answer_When_parsed_Then_the_hardware_and_environment_come_from_it()
    {
        // Given / When
        var facts = MachineFacts.Parse(JsonNode.Parse(Wsl));
        // Then
        Assert.Equal(new MachineFacts("linux", "amd64", "nvidia", Wsl: true, Container: false, HasNvidiaGpu: true, "PC"), facts);
    }

    [Fact]
    public void Given_an_answer_with_unmeasured_keys_left_out_When_parsed_Then_they_are_null_or_false()
    {
        // Given / When
        var facts = MachineFacts.Parse(JsonNode.Parse("""{"machine":{"os_family":"darwin"},"machine_kind":"Mac","has_nvidia_gpu":false}"""));
        // Then
        Assert.Equal(new MachineFacts("darwin", null, null, false, false, false, "Mac"), facts);
        Assert.Null(MachineFacts.Parse(JsonNode.Parse("""{"machine_kind":"PC"}""")));
        Assert.Null(MachineFacts.Parse(null));
    }

    [Fact]
    public async Task Given_a_Hermes_without_machine_facts_When_asked_Then_nothing_comes_back_and_it_is_marked_unsupported()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["machine.facts"] = new GatewayRpcException("machine.facts", -32601, "unknown_method");
        // When
        var (facts, unsupported) = await MachineFacts.AskAsync(rpc);
        // Then
        Assert.Null(facts);
        Assert.True(unsupported);
        Assert.Null(await MachineFacts.ReadAsync(rpc));
    }

    [Fact]
    public async Task Given_a_dropped_connection_When_asked_Then_nothing_comes_back_and_it_may_be_asked_again()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["machine.facts"] = new GatewayDisconnectedException("gone");
        // When
        var (facts, unsupported) = await MachineFacts.AskAsync(rpc);
        // Then
        Assert.Null(facts);
        Assert.False(unsupported);
    }

    // ---- member tag suggestions ----

    [Theory]
    [InlineData("linux", "amd64", "nvidia", true, false, true, "linux,x64,gpu,cuda,wsl")]
    [InlineData("darwin", "arm64", "apple_silicon", false, false, false, "macos,arm64,gpu,metal")]
    [InlineData("linux", "arm64", "amd", false, true, false, "linux,arm64,gpu,docker")]
    [InlineData("win32", "amd64", "intel", false, false, false, "windows,x64")]
    [InlineData("win32", "amd64", "none", false, false, false, "windows,x64")]
    public void Given_what_a_machine_measured_When_tags_are_suggested_Then_gpu_and_environment_tags_are_offered(
        string os, string arch, string gpu, bool wsl, bool container, bool nvidia, string expected)
    {
        // Given
        var facts = new MachineFacts(os, arch, gpu, wsl, container, nvidia);
        // When
        var tags = MemberTags.Suggest(null, facts);
        // Then
        Assert.Equal(expected, string.Join(",", tags));
    }

    [Fact]
    public void Given_an_x64_Python_on_an_ARM_machine_When_tags_are_suggested_Then_the_measured_native_architecture_wins()
    {
        // Given: the stats route reports the process's architecture, machine.facts the machine's
        var stats = new HostSystem("Windows", "AMD64", "Windows-11-10.0.26100-SP0");
        var facts = new MachineFacts("win32", "arm64", null, false, false, false);
        // When
        var tags = MemberTags.Suggest(stats, facts);
        // Then
        Assert.Equal("windows,arm64", string.Join(",", tags));
    }

    [Fact]
    public void Given_no_machine_facts_When_tags_are_suggested_Then_they_are_the_stats_routes_alone()
    {
        // Given
        var stats = new HostSystem("Linux", "x86_64", "Linux-5.15.0-microsoft-standard-WSL2-x86_64");
        // When / Then
        Assert.Equal(MemberTags.Suggest(stats), MemberTags.Suggest(stats, null));
    }

    // ---- gateway health ----

    private static GatewayFacts NoService(MachineFacts? machine) =>
        new() { Platforms = [new("api_server", "connected")], Supervision = GatewaySupervision.None, Machine = machine };

    private static MachineFacts Container => new("linux", "amd64", null, Wsl: false, Container: true, HasNvidiaGpu: false);

    private static MachineFacts UnderWsl => new("linux", "amd64", null, Wsl: true, Container: false, HasNvidiaGpu: false);

    [Fact]
    public void Given_a_container_without_a_service_When_judged_Then_the_no_service_warning_names_the_container()
    {
        // Given / When
        var issue = Assert.Single(GatewayHealthRules.Evaluate(NoService(Container)));
        // Then
        Assert.Equal((GatewayIssueKind.NoService, IssueSeverity.Amber, "container"), (issue.Kind, issue.Severity, issue.State));
    }

    [Fact]
    public void Given_a_container_without_a_service_When_worded_Then_it_says_there_is_no_supervisor_and_offers_no_install()
    {
        // Given
        var facts = NoService(Container);
        // When
        var notice = GatewayHealthWording.Notice("Box", GatewayHealthRules.Evaluate(facts), hasService: false)!;
        // Then
        Assert.Equal("Box runs in a container with no service supervisor", notice.Title);
        Assert.Contains("restart policy", notice.Items[0].Text);
        Assert.Empty(notice.Commands);
        Assert.True(notice.CanSnooze);
    }

    [Fact]
    public void Given_a_WSL_machine_without_a_service_When_worded_Then_it_says_WSL_starts_no_services_and_still_offers_the_install()
    {
        // Given
        var facts = NoService(UnderWsl);
        // When
        var notice = GatewayHealthWording.Notice("Laptop", GatewayHealthRules.Evaluate(facts), hasService: false)!;
        // Then
        Assert.Equal("Laptop runs under WSL with no service supervisor", notice.Title);
        Assert.Contains("systemd", notice.Items[0].Text);
        Assert.Equal(["hermes gateway install"], notice.Commands);
    }

    [Fact]
    public void Given_a_plain_machine_or_unknown_facts_without_a_service_When_worded_Then_the_usual_warning_stays()
    {
        // Given
        var plain = NoService(new MachineFacts("linux", "amd64", null, false, false, false));
        var unknown = NoService(null);
        // When
        var a = GatewayHealthWording.Notice("Tower", GatewayHealthRules.Evaluate(plain), false)!;
        var b = GatewayHealthWording.Notice("Tower", GatewayHealthRules.Evaluate(unknown), false)!;
        // Then
        Assert.Equal("Tower won't come back by itself after a restart", a.Title);
        Assert.Equal(a.Title, b.Title);
        Assert.Equal(["hermes gateway install"], a.Commands);
    }

    [Fact]
    public void Given_a_supervised_container_When_judged_Then_nothing_is_wrong()
    {
        // Given: s6 under the container's init is a supervisor Hermes reports as an installed service
        var facts = NoService(Container) with { Supervision = GatewaySupervision.Installed, ServiceKind = "s6" };
        // When / Then
        Assert.Empty(GatewayHealthRules.Evaluate(facts));
    }

    private static ScriptedRest StatusOnly() => new ScriptedRest().On("GET", "/api/status", """{"gateway_running":true}""");

    [Fact]
    public async Task Given_a_reader_with_a_connection_When_read_twice_Then_machine_facts_is_asked_once()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["machine.facts"] = _ => JsonNode.Parse("""{"machine":{"os_family":"linux","container":true},"machine_kind":"computer","has_nvidia_gpu":false}""");
        var reader = new GatewayFactsReader(StatusOnly(), () => null, rpc: () => rpc);
        // When
        var first = await reader.ReadAsync();
        var second = await reader.ReadAsync();
        // Then
        Assert.True(first.Machine?.Container);
        Assert.Equal(first.Machine, second.Machine);
        Assert.Single(rpc.Calls, c => c.Method == "machine.facts");
    }

    [Fact]
    public async Task Given_a_Hermes_without_machine_facts_When_read_again_Then_it_is_not_asked_again_and_the_rest_still_reads()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["machine.facts"] = new GatewayRpcException("machine.facts", -32601, "unknown_method");
        var reader = new GatewayFactsReader(StatusOnly(), () => null, rpc: () => rpc);
        // When
        var first = await reader.ReadAsync();
        await reader.ReadAsync();
        // Then
        Assert.Null(first.Machine);
        Assert.True(first.Running);
        Assert.Single(rpc.Calls, c => c.Method == "machine.facts");
    }

    [Fact]
    public async Task Given_a_failed_ask_When_read_again_Then_it_is_asked_again()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["machine.facts"] = new TimeoutException("slow");
        var reader = new GatewayFactsReader(StatusOnly(), () => null, rpc: () => rpc);
        // When
        await reader.ReadAsync();
        rpc.Failures.Remove("machine.facts");
        rpc.Answers["machine.facts"] = _ => JsonNode.Parse("""{"machine":{"wsl":true},"machine_kind":"PC","has_nvidia_gpu":false}""");
        var second = await reader.ReadAsync();
        // Then
        Assert.True(second.Machine?.Wsl);
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "machine.facts"));
    }
}
