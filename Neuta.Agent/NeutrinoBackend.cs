using System.Diagnostics;
using Neuta.Protocol;

namespace Neuta.Agent;

internal interface INeutrinoBackend : IAsyncDisposable
{
    Task<ConfiguredBackend> ConfigureAsync(ConfigureBackendParameters parameters, CancellationToken cancellationToken);

    Task<JobResult> ExecuteAsync(ConfiguredBackend configuration, SubmitParameters job, JobWorkspace workspace,
        CancellationToken cancellationToken);
}

internal sealed record ConfiguredBackend(
    NeutrinoInstallation Installation, ConfigureBackendResult Result, int JobTimeoutMs, int StartupTimeoutMs);

internal sealed class NeutrinoInstallation(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string Bin => Path.Combine(Root, "bin");
    public string Models => Path.Combine(Root, "model");

    public string Executable(string name) => Path.Combine(Bin, OperatingSystem.IsWindows() ? name + ".exe" : name);

    public ProcessStartInfo CreateStartInfo(string executable, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);

        if (OperatingSystem.IsWindows())
        {
            PrependSearchPath(info, "PATH", [Bin]);
        }
        else if (OperatingSystem.IsLinux())
        {
            // Keep the distribution's search paths local to the child. `ld.so` also accepts ';'.
            string[] bundled = [Bin, Path.Combine(Root, "lib"), Path.Combine(Root, "NSF", "bin")];
            PrependSearchPath(info, "LD_LIBRARY_PATH", bundled.Where(Directory.Exists), ';');
        }

        return info;
    }

    /// <summary>
    /// Prepends the given directories to the specified environment variable in the process start info.
    /// </summary>
    /// <exception cref="AgentException"/>
    private static void PrependSearchPath(ProcessStartInfo info, string variable, IEnumerable<string> directories,
        char? alternativeSeparator = null)
    {
        char[] separators = alternativeSeparator is char other ? [Path.PathSeparator, other] : [Path.PathSeparator];
        string[] bundled = directories.ToArray();

        // refuse installation directories that contain the path separator
        if (bundled.Any(directory => directory.IndexOfAny(separators) >= 0))
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation,
                $"The installation directory cannot be represented in {variable}.");

        info.Environment.TryGetValue(variable, out string? inherited);
        string[] existing = inherited?.Split(separators, StringSplitOptions.RemoveEmptyEntries) ?? [];

        if (bundled.Length == 0 && existing.Length == 0)
            info.Environment.Remove(variable);
        else
            info.Environment[variable] = string.Join(Path.PathSeparator, bundled.Concat(existing));
    }
}
