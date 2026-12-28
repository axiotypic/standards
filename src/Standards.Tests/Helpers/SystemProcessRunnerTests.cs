namespace Standards.Tests.Helpers;

public sealed class SystemProcessRunnerTests
{
    // --- Which tool runs: PATH's, never the current directory's or this program's folder's. ---

    [Fact]
    public void A_tool_planted_in_the_current_directory_or_the_programs_folder_does_not_run_but_the_one_on_path_does()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");

        var name = $"app-planted-tool-{Guid.NewGuid():N}";
        var marker = Path.Combine(Path.GetTempPath(), $"{name}.ran");
        var onPath = Directory.CreateTempSubdirectory("standards-path.");
        string[] planted = [Path.Combine(Environment.CurrentDirectory, name), Path.Combine(AppContext.BaseDirectory, name)];
        try
        {
            foreach (var file in planted)
            {
                Executable(file, $"#!/bin/sh\ntouch '{marker}'\n");
            }

            // As git or gh in a checkout an agent changed: neither copy runs.
            var missing = Assert.Throws<ToolNotFoundException>(() => new SystemProcessRunner().Run(name, []));
            Assert.Contains($"{name} is not on PATH", missing.Message, StringComparison.Ordinal);
            Assert.IsAssignableFrom<System.ComponentModel.Win32Exception>(missing);
            Assert.False(File.Exists(marker));

            Executable(Path.Combine(onPath.FullName, name), "#!/bin/sh\necho from-path\n");
            var result = new SystemProcessRunner().Run(name, [], new ProcessOptions { Environment = new Dictionary<string, string?> { ["PATH"] = $"{onPath.FullName}{Path.PathSeparator}/usr/bin{Path.PathSeparator}/bin" } });
            Assert.Equal("from-path\n", result.StandardOutput);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            foreach (var file in planted)
            {
                File.Delete(file);
            }

            File.Delete(marker);
            onPath.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_relative_path_entry_and_a_file_that_is_not_executable_are_skipped()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs file modes.");

        var name = $"app-planted-tool-{Guid.NewGuid():N}";
        var folder = Directory.CreateTempSubdirectory("standards-path.");
        var relative = Path.Combine(Environment.CurrentDirectory, name);
        try
        {
            Executable(relative, "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(folder.FullName, name), "#!/bin/sh\n");

            Assert.Throws<ToolNotFoundException>(() => SystemProcessRunner.Resolve(name, new Dictionary<string, string?> { ["PATH"] = $".{Path.PathSeparator}{folder.FullName}" }));

            Executable(Path.Combine(folder.FullName, name), "#!/bin/sh\n");
            Assert.Equal(Path.Combine(folder.FullName, name), SystemProcessRunner.Resolve(name, new Dictionary<string, string?> { ["PATH"] = $".{Path.PathSeparator}{folder.FullName}" }));
        }
        finally
        {
            File.Delete(relative);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_path_is_run_as_given_and_a_bare_name_from_the_process_path()
    {
        Assert.Equal("/opt/tool/git", SystemProcessRunner.Resolve("/opt/tool/git"));
        Assert.Equal("./tools/git", SystemProcessRunner.Resolve("./tools/git"));
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        Assert.True(Path.IsPathFullyQualified(SystemProcessRunner.Resolve("sh")));
    }

    [Fact]
    public void On_windows_a_bare_name_takes_com_or_exe_alone_never_cmd_or_bat_and_a_quoted_path_entry_counts()
    {
        var folder = Directory.CreateTempSubdirectory("standards-path.");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "tool.cmd"), "@echo planted");
            File.WriteAllText(Path.Combine(folder.FullName, "tool.bat"), "@echo planted");
            var environment = new Dictionary<string, string?>
            {
                ["PATH"] = $"relative;\"{folder.FullName}\"",
                ["PATHEXT"] = ".BAT;.CMD;.EXE;.COM",
            };

            // BatBadBut: cmd.exe would read a .cmd's or .bat's arguments its own way.
            Assert.Throws<ToolNotFoundException>(() => SystemProcessRunner.Resolve("tool", environment, windows: true));

            File.WriteAllText(Path.Combine(folder.FullName, "tool.exe"), string.Empty);
            Assert.Equal(Path.Combine(folder.FullName, "tool.exe"), SystemProcessRunner.Resolve("tool", environment, windows: true));
            // In PATHEXT's order.
            File.WriteAllText(Path.Combine(folder.FullName, "tool.com"), string.Empty);
            Assert.Equal(Path.Combine(folder.FullName, "tool.exe"), SystemProcessRunner.Resolve("tool", environment, windows: true));
            // A PATHEXT without either still tries both; a name with an extension is taken as it is.
            environment["PATHEXT"] = ".CMD";
            Assert.Equal(Path.Combine(folder.FullName, "tool.com"), SystemProcessRunner.Resolve("tool", environment, windows: true));
            Assert.Equal(Path.Combine(folder.FullName, "tool.cmd"), SystemProcessRunner.Resolve("tool.cmd", environment, windows: true));
            Assert.Equal(@"tools\\git", SystemProcessRunner.Resolve(@"tools\\git", environment, windows: true));
            Assert.Equal("C:git", SystemProcessRunner.Resolve("C:git", environment, windows: true));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void Executable(string path, string text)
    {
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Input_reaches_the_tool()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");

        var result = new SystemProcessRunner().Run("sh", ["-c", "cat; exit 3"], new ProcessOptions { StandardInput = "naïve\n" });

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("naïve\n", result.StandardOutput);
    }

    [Fact]
    public void A_tool_that_reads_none_of_its_input_still_answers()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");

        // More than a pipe holds, so the write meets a closed pipe.
        var result = new SystemProcessRunner().Run("sh", ["-c", "echo refused >&2; exit 4"], new ProcessOptions { StandardInput = new string('x', 4 * 1024 * 1024) });

        Assert.Equal(4, result.ExitCode);
        Assert.Equal("refused\n", result.StandardError);
    }

    [Fact]
    public void A_variable_is_set_or_removed_for_one_call()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        var environment = new Dictionary<string, string?> { ["APP_TEST_SET"] = "one", ["HOME"] = null };

        var result = new SystemProcessRunner().Run("sh", ["-c", "printf '%s|%s' \"$APP_TEST_SET\" \"${HOME-unset}\""], new ProcessOptions { Environment = environment });

        Assert.Equal("one|unset", result.StandardOutput);
    }

