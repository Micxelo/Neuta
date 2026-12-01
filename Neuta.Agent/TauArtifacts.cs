using System.Globalization;
using System.Text.Json;
using Neuta.Protocol;

namespace Neuta.Agent;

internal readonly record struct TauPhrase(long StartFrame, int FrameCount);
internal readonly record struct WaveInfo(int SampleRate, int Channels, int BitDepth, long SampleFrames);

internal static class TauArtifacts
{
    private readonly record struct TimingLabel(long Start, long End, string Phoneme);

    public static PhraseIndexEntry[] CreatePhraseIndex(string timing, string phraseList, CancellationToken cancellationToken)
    {
        try
        {
            List<TimingLabel> labels = ReadTiming(timing, cancellationToken);
            var phrases = new List<PhraseIndexEntry>();
            var seen = new HashSet<int>();
            int cursor = 0;
            foreach (string line in File.ReadLines(phraseList))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] fields = line.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 4 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                    fields[2] is not ("0" or "1") || !seen.Add(number))
                {
                    throw new InvalidDataException($"Invalid Tau phrase-list row at phoneme index {cursor}.");
                }
                string[] phonemes = fields[3].Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int first = cursor;
                foreach (string phoneme in phonemes)
                {
                    if (cursor >= labels.Count || labels[cursor].Phoneme != phoneme)
                        throw new InvalidDataException($"Phrase {number} does not match the timing-label phonemes.");
                    cursor++;
                }
                if (phonemes.Length == 0)
                    throw new InvalidDataException($"Phrase {number} has no phonemes.");
                if (fields[2] == "1")
                    phrases.Add(new PhraseIndexEntry(number, first, cursor, labels[first].Start, labels[cursor - 1].End));
            }
            if (cursor != labels.Count)
                throw new InvalidDataException("The phrase list does not cover the timing-label phonemes.");

            return phrases.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new AgentException(ProtocolErrorCodes.InvalidOutput, ex.Message, "predictTiming");
        }
    }

    public static async Task<TauPhrase> ReadPhraseAsync(JobWorkspace workspace, int number, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream index = File.OpenRead(workspace.FilePath(ArtifactNames.PhraseIndex));
            PhraseIndexEntry[]? entries = await JsonSerializer.DeserializeAsync(index,
                ProtocolJsonContext.Default.PhraseIndexEntryArray, cancellationToken);
            if (entries is null)
                throw new InvalidDataException("The phrase index is empty.");

            PhraseIndexEntry[] matches = entries.Where(item => item is not null && item.EnginePhraseNumber == number).Take(2).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"The phrase index must identify exactly one singing phrase with number {number}.");
            PhraseIndexEntry entry = matches[0];
            List<TimingLabel> labels = ReadTiming(workspace.FilePath(ArtifactNames.TimingLabel), cancellationToken);
            if (entry.StartPhonemeIndex < 0 || entry.EndPhonemeIndexExclusive > labels.Count ||
                entry.EndPhonemeIndexExclusive <= entry.StartPhonemeIndex ||
                labels[entry.StartPhonemeIndex].Start != entry.StartTime100ns ||
                labels[entry.EndPhonemeIndexExclusive - 1].End != entry.EndTime100ns)
            {
                throw new InvalidDataException("The selected phrase and the timing label disagree.");
            }

            long start = ToInferenceFrame(entry.StartTime100ns);
            long end = ToInferenceFrame(entry.EndTime100ns);
            if (end <= start || end - start > int.MaxValue)
                throw new InvalidDataException("The selected phrase has an invalid inference frame range.");

            return new TauPhrase(start, (int)(end - start));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new AgentException(ProtocolErrorCodes.InvalidInput, ex.Message, "readPhrase");
        }
    }

    // Tau rounds each boundary to its nearest 10 ms frame, with half frames rounded up.
    private static long ToInferenceFrame(long time100ns)
    {
        int period = ProtocolConstants.F0FramePeriod100ns;
        long frame = Math.DivRem(time100ns, period, out long remainder);
        return remainder >= period / 2 ? frame + 1 : frame;
    }

    private static List<TimingLabel> ReadTiming(string path, CancellationToken cancellationToken)
    {
        var labels = new List<TimingLabel>();
        foreach (string line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out long start) ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long end) || end < start)
            {
                throw new InvalidDataException($"Invalid Tau timing-label row at phoneme index {labels.Count}.");
            }

            labels.Add(new TimingLabel(start, end, fields[2]));
        }
        if (labels.Count == 0)
            throw new InvalidDataException("The timing label has no phonemes.");

        return labels;
    }

    public static void RequireOutput(string path, string stage, string log)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0)
            throw InvalidOutput($"NEUTRINO did not produce a non-empty {file.Name}.", stage, log);
    }

    public static void CheckInputFrames(string path, int width, int declared, int expected)
    {
        if (declared != expected || new FileInfo(path).Length != (long)declared * width * sizeof(float))
            throw new AgentException(ProtocolErrorCodes.InvalidInput,
                $"{Path.GetFileName(path)} must contain {expected} frames of {width} float32 values.", "readPhrase");
    }

    public static void CheckOutputFrames(string path, int width, int expected, string stage, string log)
    {
        RequireOutput(path, stage, log);
        if (new FileInfo(path).Length != (long)expected * width * sizeof(float))
            throw InvalidOutput($"{Path.GetFileName(path)} does not contain {expected} frames of {width} float32 values.", stage, log);
    }

    public static WaveInfo ReadWave(string path, string stage)
    {
        const uint riff = 0x46464952;
        const uint wave = 0x45564157;
        const uint format = 0x20746d66;
        const uint data = 0x61746164;
        using FileStream stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        try
        {
            if (reader.ReadUInt32() != riff)
                throw new InvalidDataException("Expected a RIFF WAV file.");
            long limit = reader.ReadUInt32() + 8L;
            if (reader.ReadUInt32() != wave || limit > stream.Length || limit < stream.Position)
                throw new InvalidDataException("Invalid WAV header or length.");

            int channels = 0, rate = 0, bits = 0, align = 0;
            long audioBytes = 0;
            while (stream.Position + 8 <= limit)
            {
                uint chunk = reader.ReadUInt32();
                uint size = reader.ReadUInt32();
                long next = stream.Position + size + (size & 1);
                if (next > limit && !(next == limit + 1 && (size & 1) != 0))
                    throw new InvalidDataException("A WAV chunk extends beyond the file.");
                if (chunk == format && size >= 16)
                {
                    int tag = reader.ReadUInt16();
                    if (tag is not (1 or 3 or 0xfffe))
                        throw new InvalidDataException("Expected uncompressed WAV audio.");
                    channels = reader.ReadUInt16();
                    rate = reader.ReadInt32();
                    reader.ReadUInt32(); // Byte rate.
                    align = reader.ReadUInt16();
                    bits = reader.ReadUInt16();
                }
                else if (chunk == data)
                {
                    audioBytes = size;
                }
                stream.Position = next;
            }
            if (rate <= 0 || channels != 1 || bits is not (8 or 16 or 24 or 32) ||
                align != channels * (bits / 8) || audioBytes == 0 || audioBytes % align != 0)
            {
                throw new InvalidDataException("The WAV file has no valid mono PCM samples.");
            }

            return new WaveInfo(rate, channels, bits, audioBytes / align);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            throw new AgentException(ProtocolErrorCodes.InvalidOutput, ex.Message, stage);
        }
    }

    private static AgentException InvalidOutput(string message, string stage, string log) =>
        new(new ProtocolError(ProtocolErrorCodes.InvalidOutput, message, stage,
            LogTail: log.Length > 8192 ? log[^8192..] : log));
}
