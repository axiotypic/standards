using System.CommandLine;

namespace Standards.Tests.Helpers;

public sealed class GitHubActionsTests : IDisposable
{
    private readonly FakeJob _job = new();

    public void Dispose() => _job.Dispose();

    private string Log => _job.Log.ToString();

    // --- Outputs and the environment ---------------------------------------------------------------

    [Fact]
    public void Outputs_are_written_as_name_value_lines()
    {
        _job.Actions.SetOutputs(("sha", "abc"), ("release-url", "https://example.invalid/r?a=b"));
        _job.Actions.SetOutput("empty", "");

        Assert.Equal("sha=abc\nrelease-url=https://example.invalid/r?a=b\nempty=\n", File.ReadAllText(_job.OutputFile));
    }

    [Fact]
    public void A_value_with_line_breaks_is_delimited_and_read_back_whole()
    {
        _job.Actions.SetOutputs(("repositories", "one\ntwo\n"), ("notes", "a=b\nc<<EOF\nEOF"), ("after", "x"));

        Assert.Equal("one\ntwo\n", _job.Outputs["repositories"]);
        Assert.Equal("a=b\nc<<EOF\nEOF", _job.Outputs["notes"]);
        Assert.Equal("x", _job.Outputs["after"]);
        Assert.StartsWith("repositories<<ghadelimiter_", File.ReadAllText(_job.OutputFile), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("a=b")]
    [InlineData("1st")]
    [InlineData("name\nother")]
    public void An_output_name_is_checked_and_nothing_is_written(string name)
    {
        Assert.Throws<ArgumentException>(() => _job.Actions.SetOutputs(("good", "value"), (name, "value")));

        Assert.False(File.Exists(_job.OutputFile));
    }

    [Fact]
    public void A_value_with_a_nul_is_refused()
    {
        Assert.Throws<ArgumentException>(() => _job.Actions.SetOutput("name", "a\0b"));
        Assert.Throws<ArgumentException>(() => _job.Actions.SetEnvironment("NAME", "a\0b"));
    }

    [Fact]
    public void Environment_variables_are_written_for_later_steps()
    {
        _job.Actions.SetEnvironment("APP_CI_TOKEN", "secret");
        _job.Actions.SetEnvironment("CERTIFICATE", "-----BEGIN-----\nabc\n-----END-----");

        Assert.Equal("secret", _job.ExportedVariables["APP_CI_TOKEN"]);
        Assert.Equal("-----BEGIN-----\nabc\n-----END-----", _job.ExportedVariables["CERTIFICATE"]);
        Assert.False(File.Exists(_job.OutputFile));
    }

    [Theory]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("github_output")]
    [InlineData("RUNNER_TEMP")]
    [InlineData("ACTIONS_RUNTIME_TOKEN")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("WITH-HYPHEN")]
    [InlineData("A=B")]
    [InlineData("")]
    public void An_environment_name_is_checked(string name)
    {
        Assert.Throws<ArgumentException>(() => _job.Actions.SetEnvironment(name, "value"));

        Assert.False(File.Exists(_job.EnvironmentFile));
    }

