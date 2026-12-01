using System.Text.Json;
using Neuta.Protocol;

namespace Neuta.Agent;

internal sealed class AgentSession(string root, INeutrinoBackend backend, NdjsonReader reader, NdjsonWriter writer)
{
    private sealed record QueuedJob(SubmitParameters Parameters, ConfiguredBackend Backend, CancellationTokenSource Cancel);

    private readonly Dictionary<string, ConfiguredBackend> configurations = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, QueuedJob> active = [];
    private readonly HashSet<Guid> completed = [];
    private readonly PriorityQueue<QueuedJob, (JobPriority Priority, long Order)> queue = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim ready = new(0);
    private long nextOrder;
    private bool initialized;

    public async Task RunAsync()
    {
        using var stopping = new CancellationTokenSource();
        using (ready)
        {
            Task worker = RunJobsAsync(stopping);
            try
            {
                while (await ReadRequestAsync(stopping.Token) is { } request)
                {
                    if (await HandleRequestAsync(request, stopping.Token))
                        break;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally
            {
                await stopping.CancelAsync();
                ready.Release();
                await worker;
            }
        }
    }

    private async Task<EditorRequest?> ReadRequestAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try { return await reader.ReadRequestAsync(cancellationToken); }
            catch (JsonException ex)
            {
                // Framing and deserialization failures may have no reliable request ID.
                Console.Error.WriteLine($"Invalid NDJSON request: {ex.Message}");
            }
        }
    }

