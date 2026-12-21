using System.Text.Json;

namespace FairPoint.Api.Domain;

public enum ArgumentSource { Record, Upload, Text }

public enum ArgumentStatus { Uploading, Queued, Transcribing, Labelling, Writing, Scoring, Done, Failed, Flagged }

public class Argument
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public ArgumentSource Source { get; set; }
    public string? Title { get; set; }
    public string Language { get; set; } = "auto";
    public ArgumentStatus Status { get; set; }
    public int? DurationSec { get; set; }
    public int? MessageCount { get; set; }
    public const string DefaultSpeakerA = "Speaker 1", DefaultSpeakerB = "Speaker 2";
    public string SpeakerAName { get; set; } = DefaultSpeakerA;
    public string SpeakerBName { get; set; } = DefaultSpeakerB;
    // A recording has no names until the user gives them, after the script is written.
    public bool HasNames => (SpeakerAName, SpeakerBName) != (DefaultSpeakerA, DefaultSpeakerB);
    public DateTimeOffset ConsentAt { get; set; }
    public bool EmailWhenDone { get; set; }
    public bool PostAfterVerdict { get; set; }
    public DateTimeOffset? MediaDeletedAt { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    // Set when the user deletes it. Everything they wrote or said is gone; the empty row only keeps
    // counting towards the monthly quota, so deleting can't buy more free analyses.
    public DateTimeOffset? DeletedAt { get; set; }

    public Transcript? Transcript { get; set; }
    public Result? Result { get; set; }
    public List<RecordingChunk> Chunks { get; set; } = [];
}

public class RecordingChunk
{
    public Guid ArgumentId { get; set; }
    public int Seq { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string Status { get; set; } = "";
    public JsonDocument? TextJson { get; set; }
}

// JSONB: always read whole, shape changes while prompts are tuned.
public class Transcript
{
    public Guid ArgumentId { get; set; }
    public JsonDocument Segments { get; set; } = null!;
}

public class Result
{
    public Guid ArgumentId { get; set; }
    public JsonDocument Script { get; set; } = null!;
    public JsonDocument Summary { get; set; } = null!;
    public JsonDocument? Verdict { get; set; } // null until scored, and for ever when flagged for safety
    public bool SafetyFlag { get; set; }
    public string Model { get; set; } = "";
    public int TokensIn { get; set; }
    public int TokensOut { get; set; }
    public decimal CostUsd { get; set; }
}
