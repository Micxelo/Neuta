using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Neuta.Protocol;

namespace Neuta.Agent.NeutrinoBackends;

internal sealed class WindowsNeutrinoBackend : INeutrinoBackend
{
    private static readonly string[] ModelFiles = ["t.bin", "p.bin", "s.bin", "v.bin"];
    private static readonly IReadOnlyDictionary<string, string> TauOptions = new Dictionary<string, string>
    {
        ["threads"] = "-n",
        ["transpose"] = "-f",
        ["styleShift"] = "-k",
        ["supportModelId"] = "-S",
        ["device"] = "-m",
        ["gpuId"] = "-g",
        ["sampleRate"] = "-s",
        ["bitDepth"] = "-b",
        ["verbose"] = "-t"
    };

    public async Task<ConfiguredBackend> ConfigureAsync(ConfigureBackendParameters parameters, CancellationToken cancellationToken)
    {
        var installation = new NeutrinoInstallation(parameters.InstallationDirectory);
        string engine = installation.Executable("neutrino");
        string converter = installation.Executable("musicXMLtoLabel");
        if (!File.Exists(engine) || !File.Exists(converter) || !Directory.Exists(installation.Models))
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation,
                "Expected bin/neutrino.exe, bin/musicXMLtoLabel.exe and a model directory.");