    [Fact]
    public void Outside_a_job_outputs_and_the_summary_go_to_the_log_and_a_variable_by_name_alone()
    {
        _job.LeaveJob();

        _job.Actions.SetOutput("sha", "abc");
        _job.Actions.SetEnvironment("PASSWORD", "hunter2");
        _job.Actions.AppendSummary("### Done");

        Assert.Contains("sha=abc\n", Log, StringComparison.Ordinal);
        Assert.Contains("PASSWORD would be set", Log, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", Log, StringComparison.Ordinal);
        Assert.Contains("### Done\n", Log, StringComparison.Ordinal);
    }

    // --- The summary --------------------------------------------------------------------------------

    [Fact]
    public void The_summary_is_appended_a_line_at_a_time()
    {
        _job.Actions.AppendSummary("### Library");
        _job.Actions.AppendSummary("Published [v1](https://example.invalid).\n");

        Assert.Equal("### Library\nPublished [v1](https://example.invalid).\n", _job.Summary);
    }

    // --- Workflow commands ------------------------------------------------------------------------

    [Fact]
    public void A_secret_is_masked_a_line_at_a_time()
    {
        _job.Actions.Mask("first\r\n  second  \n\n");
        _job.Actions.Mask("");

        Assert.Equal("::add-mask::first\n::add-mask::second\n", Log.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Annotations_escape_their_message_and_properties()
    {
        _job.Actions.Error("100% done\nnext line");
        _job.Actions.Warning("look", title: "A: b, c", file: "src/a.cs", line: 12);
        _job.Actions.Notice("Changes are detected from abc, not def", title: "Widened change base");

        Assert.Equal(
            "::error::100%25 done%0Anext line\n"
            + "::warning title=A%3A b%2C c,file=src/a.cs,line=12::look\n"
            + "::notice title=Widened change base::Changes are detected from abc, not def\n",
            Log.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_group_ends_once_when_disposed()
    {
        using (var group = _job.Actions.Group("Restore: packages"))
        {
            _job.Log.WriteLine("inside");
            group.Dispose();
        }

        Assert.Equal("::group::Restore: packages\ninside\n::endgroup::\n", Log.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Commands_stop_until_disposed_with_a_token_the_text_cannot_know()
    {
        using (_job.Actions.StopCommands())
        {
            _job.Log.WriteLine("::add-mask::from another log");
        }

        var lines = Log.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Matches("^::stop-commands::[0-9a-f]{32}$", lines[0]);
        Assert.Equal("::add-mask::from another log", lines[1]);
        Assert.Equal($"::{lines[0]["::stop-commands::".Length..]}::", lines[2]);
    }

    // --- The CLI's boundary -------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("@branch")]
    public void The_parser_passes_action_inputs_through_verbatim(string value)
    {
        var option = new Option<string>("--value") { Required = true };
        var command = new Command("echo") { option };
        command.SetAction(parsed => _job.Log.Write(parsed.GetValue(option)));

        Assert.Equal(0, Cli.Invoke(new RootCommand { command }, ["echo", "--value", value], _job.Actions, _job.Log, _job.Errors));
        Assert.Equal(value, Log);
        Assert.Empty(_job.Errors.ToString());
    }

    [Fact]
    public void A_tool_failure_no_command_handles_fails_the_step_with_one_annotation()
    {
        var exitCode = Invoke(() => throw GitHubException.Failed("gh api repos/o/r", new ProcessResult(1, "", "gh: Not Found (HTTP 404)")));

        Assert.Equal(1, exitCode);
        Assert.Equal("::error title=standards fail failed::gh api repos/o/r failed with exit code 1: gh: Not Found (HTTP 404)\n", Log.ReplaceLineEndings("\n"));
        Assert.Equal("", _job.Errors.ToString());
    }

    [Fact]
    public void An_expected_failure_fails_the_step_with_one_annotation_and_no_stack()
    {
        var exitCode = Invoke(() => throw new CommandException("The family 'x' has no scopes."));

        Assert.Equal(1, exitCode);
        Assert.Equal("::error title=standards fail failed::The family 'x' has no scopes.\n", Log.ReplaceLineEndings("\n"));
        Assert.Equal("", _job.Errors.ToString());
    }

    [Fact]
    public void A_fault_fails_the_step_and_its_stack_goes_to_the_error_stream()
    {
        var exitCode = Invoke(() => throw new InvalidOperationException("a bug"));

        Assert.Equal(1, exitCode);
        Assert.Contains("::error title=standards fail failed::a bug", Log, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: a bug", _job.Errors.ToString(), StringComparison.Ordinal);
    }

    private int Invoke(Action action)
    {
        var command = new Command("fail");
        command.SetAction(_ => action());
        return Cli.Invoke(new RootCommand { command }, ["fail"], _job.Actions, _job.Log, _job.Errors);
    }
}
