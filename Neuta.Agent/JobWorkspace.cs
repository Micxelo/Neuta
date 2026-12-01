using Neuta.Protocol;

namespace Neuta.Agent;

internal sealed class JobWorkspace : IDisposable
{
    private readonly string input;
    private readonly string work;
    private readonly string output;
    private bool ownsWork;

    public JobWorkspace(string root, Guid jobId)
    {
        string jobPath = Path.Combine(root, jobId.ToString("D"));
        input = Path.Combine(jobPath, ProtocolConstants.InputDirectory);
        work = Path.Combine(jobPath, ProtocolConstants.WorkDirectory);
        output = Path.Combine(jobPath, ProtocolConstants.OutputDirectory);
    }

    public string FilePath(string name) => Path.Combine(work, name);

    /// <summary>
    /// Stages the specified input files from the job's input directory into the working directory.
    /// </summary>
    /// <exception cref="AgentException"/>
    /// <exception cref="IOException"/>
    public async Task StageInputsAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            CheckDirectory(Path.GetDirectoryName(input)!);
            CheckDirectory(input);
            if (Path.Exists(work) || Path.Exists(output))
                throw new AgentException(ProtocolErrorCodes.DuplicateJob,
                    "A working or output directory already exists for this job.", "stageInput");

            Directory.CreateDirectory(work);
            ownsWork = true;
            foreach (string name in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string source = Path.Combine(input, name);

                // refuse directories, junctions, symlinks and other non-regular files
                FileAttributes attributes = File.GetAttributes(source);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException($"Input {name} must be a regular file in the job directory.");

                await using FileStream original = File.OpenRead(source);
                if (original.Length == 0)
                    throw new IOException($"Input {name} is empty.");

                await using FileStream snapshot = File.Open(FilePath(name), FileMode.CreateNew, FileAccess.Write);
                await original.CopyToAsync(snapshot, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ProtocolErrorCodes.InvalidInput, ex.Message, "stageInput");
        }
    }
    /// <summary>
    /// Publishes the specified files from the working directory into the job's output directory.
    /// </summary>
    /// <exception cref="AgentException"/>
    public async Task PublishAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        string publish = Path.Combine(work, "publish");

        try
        {
            Directory.CreateDirectory(publish);
            foreach (string name in files)
                await MoveAsync(() => File.Move(FilePath(name), Path.Combine(publish, name)), cancellationToken);
            await MoveAsync(() => Directory.Move(publish, output), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ProtocolErrorCodes.OutputPublishFailed, ex.Message, "publishOutput");
        }
    }

    private static async Task MoveAsync(Action move, CancellationToken cancellationToken)
    {
        for (int delay = 20; ; delay *= 2)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                move();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && delay <= 320 &&
                (ex is IOException or UnauthorizedAccessException) && (ex.HResult & 0xffff) is 5 or 32 or 33)
            {
                // Windows scanners may briefly hold newly generated files open after the engine exits
                //  5 - ERROR_ACCESS_DENIED
                // 32 - ERROR_SHARING_VIOLATION
                // 33 - ERROR_LOCK_VIOLATION
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public void Dispose()
    {
        if (!ownsWork)
            return;

        try
        {
            Directory.Delete(work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an already-published result stays valid even if directory cleanup fails
            Console.Error.WriteLine($"Could not clean the job directory {work}: {ex.Message}");
        }
    }

    private static void CheckDirectory(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Expected a regular directory at {path}.");
    }
}
