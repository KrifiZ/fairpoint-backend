using System.Diagnostics;

namespace FairPoint.Api.Features.Processing;

// Audio/video lives on local disk only while processing. A cleanup job removes anything older than 24 h.
public class MediaService(IConfiguration config)
{
    readonly string _root = config["Storage:MediaPath"] ?? Path.Combine(Path.GetTempPath(), "fairpoint-media");

    public string PathFor(Guid argumentId, string name)
    {
        var dir = Path.Combine(_root, argumentId.ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    // ffmpeg -> 16 kHz mono 16-bit WAV, then the original is deleted at once.
    public async Task<string> ExtractAudioAsync(Guid argumentId, string sourcePath, CancellationToken ct, string name = "audio.wav")
    {
        var wav = PathFor(argumentId, name);
        await FfmpegAsync(["-y", "-i", sourcePath, "-ar", "16000", "-ac", "1", "-sample_fmt", "s16", wav], ct);
        File.Delete(sourcePath);
        return wav;
    }

    // Live recording: the chunks' WAVs, in order, into one file. They share one format, so no re-encoding.
    public async Task<string> JoinAsync(Guid argumentId, IReadOnlyList<string> wavs, CancellationToken ct)
    {
        var list = PathFor(argumentId, "chunks.txt");
        await File.WriteAllLinesAsync(list, wavs.Select(w => $"file '{w.Replace("'", "'\\''")}'"), ct);
        var joined = PathFor(argumentId, "audio.wav");
        await FfmpegAsync(["-y", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", joined], ct);
        return joined;
    }

    static async Task FfmpegAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("ffmpeg", args) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg failed ({p.ExitCode}): {stderr[^Math.Min(500, stderr.Length)..]}");
    }

    // ffmpeg's output: 16 kHz, mono, 16-bit, so 32,000 bytes a second (the header is a rounding error).
    public static double WavSeconds(string wav) => new FileInfo(wav).Length / 32000.0;

    public void DeleteAll(Guid argumentId)
    {
        var dir = Path.Combine(_root, argumentId.ToString("N"));
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public void DeleteOlderThan(TimeSpan age)
    {
        if (!Directory.Exists(_root)) return;
        foreach (var dir in Directory.EnumerateDirectories(_root))
            if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow - age)
                Directory.Delete(dir, recursive: true);
    }
}
