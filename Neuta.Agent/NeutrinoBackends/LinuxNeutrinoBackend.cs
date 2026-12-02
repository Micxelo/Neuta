using Neuta.Protocol;

namespace Neuta.Agent.NeutrinoBackends;

internal sealed class LinuxNeutrinoBackend : INeutrinoBackend
{
    public Task<ConfiguredBackend> ConfigureAsync(ConfigureBackendParameters parameters, CancellationToken cancellationToken) =>
        Task.FromException<ConfiguredBackend>(Unsupported());

    public Task<JobResult> ExecuteAsync(ConfiguredBackend configuration, SubmitParameters job, JobWorkspace workspace,
        CancellationToken cancellationToken) => Task.FromException<JobResult>(Unsupported());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static AgentException Unsupported() => new(ProtocolErrorCodes.PlatformNotSupported,
        "The Linux NEUTRINO backend is not implemented yet.");
}
