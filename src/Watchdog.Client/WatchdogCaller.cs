namespace TheKrystalShip.KGSM.Watchdog.Model;

/// <summary>
/// Who asked the daemon for an action: the provenance every line the action causes carries
/// (<c>systems/events/provenance.md</c>), travelling as the <c>actor</c>, <c>origin</c>, <c>conversation</c> and
/// <c>attended</c> query parameters of the control surface.
/// </summary>
/// <remarks>
/// Every half is the caller's claim, repeated and never vouched for: the daemon cannot check it, and a half the
/// caller does not know stays null. <see cref="Conversation"/> and <see cref="Attended"/> are an assistant's run
/// and mean something only beside origin <c>assistant</c>.
/// </remarks>
/// <param name="Actor">Whose authority drove the action, <c>provider:name</c>, or null.</param>
/// <param name="Origin">The surface the action came through, or null.</param>
/// <param name="Conversation">The assistant conversation the action came from, or null.</param>
/// <param name="Attended">Whether a person attended the assistant run that drove the action, or null.</param>
public sealed record WatchdogCaller(
    string? Actor = null,
    string? Origin = null,
    string? Conversation = null,
    bool? Attended = null);
