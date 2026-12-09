using System.Diagnostics;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

internal static class Git
{
    internal static string Run(string directory, params string[] args)
    {
        var result = TryRun(directory, args);
        if (result.ExitCode != 0)
            throw new IOException($"git {args[0]} failed ({result.ExitCode}): {result.Error.Trim()}");
        return result.Output.TrimEnd('\r', '\n');
    }

    internal static (int ExitCode, string Output, string Error) TryRun(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-c", "user.name=Graph Sample", "-c", "user.email=graph@example.invalid",
                     "-c", "commit.gpgSign=false", "-c", "tag.gpgSign=false" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