    [Fact]
    public void A_failed_output_file_does_not_leave_a_large_producer_waiting()
    {
        using var repository = new TemporaryGitRepository();
        repository.Commit("large file", ("data", new string('x', 1024 * 1024)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new ProcessOptions
        {
            StandardOutputFile = Path.Combine(repository.Path, "missing", "output"),
            Cancellation = timeout.Token,
        };

        Assert.Throws<DirectoryNotFoundException>(() =>
            IsolatedProcessRunner.Instance.Run("git", ["-C", repository.Path, "cat-file", "blob", "HEAD:data"], options));
    }

    [Fact]
    public void Output_can_go_to_a_file_byte_for_byte()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        var file = Path.Combine(Path.GetTempPath(), $"standards-output.{Guid.NewGuid():N}");
        try
        {
            var result = new SystemProcessRunner().Run("sh", ["-c", "printf '\\377\\376h\\000'; echo said >&2"], new ProcessOptions { StandardOutputFile = file });

            Assert.True(result.Succeeded);
            Assert.Equal(string.Empty, result.StandardOutput);
            Assert.Equal("said\n", result.StandardError);
            Assert.Equal([0xFF, 0xFE, (byte)'h', 0], File.ReadAllBytes(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_tool_runs_in_the_folder_it_is_given()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        var folder = Directory.CreateTempSubdirectory("standards-runner.");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "marker"), string.Empty);

            var result = new SystemProcessRunner().Run("sh", ["-c", "ls"], new ProcessOptions { WorkingDirectory = folder.FullName });

            Assert.Equal("marker\n", result.StandardOutput);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Each_line_is_echoed_as_well_as_kept()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        using var echo = new StringWriter();

        var result = new SystemProcessRunner().Run("sh", ["-c", "echo one; echo two >&2; exit 2"], new ProcessOptions { Echo = echo });

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("one\n", result.StandardOutput);
        Assert.Equal("two\n", result.StandardError);
        Assert.Equal(["one", "two"], echo.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_echoed_tool_s_output_is_kept_exactly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        using var echo = new StringWriter();

        var result = new SystemProcessRunner().Run("sh", ["-c", "printf 'a\\r\\nb\\n\\nc'"], new ProcessOptions { Echo = echo });

        Assert.Equal("a\r\nb\n\nc", result.StandardOutput);
        Assert.Equal(["a", "b", string.Empty, "c"], echo.ToString().Split(Environment.NewLine)[..^1]);
    }

    [Fact]
    public void A_writer_that_fails_stops_the_echo_but_not_the_reading()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        using var echo = new FailingWriter();

        // Far more than a pipe holds, so a reader that stopped would leave the tool waiting.
        var result = new SystemProcessRunner().Run("sh", ["-c", "i=0; while [ $i -lt 20000 ]; do echo line$i; echo err$i >&2; i=$((i+1)); done"], new ProcessOptions { Echo = echo });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(20000, result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(20000, result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.InRange(echo.Attempts, 1, 2);
    }

    [Fact]
    public void A_tool_that_inherits_the_output_leaves_none_in_the_result()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");

        var result = new SystemProcessRunner().Run("sh", ["-c", "echo inherited; echo inherited >&2; exit 5"], new ProcessOptions { InheritOutput = true });

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public void A_cancelled_run_stops_the_tool_and_what_it_started()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var marker = Path.Combine(Path.GetTempPath(), $"standards-tests.{Guid.NewGuid():N}");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // The child sleeps and then writes a file; a stopped tree never writes it.
        Assert.Throws<OperationCanceledException>(() => new SystemProcessRunner().Run(
            "sh",
            ["-c", $"(sleep 3; touch '{marker}') & wait"],
            new ProcessOptions { InheritOutput = true, Cancellation = cancellation.Token }));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"The run took {stopwatch.Elapsed} to stop.");
        Thread.Sleep(TimeSpan.FromSeconds(3.5));
        Assert.False(File.Exists(marker), "A process the tool started outlived it.");
    }

    [Fact]
    public void A_run_cancelled_before_it_starts_starts_nothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        var marker = Path.Combine(Path.GetTempPath(), $"standards-tests.{Guid.NewGuid():N}");

        Assert.Throws<OperationCanceledException>(() => new SystemProcessRunner().Run(
            "sh", ["-c", $"touch '{marker}'"], new ProcessOptions { Cancellation = new CancellationToken(canceled: true) }));

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void A_tool_cannot_both_inherit_the_output_and_echo_it()
    {
        using var echo = new StringWriter();

        Assert.Throws<ArgumentException>(() => new SystemProcessRunner().Run("sh", ["-c", "true"], new ProcessOptions { InheritOutput = true, Echo = echo }));
    }

    [Fact]
    public void A_cancelled_run_waits_a_bounded_time_for_a_stream_a_runaway_process_holds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs sh.");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // The inner sh leaves the tool's tree, re-parented, and keeps its standard output open.
        var stopped = Assert.Throws<OperationCanceledException>(() => new SystemProcessRunner(stopWait: TimeSpan.FromSeconds(1)).Run(
            "sh",
            ["-c", "(sh -c 'sleep 6' &); sleep 6"],
            new ProcessOptions { Cancellation = cancellation.Token }));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"The run took {stopwatch.Elapsed} to give up.");
        Assert.Equal("sh was cancelled and stopped.", stopped.Message);
    }

    /// <summary>A log whose pipe has closed.</summary>
    private sealed class FailingWriter : StringWriter
    {
        public int Attempts { get; private set; }

        public override void WriteLine(string? value)
        {
            Attempts++;
            throw new IOException("Broken pipe");
        }
    }
}
