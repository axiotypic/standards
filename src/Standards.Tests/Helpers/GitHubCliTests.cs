using System.Text.Json.Serialization;

namespace Standards.Tests.Helpers;

public sealed class GitHubCliTests
{
    private readonly FakeGitHub _gh = new();

    [Fact]
    public void Get_reads_typed_json()
    {
        _gh.On(@"GET repos/o/r/pulls/(\d+)", call => GhAnswer.Json($$"""{"number":{{call[1]}},"title":"Fix it","draft":false,"labels":[]}"""));

        var pull = new GitHubCli(_gh).Get("repos/o/r/pulls/7", TestJson.Default.PullRequest);

        Assert.Equal(new PullRequest(7, "Fix it"), pull);
        Assert.Equal(["api", "repos/o/r/pulls/7"], _gh.Calls.Single().Arguments);
        Assert.Null(_gh.Calls.Single().Token);
    }

    [Fact]
    public void A_filter_reaches_gh()
    {
        _gh.OnPath("GET", "repos/o/r/compare/a...b?per_page=1", GhAnswer.Json("""{"number":1,"title":"t"}"""), jq: "{number, title}");

        new GitHubCli(_gh).Get("repos/o/r/compare/a...b?per_page=1", TestJson.Default.PullRequest, jq: "{number, title}");

        Assert.Equal("{number, title}", _gh.Calls.Single().Jq);
        Assert.Empty(_gh.Unexpected);
    }

    [Theory]
    [InlineData("Fix it")]
    [InlineData("\"Fix it\"")]
    [InlineData("1\n2")]
    public void A_filter_that_yields_no_json_object_or_array_is_refused(string printed)
    {
        // gh prints a string a filter yields without its quotes, and each of several results apart.
        _gh.OnPath("GET", "repos/o/r/pulls/1", GhAnswer.Text(printed), jq: ".title");

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("repos/o/r/pulls/1", TestJson.Default.PullRequest, jq: ".title"));

        Assert.Contains("the filter .title must yield one JSON object or array", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_documents_from_a_filter_are_refused()
    {
        _gh.OnPath("GET", "repos/o/r/pulls", GhAnswer.Text("{\"number\":1,\"title\":\"a\"}\n{\"number\":2,\"title\":\"b\"}"), jq: ".[]");

        Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("repos/o/r/pulls", TestJson.Default.PullRequest, jq: ".[]"));
    }

    [Fact]
    public void The_fake_answers_a_filtered_call_only_from_a_route_that_declares_the_filter()
    {
        _gh.OnPath("GET", "repos/o/r/pulls/1", GhAnswer.Json("""{"number":1,"title":"t"}"""))
            .OnPath("GET", "repos/o/r/pulls/2", GhAnswer.Json("""{"number":2,"title":"t"}"""), jq: "{number, title}");
        var gh = new GitHubCli(_gh);

        Assert.Throws<GitHubException>(() => gh.Get("repos/o/r/pulls/1", TestJson.Default.PullRequest, jq: "{number}"));
        Assert.Throws<GitHubException>(() => gh.Get("repos/o/r/pulls/2", TestJson.Default.PullRequest));

        Assert.Equal(
            ["gh GET repos/o/r/pulls/1 has the filter {number}, but its route declares none", "gh GET repos/o/r/pulls/2 has the filter none, but its route declares {number, title}"],
            _gh.Unexpected);
    }

    [Fact]
    public void A_status_message_reaches_the_body_as_json()
    {
        _gh.OnPath("GET", "repos/o/r", GhAnswer.Status(422, "Validation \"failed\""));

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("repos/o/r", TestJson.Default.PullRequest));

