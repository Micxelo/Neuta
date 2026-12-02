using System.Diagnostics;
using System.Net.NetworkInformation;
using Neuta.Protocol;

namespace Neuta.Agent.NeutrinoBackends;

internal sealed class WindowsTauServer : IAsyncDisposable
{
    public const int Port = 12345;
    private const int ShutdownTimeoutMs = 1_500;
    private readonly SemaphoreSlim gate = new(1, 1);
    private RunningServer? running;

    private sealed record RunningServer(NeutrinoInstallation Installation, bool UseGpu, Process Process,
        Task<string> Stdout, Task<string> Stderr);

    public async Task<string> RunAsync(NeutrinoInstallation installation, bool? useGpu, IEnumerable<string> arguments,
        string stage, int startupTimeoutMs, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            // configuration probes reuse the existing server for the same installation, regardless of its device
            bool needsGpu = useGpu ?? (UsesInstallation(installation) && running!.UseGpu);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(startupTimeoutMs);
            try
            {
                await EnsureStartedAsync(installation, needsGpu, stage, startup.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AgentException(ProtocolErrorCodes.BackendStartFailed, "NEUTRINO Server startup timed out.", stage);
            }

            try
            {
                string log = await EngineProcess.RunAsync(installation, installation.Executable("neutrino_client"),
                    arguments, stage, cancellationToken);
                if (log.Split('\n').Any(IsClientError))
                    throw new AgentException(new ProtocolError(ProtocolErrorCodes.EngineFailed,
                        "NEUTRINO Client reported an error.", stage, LogTail: log.Length > 8192 ? log[^8192..] : log));
                if (useGpu is null && !log.Contains("start inference process", StringComparison.OrdinalIgnoreCase))
                    throw new AgentException(ProtocolErrorCodes.InvalidInstallation,
                        "The Server did not return the expected legacy Tau help response.", stage);
                return log;
            }
            catch (Exception ex) when (ex is OperationCanceledException or AgentException or IOException)
            {
                // killing the short-lived Client does not cancel inference inside the Server
                await StopAsync(graceful: false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool UsesInstallation(NeutrinoInstallation installation) =>
        string.Equals(running?.Installation.Root, installation.Root, StringComparison.OrdinalIgnoreCase);

    private async Task EnsureStartedAsync(NeutrinoInstallation installation, bool useGpu, string stage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (running is { } current && UsesInstallation(installation) && current.UseGpu == useGpu &&
            !current.Process.HasExited && WindowsTcpListener.FindLoopbackOwner(Port, stage) == current.Process.Id)
        {
            return;
        }

        await StopAsync(graceful: true);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == Port))
                throw PortInUse(stage);
        }
        catch (NetworkInformationException ex)
        {
            throw new AgentException(new ProtocolError(ProtocolErrorCodes.BackendStartFailed, ex.Message, stage,
                NativeErrorCode: ex.NativeErrorCode));
        }

        ProcessStartInfo info = installation.CreateStartInfo(installation.Executable("neutrino_server"), []);
        if (!useGpu)
            info.Environment["CUDA_VISIBLE_DEVICES"] = "-1"; // Older Servers can use CUDA even without -m.

        Process process = EngineProcess.Start(info, stage);
        running = new RunningServer(installation, useGpu, process,
            EngineProcess.ReadTailAsync(process.StandardOutput), EngineProcess.ReadTailAsync(process.StandardError));
        try
        {
            process.StandardInput.Close();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int? owner = WindowsTcpListener.FindLoopbackOwner(Port, stage);
                if (owner is int pid && pid != process.Id)
                    throw PortInUse(stage);
                if (process.HasExited)
                {
                    string log = await running.Stdout + await running.Stderr;
                    throw new AgentException(new ProtocolError(ProtocolErrorCodes.BackendStartFailed,
                        $"NEUTRINO Server exited before opening port {Port}.", stage, process.ExitCode,
                        LogTail: log.Length > 8192 ? log[^8192..] : log));
                }
                if (owner == process.Id)
                    return;

                await Task.Delay(25, cancellationToken);
            }
        }
        catch
        {
            await StopAsync(graceful: false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (gate)
        {
            await gate.WaitAsync();
            await StopAsync(graceful: true);
        }
    }

    private async Task StopAsync(bool graceful)
    {
        if (running is not { } current)
            return;

        running = null;
        using Process process = current.Process;
        try
        {
            if (graceful && !process.HasExited &&
                WindowsTcpListener.FindLoopbackOwner(Port, "stopBackend") == process.Id)
            {
                using var deadline = new CancellationTokenSource(ShutdownTimeoutMs);
                await EngineProcess.RunAsync(current.Installation, current.Installation.Executable("neutrino_client"),
                    ["shutdown"], "stopBackend", deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or AgentException or IOException)
        {
            // the stock client can report a connection reset as the server closes
        }
        finally
        {
            await EngineProcess.KillIfRunningAsync(process);
            await Task.WhenAll(current.Stdout, current.Stderr);
        }
    }

    private static AgentException PortInUse(string stage) => new(ProtocolErrorCodes.BackendPortInUse,
        $"TCP port {Port} is already in use.", stage);

    private static bool IsClientError(string line)
    {
        line = line.TrimStart();
        return line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Connect failed:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Socket creation failed:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("WSAStartup failed", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Send failed:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Recv failed:", StringComparison.OrdinalIgnoreCase);
    }
}