    private async Task<bool> HandleRequestAsync(EditorRequest request, CancellationToken cancellationToken)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Id);
            if (!initialized && request is not (InitializeRequest or ShutdownRequest))
                throw new AgentException(ProtocolErrorCodes.NotInitialized, "Initialize the Agent before sending work.");

            switch (request)
            {
                case InitializeRequest initialize:
                    AgentResponse response = initialize.CreateResponse();
                    initialized |= response.Error is null;
                    await writer.WriteAgentMessageAsync(response);
                    break;
                case ConfigureBackendRequest configure:
                    await ConfigureBackendAsync(configure, cancellationToken);
                    break;
                case SubmitRequest submit:
                    await SubmitAsync(submit);
                    break;
                case CancelRequest cancel:
                    CancelStatus status = Cancel(cancel.Params.JobId);
                    await writer.WriteAgentMessageAsync(AgentResponse.Success(cancel.Id, new CancelResult(status),
                        ProtocolJsonContext.Default.CancelResult));
                    break;
                case ShutdownRequest shutdown:
                    await writer.WriteAgentMessageAsync(AgentResponse.Success(shutdown.Id, new ShutdownResult(),
                        ProtocolJsonContext.Default.ShutdownResult));
                    return true;
            }
        }
        catch (AgentException ex)
        {
            await writer.WriteAgentMessageAsync(AgentResponse.Failure(request.Id, ex.Error));
        }
        catch (ArgumentException ex)
        {
            await writer.WriteAgentMessageAsync(AgentResponse.Failure(request.Id,
                new ProtocolError(ProtocolErrorCodes.InvalidParameters, ex.Message)));
        }

        return false;
    }

    private async Task ConfigureBackendAsync(ConfigureBackendRequest request, CancellationToken cancellationToken)
    {
        request.Params.Validate();
        if (!Path.IsPathFullyQualified(request.Params.InstallationDirectory))
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation, "The NEUTRINO installation path must be absolute.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.Params.StartupTimeoutMs);
        ConfiguredBackend configuration;
        try
        {
            configuration = await backend.ConfigureAsync(request.Params, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentException(ProtocolErrorCodes.BackendStartFailed, "NEUTRINO startup timed out.", "configureBackend");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation, ex.Message, "configureBackend");
        }

        configurations.Add(configuration.Result.BackendId, configuration);
        await writer.WriteAgentMessageAsync(AgentResponse.Success(request.Id, configuration.Result,
            ProtocolJsonContext.Default.ConfigureBackendResult));
    }

    private async Task SubmitAsync(SubmitRequest request)
    {
        SubmitParameters parameters = request.Params;
        parameters.Validate();
        if (!configurations.TryGetValue(parameters.BackendId, out ConfiguredBackend? configuration))
            throw new AgentException(ProtocolErrorCodes.UnknownBackend, "The specified backend has not been configured.");

        if (!configuration.Result.Operations.Contains(parameters.Operation))
            throw new AgentException(ProtocolErrorCodes.UnsupportedOption, "The configured backend does not support this operation.");

        lock (gate)
        {
            if (active.ContainsKey(parameters.JobId) || completed.Contains(parameters.JobId))
                throw new AgentException(ProtocolErrorCodes.DuplicateJob, "The job ID has already been used.");
            if (queue.Count >= ProtocolConstants.MaxQueuedJobs)
                throw new AgentException(ProtocolErrorCodes.QueueFull, "The render queue is full.");
        }

        await writer.WriteAgentMessageAsync(AgentResponse.Success(request.Id, new SubmitResult(true),
            ProtocolJsonContext.Default.SubmitResult));

        var job = new QueuedJob(parameters, configuration, new CancellationTokenSource());
        lock (gate)
        {
            active.Add(parameters.JobId, job);
            queue.Enqueue(job, (parameters.Priority ?? JobPriority.Background, nextOrder++));
        }
        ready.Release();
    }

    private CancelStatus Cancel(Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("A job ID must be a non-empty UUID.");

        lock (gate)
        {
            if (completed.Contains(id))
                return CancelStatus.AlreadyFinished;
            if (!active.TryGetValue(id, out QueuedJob? job))
                throw new AgentException(ProtocolErrorCodes.UnknownJob, "The specified job has not been submitted.");

            job.Cancel.Cancel();
            return CancelStatus.CancellationRequested;
        }
    }

    private async Task RunJobsAsync(CancellationTokenSource stopping)
    {
        try
        {
            while (true)
            {
                await ready.WaitAsync();
                QueuedJob job;
                lock (gate)
                {
                    if (!queue.TryDequeue(out job!, out _))
                        return;
                }

                JobFinishedEvent finished = await RunJobAsync(job, stopping.Token);
                lock (gate)
                {
                    active.Remove(finished.JobId);
                    completed.Add(finished.JobId);
                    job.Cancel.Dispose();
                }
                await writer.WriteAgentMessageAsync(finished);
            }
        }
        finally
        {
            await stopping.CancelAsync();
        }
    }

    private async Task<JobFinishedEvent> RunJobAsync(QueuedJob job, CancellationToken stopping)
    {
        Guid id = job.Parameters.JobId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token, stopping);
        CancellationToken token = deadline.Token;
        if (token.IsCancellationRequested)
            return new JobFinishedEvent(id, JobStatus.Cancelled);

        deadline.CancelAfter(job.Backend.JobTimeoutMs);
        await writer.WriteAgentMessageAsync(new JobStartedEvent(id));
        try
        {
            var contract = JobOperationContract.For(job.Parameters.Operation);
            using var workspace = new JobWorkspace(root, id);
            await workspace.StageInputsAsync(contract.InputFiles, token);
            JobResult result = await backend.ExecuteAsync(job.Backend, job.Parameters, workspace, token);
            await workspace.PublishAsync(contract.OutputFiles, token);
            return new JobFinishedEvent(id, JobStatus.Succeeded, result);
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            return new JobFinishedEvent(id, JobStatus.Cancelled);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return new JobFinishedEvent(id, JobStatus.Failed,
                Error: new ProtocolError(ProtocolErrorCodes.JobTimedOut, "The NEUTRINO job exceeded its execution timeout."));
        }
        catch (AgentException ex)
        {
            return new JobFinishedEvent(id, JobStatus.Failed, Error: ex.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new JobFinishedEvent(id, JobStatus.Failed,
                Error: new ProtocolError(ProtocolErrorCodes.EngineFailed, ex.Message));
        }
    }
}
