namespace Standards;

/// <summary>
/// An expected failure of a command: an input, a file or a repository breaks one of its rules, and
/// the message says what and, where it can, how to fix it. The CLI fails the step with the message
/// as one error annotation and, as for a <see cref="ToolException"/>, no stack: there is no fault
/// to debug. Throw it, or a type of the command's own derived from it, for a failure a caller can
/// fix; anything else is a fault, whose stack goes to the error stream.
/// </summary>
internal class CommandException : Exception
{
    public CommandException()
    {
    }

    public CommandException(string message)
        : base(message)
    {
    }

    public CommandException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
