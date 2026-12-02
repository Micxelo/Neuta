using System.Reflection;
using System.Text;
using Neuta.Protocol;

namespace Neuta.Agent;

internal class Program
{
    public static async Task<int> Main(string[] args)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        Console.OutputEncoding = utf8;

        Assembly assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        AssemblyName assemblyName = assembly.GetName();

        if (args.Any(a => a is "--help" or "-h"))
        {
            var assemblyVersion = assemblyName.Version?.ToString() ?? "unknown";
            string productVersion =
                assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assemblyVersion;

            Console.WriteLine($"Neuta.Agent version {productVersion}");
            Console.WriteLine("Usage: Neuta.Agent --session-root <absolute-directory>");
            return 0;
        }

        if (args is not ["--session-root", var root] || !Path.IsPathFullyQualified(root))
        {
            Console.Error.WriteLine("Invalid arguments. Expected --session-root followed by an absolute directory.");
            return 2;
        }

        try
        {
            root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
            await using INeutrinoBackend backend = OperatingSystem.IsWindows()
                ? new NeutrinoBackends.WindowsNeutrinoBackend()
                : OperatingSystem.IsLinux()
                    ? new NeutrinoBackends.LinuxNeutrinoBackend()
                    : throw new PlatformNotSupportedException("Neuta.Agent currently runs on Windows and Linux.");

            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            var session = new AgentSession(root, backend, new NdjsonReader(input), new NdjsonWriter(output));
            await session.RunAsync();

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
