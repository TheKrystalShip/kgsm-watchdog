using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TheKrystalShip.KGSM.Lifecycle;
using TheKrystalShip.KGSM.Watchdog.Events;

using TheKrystalShip.KGSM.Events;
using TheKrystalShip.Testing;
using TheKrystalShip.KGSM.Core.Interfaces;

namespace TheKrystalShip.KGSM.Watchdog.Tests;

/// <summary>
/// A <see cref="WatchdogJournal"/> over an in-memory writer, capturing everything the daemon records.
/// </summary>
/// <remarks>
/// The real journal wrapped around a fake writer, rather than a fake journal. The payload shapes are the
/// part worth asserting — they are what a consumer deserializes — and a fake standing in for
/// <see cref="WatchdogJournal"/> itself would record the call and prove nothing about the JSON that
/// reaches the file.
/// </remarks>
public sealed class RecordingJournal
{
    private readonly RecordingWriter _writer = new();

    /// <summary>The journal to hand to the component under test.</summary>
    public WatchdogJournal Journal { get; }

    /// <summary>
    /// What the daemon says about itself, over the same writer.
    /// </summary>
    /// <remarks>
    /// The same writer deliberately, because that is the production shape: both recorders append to
    /// this producer's one journal, so a test asserting order sees the two kinds of event interleaved
    /// exactly as a reader will.
    /// </remarks>
    public LeafLifecycle Lifecycle { get; }

    public RecordingJournal()
    {
        Journal = new WatchdogJournal(_writer, NullLogger<WatchdogJournal>.Instance);
        Lifecycle = new LeafLifecycle(_writer, NullLogger<LeafLifecycle>.Instance);
    }

    /// <summary>So a test can pass the recorder itself wherever the journal is expected.</summary>
    public static implicit operator WatchdogJournal(RecordingJournal recorder) => recorder.Journal;

    /// <summary>Every event recorded — the spelling the presence tests use.</summary>
    public IReadOnlyList<RecordedEvent> Calls => _writer.Recorded;

    /// <summary>Every event recorded, in order.</summary>
    public IReadOnlyList<RecordedEvent> Recorded => _writer.Recorded;

    /// <summary>The event types recorded, in order — the common assertion.</summary>
    public List<string> Emitted => [.. _writer.Recorded.Select(e => e.Type)];

    /// <summary>
    /// A stable copy of the recorded types, in the dash spelling the call sites use, so an assertion
    /// reads the same as the event name the daemon passes.
    /// </summary>
    public List<string> Snapshot() => [.. _writer.Recorded.Select(e => e.Type.Replace('_', '-'))];

    /// <summary>
    /// Waits for an event type to be recorded. Accepts either spelling, because the call sites name events
    /// the way the engine's command line does and the journal writes the wire form.
    /// </summary>
    public Task WaitFor(string eventType)
    {
        string wanted = eventType.Replace('-', '_');
        return Eventually.Holds(() => _writer.Recorded.Any(e => e.Type == wanted), $"{eventType} is recorded");
    }

    /// <summary>One recorded event: its type, provenance, and the payload as written.</summary>
    /// <param name="Type">The underscore-separated event type.</param>
    /// <param name="Actor">The actor stamped on it.</param>
    /// <param name="Origin">The origin stamped on it.</param>
    /// <param name="Data">The payload, parsed back from exactly what was written.</param>
    /// <param name="Conversation">The assistant conversation handed to the writer, or null.</param>
    /// <param name="Attended">The attendance handed to the writer, or null.</param>
    public sealed record RecordedEvent(
        string Type, string? Actor, string? Origin, JsonElement Data, string? Conversation = null, bool? Attended = null)
    {
        /// <summary>A payload string property, or null when it is absent or JSON null.</summary>
        public string? String(string property)
            => Data.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        /// <summary>Whether the payload carries <paramref name="property"/> as an explicit JSON null.</summary>
        public bool IsNull(string property)
            => Data.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Null;
    }

    private sealed class RecordingWriter : IEventJournalWriter
    {
        public List<RecordedEvent> Recorded { get; } = [];

        public string Producer => "kgsm-watchdog";

        public ValueTask<bool> AppendAsync(
            EventName eventType, JsonElement data, string? actor = null, string? origin = null,
            EventSeverity? severity = null, EventOutcome? outcome = null, string? summary = null,
            CancellationToken token = default, string? conversation = null, bool? attended = null)
        {
            Recorded.Add(new RecordedEvent(eventType, actor, origin, data.Clone(), conversation, attended));
            return ValueTask.FromResult(true);
        }
    }
}
