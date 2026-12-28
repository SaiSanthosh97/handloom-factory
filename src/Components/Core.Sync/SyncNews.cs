using HandloomFactory.Core.Common;

namespace HandloomFactory.Core.Sync;

public enum SyncNewsKind
{
    /// <summary>Owner: a worker entered (or changed) their sarees. <see cref="SyncNews.Count"/> is the day's total.</summary>
    Submitted,

    /// <summary>Owner, Saturday evening: wages are ready. <see cref="SyncNews.Count"/> is the number of workers.</summary>
    WeeklyReady,

    /// <summary>Worker: a week was marked paid.</summary>
    Paid,

    /// <summary>Worker: the owner entered or corrected a day. <see cref="SyncNews.Count"/> is the day's total.</summary>
    SetByOwner,
}

/// <summary>Something worth a notification, told only after it is stored on this phone (TD-08).</summary>
/// <param name="Key">The same key replaces the earlier notification (e.g. a second count for the same day).</param>
public sealed record SyncNews(SyncNewsKind Kind, string Key, string Name, int Count, Money Amount, DateRange Days);
