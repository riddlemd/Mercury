using System.Text.Json.Nodes;
using Mercury.Core.Agents;

namespace Mercury.Tests;

public class FolderChoicesTests
{
    private const string Workspaces = """
        {"projects":[
            {"id":"p1","slug":"site","name":"Site","primary_path":"/home/u/site","archived":false,"folders":[],"agents":["other"]},
            {"id":"p2","slug":"mercury","name":"Mercury","primary_path":null,"archived":false,
             "folders":[{"path":"/home/u/extra","label":"","is_primary":false,"added_at":1},{"path":"/home/u/mercury","label":"","is_primary":true,"added_at":2}],"agents":["coder"]},
            {"id":"p3","slug":"old","name":"Old","primary_path":"/home/u/old","archived":true,"folders":[],"agents":[]},
            {"id":"p4","slug":"empty","name":"Empty","primary_path":null,"archived":false,"folders":[],"agents":[]}],
         "repos":[
            {"root":"/home/u/mercury/","label":"mercury","sessions":3,"last_active":20.0},
            {"root":"/home/u/tools","label":"","sessions":1,"last_active":10.0},
            {"root":"/home/u/notes","label":"notes","sessions":0,"last_active":0.0}],
         "default_cwd":"/home/u","home":"/home/u","scan_enabled":true}
        """;

    [Fact]
    public void Given_the_workspaces_answer_When_parsed_Then_the_agents_projects_come_first_then_the_rest_then_repositories_without_repeats()
    {
        // Given / When
        var choices = FolderChoices.Parse(JsonNode.Parse(Workspaces), "coder");
        // Then
        Assert.Equal(
            [
                new FolderChoice("/home/u/mercury", "Mercury", true),
                new FolderChoice("/home/u/site", "Site", true),
                new FolderChoice("/home/u/tools", "tools", false),
                new FolderChoice("/home/u/notes", "notes", false),
            ], choices);
    }

    [Fact]
    public void Given_no_answer_or_an_empty_one_When_parsed_Then_nothing_is_offered()
    {
        Assert.Empty(FolderChoices.Parse(null));
        Assert.Empty(FolderChoices.Parse(JsonNode.Parse("""{"projects":[],"repos":[]}""")));
        Assert.Empty(FolderChoices.Parse(JsonNode.Parse("[]")));
    }

    [Fact]
    public async Task Given_a_Hermes_with_the_workspaces_route_When_the_agents_choices_are_read_Then_the_route_names_the_agent()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/chat/workspaces", Workspaces);
        var client = new AgentsClient(rest, new FakeRpc(), local: false);
        // When
        var offer = await client.FolderChoicesAsync("coder");
        // Then
        Assert.NotNull(offer);
        Assert.Equal(4, offer.Choices.Count);
        Assert.True(offer.CanScan);
        Assert.Equal("/api/chat/workspaces?profile=coder", Assert.Single(rest.Calls).Path);
    }

    [Fact]
    public async Task Given_a_look_for_repositories_When_the_agents_choices_are_read_Then_the_machine_is_asked_to_scan_first()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/chat/workspaces", """{"projects":[],"repos":[{"root":"C:\\src\\app","label":"app"}],"scan_enabled":true}""");
        var client = new AgentsClient(rest, new FakeRpc(), local: false);
        // When
        var offer = await client.FolderChoicesAsync("coder", scan: true);
        // Then
        Assert.Equal([new FolderChoice("C:\\src\\app", "app", false)], offer!.Choices);
        Assert.Equal("/api/chat/workspaces?profile=coder&scan=1", Assert.Single(rest.Calls).Path);
    }

    [Fact]
    public void Given_a_machine_whose_repo_scan_is_off_When_its_answer_is_read_Then_no_look_is_offered()
    {
        // Given / When
        var offer = FolderChoices.Offer(JsonNode.Parse("""{"projects":[],"repos":[],"scan_enabled":false}"""));
        // Then
        Assert.False(offer.CanScan);
        Assert.Empty(offer.Choices);
    }

    [Fact]
    public async Task Given_a_Hermes_without_the_workspaces_route_When_the_agents_choices_are_read_Then_there_is_no_picker()
    {
        // Given: an unscripted route answers 404 Not Found like an older gateway
        var client = new AgentsClient(new ScriptedRest(), new FakeRpc(), local: false);
        // When
        var offer = await client.FolderChoicesAsync("coder");
        // Then
        Assert.Null(offer);
    }
}
