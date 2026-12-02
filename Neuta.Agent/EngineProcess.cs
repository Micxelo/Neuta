using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Neuta.Protocol;

namespace Neuta.Agent;

internal static class EngineProcess
{
    private const int MaxLogCharacters = 8192;

    public static async Task<string> RunAsync(NeutrinoInstallation installation, string executable,
        IEnumerable<string> arguments, string stage, CancellationToken cancellationToken, int? acceptedExitCode = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        
        using Process process = Start(installation.CreateStartInfo(executable, arguments), stage);

        try
        {
            process.StandardInput.Close();
            Task<string> stdout = ReadTailAsync(process.StandardOutput, cancellationToken);
            Task<string> stderr = ReadTailAsync(process.StandardError, cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            
            string log = (await stdout) + (await stderr);
            if (process.ExitCode != 0 && process.ExitCode != acceptedExitCode)
                throw new AgentException(new ProtocolError(ProtocolErrorCodes.EngineFailed,
                    $"{Path.GetFileName(executable)} exited with code {process.ExitCode}.", 
                    stage, process.ExitCode, LogTail: log.Length > MaxLogCharacters ? log[^MaxLogCharacters..] : log));

            return log;
        }
        finally
        {
            await KillIfRunningAsync(process);
        }
    }

    public static Process Start(ProcessStartInfo info, string stage)
    {
        try
        {
            return Process.Start(info) ?? throw new AgentException(ProtocolErrorCodes.BackendStartFailed,
                $"Could not start {Path.GetFileName(info.FileName)}.", stage);
        }
        catch (Win32Exception ex)
        {
            throw new AgentException(new ProtocolError(
                ProtocolErrorCodes.BackendStartFailed, ex.Message, stage, NativeErrorCode: ex.NativeErrorCode));
        }
    }

    public static async Task KillIfRunningAsync(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
        }
    }

    public static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken cancellationToken = default)
    {
        var tail = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > MaxLogCharacters)
                tail.Remove(0, tail.Length - MaxLogCharacters);
        }

        return tail.ToString();
    }
}