        // check if Tau CLI accepts the required options
        // Tau v3.2.2 prints its help and exits with code 1
        string help = await EngineProcess.RunAsync(installation, engine, ["-h"], "configureBackend", cancellationToken, acceptedExitCode: 1);
        var flags = help.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .ToHashSet(StringComparer.Ordinal);
        string[] requiredFlags = ["-i", "-p", "--skip-timing", "--skip-f0", "--skip-melspec", "--skip-wav"];
        if (!help.Contains("NEUTRINO - Tau", StringComparison.Ordinal) || !requiredFlags.All(flags.Contains))
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation,
                "This installation does not expose the required standalone Tau CLI options.");

        var models = new List<BackendModel>();
        foreach (string directory in Directory.EnumerateDirectories(installation.Models).Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo[] files = ModelFiles.Select(name => new FileInfo(Path.Combine(directory, name))).ToArray();
            if (!files.All(file => file.Exists && file.Length > 0))
                continue;

            // inspect metadata at configure time without reading gigabytes of model weights.
            string stamp = string.Join('\n', files.Select(file => FormattableString.Invariant($"{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}")));
            string infoPath = Path.Combine(directory, "info.toml");
            if (File.Exists(infoPath))
                stamp += "\n" + await File.ReadAllTextAsync(infoPath, cancellationToken);
            models.Add(new BackendModel(Path.GetFileName(directory), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)))));
        }

        if (models.Count == 0)
            throw new AgentException(ProtocolErrorCodes.InvalidInstallation, "No complete Tau voice models were found.");

        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string executable in new[] { engine, converter })
        {
            await using FileStream file = File.OpenRead(executable);
            fingerprint.AppendData(await SHA256.HashDataAsync(file, cancellationToken));
        }

        var result = new ConfigureBackendResult(Guid.NewGuid().ToString("N"), BackendKind.WindowsTauCli,
            Convert.ToHexString(fingerprint.GetHashAndReset()), models, Enum.GetValues<JobOperation>(),
            TauOptions.Where(pair => flags.Contains(pair.Value)).ToDictionary());
        return new ConfiguredBackend(installation, result, parameters.JobTimeoutMs);
    }

    public async Task<JobResult> ExecuteAsync(ConfiguredBackend configuration, SubmitParameters job, JobWorkspace workspace,
        CancellationToken cancellationToken)
    {
        JobOperationContract contract = JobOperationContract.For(job.Operation);
        var installation = configuration.Installation;
        string FullLabel() => workspace.FilePath(ArtifactNames.FullLabel);
        string TimingLabel() => workspace.FilePath(ArtifactNames.TimingLabel);

        if (job.Operation is JobOperation.ConvertScore or JobOperation.PrepareTrack)
        {
            if (job.Operation == JobOperation.ConvertScore &&
                job.Options is { } conversionOptions && conversionOptions != new InferenceOptions())
            {
                throw new AgentException(ProtocolErrorCodes.UnsupportedOption, "Score conversion does not take inference options.");
            }

            string mono = workspace.FilePath(ArtifactNames.MonoLabel);
            string conversionLog = await EngineProcess.RunAsync(installation, installation.Executable("musicXMLtoLabel"),
                [workspace.FilePath(ArtifactNames.Score), FullLabel(), mono], "convertScore", cancellationToken);
            TauArtifacts.RequireOutput(FullLabel(), "convertScore", conversionLog);
            TauArtifacts.RequireOutput(mono, "convertScore", conversionLog);
            if (job.Operation == JobOperation.ConvertScore)
                return new JobResult(contract.OutputFiles, ArtifactNames.FullLabel);
        }

        var arguments = new List<string>
        {
            FullLabel(), TimingLabel(), workspace.FilePath(ArtifactNames.F0),
            workspace.FilePath(ArtifactNames.MelSpec), workspace.FilePath(ArtifactNames.Wav),
            ModelDirectory(configuration, job.ModelId!)
        };
        AddOptions(arguments, configuration, job.Options);

        if (job.Operation is JobOperation.PrepareTrack or JobOperation.PredictTiming)
        {
            string phraseList = workspace.FilePath(ArtifactNames.EnginePhraseList);
            arguments.AddRange(["-i", phraseList, "--skip-f0", "--skip-melspec", "--skip-wav"]);
            string timingLog = await RunAsync("predictTiming");
            TauArtifacts.RequireOutput(TimingLabel(), "predictTiming", timingLog);
            TauArtifacts.RequireOutput(phraseList, "predictTiming", timingLog);
            PhraseIndexEntry[] phrases = TauArtifacts.CreatePhraseIndex(TimingLabel(), phraseList, cancellationToken);
            await using FileStream index = File.Create(workspace.FilePath(ArtifactNames.PhraseIndex));
            await JsonSerializer.SerializeAsync(index, phrases, ProtocolJsonContext.Default.PhraseIndexEntryArray, cancellationToken);
            return new JobResult(contract.OutputFiles, ArtifactNames.PhraseIndex);
        }

        TauPhrase phrase = await TauArtifacts.ReadPhraseAsync(workspace, job.EnginePhraseNumber!.Value, cancellationToken);
        string stage = job.Operation switch
        {
            JobOperation.PredictF0 => "predictF0",
            JobOperation.PredictMelSpec => "predictMelSpec",
            JobOperation.SynthesizeWav => "synthesizeWav",
            _ => "renderPhrase"
        };
        arguments.AddRange(["--skip-timing", "-p", job.EnginePhraseNumber.Value.ToString(CultureInfo.InvariantCulture)]);
        if (contract.RequiresF0FrameCount)
        {
            TauArtifacts.CheckInputFrames(workspace.FilePath(ArtifactNames.F0), 1, job.F0FrameCount!.Value, phrase.FrameCount);
            arguments.Add("--skip-f0");
        }
        if (job.Operation == JobOperation.SynthesizeWav)
        {
            TauArtifacts.CheckInputFrames(workspace.FilePath(ArtifactNames.MelSpec), ProtocolConstants.MelSpecValuesPerFrame,
                phrase.FrameCount, phrase.FrameCount);
        }
        if (!contract.ProducesWav)
            arguments.Add("--skip-wav");
        if (job.Operation is JobOperation.PredictF0 or JobOperation.SynthesizeWav)
            arguments.Add("--skip-melspec");

        string log = await RunAsync(stage);
        if (job.Operation == JobOperation.PredictF0)
        {
            TauArtifacts.CheckOutputFrames(workspace.FilePath(ArtifactNames.F0), 1, phrase.FrameCount, stage, log);
            return PhraseResult(ArtifactNames.F0);
        }

        if (job.Operation is JobOperation.PredictMelSpec or JobOperation.RenderPhrase)
        {
            TauArtifacts.CheckOutputFrames(workspace.FilePath(ArtifactNames.MelSpec), ProtocolConstants.MelSpecValuesPerFrame,
                phrase.FrameCount, stage, log);
            if (job.Operation == JobOperation.PredictMelSpec)
                return PhraseResult(ArtifactNames.MelSpec);
        }

        string wav = workspace.FilePath(ArtifactNames.Wav);
        TauArtifacts.RequireOutput(wav, stage, log);
        WaveInfo audio = TauArtifacts.ReadWave(wav, stage);
        if ((job.Options?.SampleRate is int rate && rate != audio.SampleRate) ||
            (job.Options?.BitDepth is int bits && bits != audio.BitDepth))
        {
            throw new AgentException(ProtocolErrorCodes.EngineOptionNotApplied,
                "The generated WAV does not match the requested sample rate or bit depth.", stage);
        }
        int framesPerSecond = (int)(TimeSpan.TicksPerSecond / ProtocolConstants.F0FramePeriod100ns);
        long expectedSamples = (long)phrase.FrameCount * audio.SampleRate / framesPerSecond;
        if (Math.Abs(audio.SampleFrames - expectedSamples) > 1)
            throw new AgentException(ProtocolErrorCodes.InvalidOutput, "The WAV duration does not match the selected phrase.", stage);

        return PhraseResult(ArtifactNames.Wav) with
        {
            StartSampleInTrack = (long)((Int128)phrase.StartFrame * audio.SampleRate / framesPerSecond),
            SampleRate = audio.SampleRate,
            Channels = audio.Channels,
            BitDepth = audio.BitDepth,
            SampleFrames = audio.SampleFrames
        };

        Task<string> RunAsync(string name) => EngineProcess.RunAsync(installation, installation.Executable("neutrino"),
            arguments, name, cancellationToken);

        JobResult PhraseResult(string file) => new(contract.OutputFiles, file, phrase.StartFrame,
            ProtocolConstants.F0FramePeriod100ns, phrase.FrameCount);
    }

    private static string ModelDirectory(ConfiguredBackend configuration, string id)
    {
        BackendModel? model = configuration.Result.Models.FirstOrDefault(model =>
            string.Equals(model.ModelId, id, StringComparison.OrdinalIgnoreCase));
        if (model is null)
            throw new AgentException(ProtocolErrorCodes.UnknownModel, $"The configured installation has no model '{id}'.");

        return Path.Combine(configuration.Installation.Models, model.ModelId) + Path.DirectorySeparatorChar;
    }

    private static void AddOptions(List<string> arguments, ConfiguredBackend configuration, InferenceOptions? options)
    {
        if (options is null)
            return;
        if (options.GpuId.HasValue && options.Device != InferenceDevice.Gpu)
            throw new AgentException(ProtocolErrorCodes.InvalidParameters, "gpuId requires device 'gpu'.");

        AddNumber("threads", options.Threads);
        AddNumber("transpose", options.Transpose);
        AddNumber("styleShift", options.StyleShift);
        if (options.SupportModelId is { } support)
            Add("supportModelId", ModelDirectory(configuration, support));
        if (options.Device == InferenceDevice.BestGpu)
            Add("device");
        if (options.Device == InferenceDevice.Gpu)
            AddNumber("gpuId", options.GpuId);
        AddNumber("sampleRate", options.SampleRate);
        AddNumber("bitDepth", options.BitDepth);
        if (options.Verbose == true)
            Add("verbose");

        void AddNumber(string option, int? value)
        {
            if (value is int number)
                Add(option, number.ToString(CultureInfo.InvariantCulture));
        }

        void Add(string option, string? value = null)
        {
            if (!configuration.Result.OptionMappings.TryGetValue(option, out string? flag))
                throw new AgentException(ProtocolErrorCodes.UnsupportedOption, $"This Tau CLI does not support '{option}'.");
            arguments.Add(flag);
            if (value is not null)
                arguments.Add(value);
        }
    }
}
