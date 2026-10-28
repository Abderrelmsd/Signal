namespace Signal;

/// <summary>Signal's settings (section <c>Signal</c>).</summary>
public sealed class SignalOptions
{
    /// <summary>The cluster's Relay table (<c>schema.table</c>) for sends inside the caller's transaction.</summary>
    public string? RelayTable { get; set; }

    /// <summary>Signal's notifications table, as the caller's connection names it.</summary>
    public string NotificationsTable { get; set; } = "signal_notifications";
}