        Assert.Equal(422, exception.StatusCode);
        Assert.Equal("Validation \"failed\"", System.Text.Json.JsonElement.Parse(exception.Result.StandardOutput).GetProperty("message").GetString());
    }

    [Fact]
    public void A_failure_names_the_call_and_its_status()
    {
        _gh.On("GET repos/o/r/pulls/9", GhAnswer.NotFound);

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("repos/o/r/pulls/9", TestJson.Default.PullRequest));

        Assert.Equal("gh api repos/o/r/pulls/9 failed with exit code 1: gh: Not Found (HTTP 404)", exception.Message);
        Assert.Equal("gh api repos/o/r/pulls/9", exception.Call);
        Assert.Equal(404, exception.StatusCode);
        Assert.True(exception.IsNotFound);
    }

    [Fact]
    public void A_failure_without_a_status_has_none()
    {
        _gh.On("GET rate_limit", GhAnswer.Failure("error connecting to api.github.com"));

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("rate_limit", TestJson.Default.PullRequest));

        Assert.Null(exception.StatusCode);
        Assert.EndsWith("error connecting to api.github.com", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryGet_is_null_for_not_found_and_throws_for_anything_else()
    {
        _gh.On("GET repos/o/r/pulls/9", GhAnswer.NotFound)
            .On("GET repos/o/r/pulls/10", GhAnswer.Status(403, "Forbidden"));
        var gh = new GitHubCli(_gh);

        Assert.Null(gh.TryGet("repos/o/r/pulls/9", TestJson.Default.PullRequest));
        Assert.Equal(403, Assert.Throws<GitHubException>(() => gh.TryGet("repos/o/r/pulls/10", TestJson.Default.PullRequest)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("""{"number":"seven"}""")]
    public void An_answer_that_cannot_be_read_names_the_call(string answer)
    {
        _gh.On("GET repos/o/r/pulls/7", GhAnswer.Json(answer));

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Get("repos/o/r/pulls/7", TestJson.Default.PullRequest));

        Assert.StartsWith("gh api repos/o/r/pulls/7 answered what could not be read: ", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetPages_reads_every_page()
    {
        _gh.On(@"GET repos/o/r/actions/runs/1/jobs\?per_page=100", GhAnswer.Pages(
            """{"total_count":3,"jobs":[{"id":1,"name":"a"},{"id":2,"name":"b"}]}""",
            """{"total_count":3,"jobs":[{"id":3,"name":"c"}]}"""));

        var pages = new GitHubCli(_gh).GetPages("repos/o/r/actions/runs/1/jobs?per_page=100", TestJson.Default.JobList);

        Assert.Equal(["a", "b", "c"], pages.SelectMany(page => page.Jobs).Select(job => job.Name));
        Assert.Equal(["api", "repos/o/r/actions/runs/1/jobs?per_page=100", "--paginate", "--slurp"], _gh.Calls.Single().Arguments);
    }

    [Fact]
    public void GetAll_joins_the_items_of_every_page()
    {
        _gh.On(@"GET repos/o/r/releases\?per_page=100", GhAnswer.Pages(
            """[{"tag_name":"v2","draft":false},{"tag_name":"v1","draft":true}]""",
            """[{"tag_name":"v0","draft":false}]"""));

        var releases = new GitHubCli(_gh).GetAll("repos/o/r/releases?per_page=100", TestJson.Default.Release);

        Assert.Equal(["v2", "v1", "v0"], releases.Select(release => release.TagName));
    }

    [Fact]
    public void GetAll_refuses_pages_that_are_not_arrays()
    {
        _gh.On(@"GET repos/o/r/actions/runs", GhAnswer.Pages("""{"workflow_runs":[]}"""));

        var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).GetAll("repos/o/r/actions/runs", TestJson.Default.Release));

        Assert.Contains("not an array", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Send_writes_the_body_to_gh_and_reads_the_answer()
    {
        _gh.On("POST repos/o/r/git/refs", call => GhAnswer.Json($$"""{"number":1,"title":"{{call.Body().GetProperty("ref").GetString()}}"}"""));

        var answer = new GitHubCli(_gh).Send(HttpMethod.Post, "repos/o/r/git/refs", new NewReference("refs/tags/v1", "abc"), TestJson.Default.NewReference, TestJson.Default.PullRequest);

        Assert.Equal("refs/tags/v1", answer.Title);
        var call = _gh.Calls.Single();
        Assert.Equal(["api", "repos/o/r/git/refs", "--method", "POST", "--input", "-"], call.Arguments);
        Assert.Equal("abc", call.Body().GetProperty("sha").GetString());
    }

    [Fact]
    public void Send_without_an_answer_accepts_no_content()
    {
        _gh.On("POST repos/o/r/dispatches", GhAnswer.Nothing)
            .On("DELETE orgs/o/packages/nuget/p/versions/1", GhAnswer.Nothing);
        var gh = new GitHubCli(_gh);

        gh.Send(HttpMethod.Post, "repos/o/r/dispatches", new NewReference("x", "y"), TestJson.Default.NewReference);
        gh.Send(HttpMethod.Delete, "orgs/o/packages/nuget/p/versions/1");

        Assert.Equal(["POST repos/o/r/dispatches", "DELETE orgs/o/packages/nuget/p/versions/1"], _gh.Calls.Select(call => call.Line));
        Assert.Empty(_gh.Unexpected);
    }

    [Fact]
    public void A_token_reaches_these_calls_alone()
    {
        _gh.On("GET repos/o/r/pulls/1", GhAnswer.Json("""{"number":1,"title":"t"}"""));

        new GitHubCli(_gh, token: "the-other-token").Get("repos/o/r/pulls/1", TestJson.Default.PullRequest);
        new GitHubCli(_gh).Get("repos/o/r/pulls/1", TestJson.Default.PullRequest);

        Assert.Equal(["the-other-token", null], _gh.Calls.Select(call => call.Token));
    }

    [Fact]
    public void An_empty_token_is_refused_rather_than_replaced_by_the_jobs()
    {
        Assert.Throws<ArgumentException>(() => new GitHubCli(_gh, token: ""));
    }

    [Fact]
    public void Run_runs_another_command_and_names_it_when_it_fails()
    {
        _gh.On("release view v1 --repo o/r --json url --jq .url", GhAnswer.Text("https://example.invalid/v1\n"))
            .On("release view v2 .*", GhAnswer.Failure("release not found"));
        var gh = new GitHubCli(_gh);

        Assert.Equal("https://example.invalid/v1\n", gh.Run("release", "view", "v1", "--repo", "o/r", "--json", "url", "--jq", ".url"));
        var exception = Assert.Throws<GitHubException>(() => gh.Run("release", "view", "v2", "--repo", "o/r", "--notes", "secret"));
        // The call is named by the command alone: its arguments may hold what should not be logged.
        Assert.Equal("gh release view", exception.Call);
        Assert.Equal("gh release view failed with exit code 1: release not found", exception.Message);
    }

    [Fact]
    public void A_download_is_written_byte_for_byte()
    {
        byte[] package = [0x50, 0x4B, 0x03, 0x04, 0xFF, 0xFE, 0x00];
        _gh.OnPath("GET", "https://example.invalid/p.nupkg", GhAnswer.Bytes(package));
        var file = Path.Combine(Path.GetTempPath(), $"standards-download.{Guid.NewGuid():N}");
        try
        {
            new GitHubCli(_gh).Download("https://example.invalid/p.nupkg", file);

            Assert.Equal(package, File.ReadAllBytes(file));
            Assert.Equal(["api", "https://example.invalid/p.nupkg"], _gh.Calls.Single().Arguments);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_failed_download_names_the_call()
    {
        _gh.OnPath("GET", "https://example.invalid/p.nupkg", GhAnswer.NotFound);
        var file = Path.Combine(Path.GetTempPath(), $"standards-download.{Guid.NewGuid():N}");
        try
        {
            var exception = Assert.Throws<GitHubException>(() => new GitHubCli(_gh).Download("https://example.invalid/p.nupkg", file));

            Assert.True(exception.IsNotFound);
            Assert.StartsWith("gh api https://example.invalid/p.nupkg failed", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }
}

internal sealed record PullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title);

internal sealed record Job(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name);

internal sealed record JobList([property: JsonPropertyName("jobs")] List<Job> Jobs);

internal sealed record Release(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("draft")] bool Draft);

internal sealed record NewReference(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("sha")] string Sha);

[JsonSerializable(typeof(PullRequest))]
[JsonSerializable(typeof(JobList))]
[JsonSerializable(typeof(Release))]
[JsonSerializable(typeof(NewReference))]
internal sealed partial class TestJson : JsonSerializerContext;
