using Standards;

return Cli.Run(args, new SystemProcessRunner(), Environment.GetEnvironmentVariable, Console.Out, Console.Error);
