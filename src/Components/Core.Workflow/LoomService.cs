using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;

namespace HandloomFactory.Core.Workflow;

/// <summary>
/// The factory's looms (D22), managed by the owner in Settings: add any number, rename, disable or enable again.
/// Looms are never deleted, so rates and entries on a disabled loom stay in the history and reports.
/// </summary>
public sealed class LoomService(WorkflowContext context)
{
    /// <summary>All looms, active and disabled, in order.</summary>
    public async Task<Result<IReadOnlyList<Loom>>> ListAsync(CancellationToken cancellationToken = default) =>
        context.Session.IsAdmin
            ? Result.Success(await context.LoomsAsync(cancellationToken))
            : Result.Fail<IReadOnlyList<Loom>>(ErrorCode.NotAllowed);

    /// <summary>The name offered for the next loom: "Loom 2", "Loom 3"… (the first number not in use).</summary>
    public async Task<string> SuggestNameAsync(CancellationToken cancellationToken = default)
    {
        var names = (await context.LoomsAsync(cancellationToken)).Select(l => l.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var n = names.Count + 1;
        while (names.Contains($"Loom {n}"))
        {
            n++;
        }

        return $"Loom {n}";
    }

    public async Task<Result<Loom>> AddAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<Loom>(ErrorCode.NotAllowed);
        }

        var looms = await context.LoomsAsync(cancellationToken);
        if (Check(name, null, looms) is { } error)
        {
            return Result.Fail<Loom>(error);
        }

        var now = context.Now;
        var loom = new Loom(Loom.NewId(), name.Trim(), true, looms.Count == 0 ? 1 : looms.Max(l => l.Order) + 1, now, now);
        var changes = new ChangeSet();
        changes.Looms.Add(loom);
        changes.Audit.Add(context.Audit(AuditActions.LoomAdded, "Loom", loom.Id, null, loom.Name));
        await context.Store.CommitAsync(changes, cancellationToken);
        return Result.Success(loom);
    }

    public async Task<Result<Loom>> RenameAsync(string loomId, string name, CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail<Loom>(ErrorCode.NotAllowed);
        }

        var looms = await context.LoomsAsync(cancellationToken);
        if (looms.FirstOrDefault(l => l.Id == loomId) is not { } loom)
        {
            return Result.Fail<Loom>(ErrorCode.NotFound);
        }

        if (Check(name, loomId, looms) is { } error)
        {
            return Result.Fail<Loom>(error);
        }

        var renamed = loom with { Name = name.Trim(), UpdatedAt = context.Now };
        var changes = new ChangeSet();
        changes.Looms.Add(renamed);
        changes.Audit.Add(context.Audit(AuditActions.LoomUpdated, "Loom", loom.Id, loom.Name, renamed.Name));
        await context.Store.CommitAsync(changes, cancellationToken);
        return Result.Success(renamed);
    }

    /// <summary>
    /// A disabled loom is no longer offered for new entries or rates; its history stays. At least one loom stays active.
    /// </summary>
    public async Task<Result> SetActiveAsync(string loomId, bool active, CancellationToken cancellationToken = default)
    {
        if (!context.Session.IsAdmin)
        {
            return Result.Fail(ErrorCode.NotAllowed);
        }

        var looms = await context.LoomsAsync(cancellationToken);
        if (looms.FirstOrDefault(l => l.Id == loomId) is not { } loom)
        {
            return Result.Fail(ErrorCode.NotFound);
        }

        if (loom.IsActive == active)
        {
            return Result.Success();
        }

        if (!active && looms.Count(l => l.IsActive) == 1)
        {
            return Result.Fail(ErrorCode.LastActiveLoom);
        }

        var changes = new ChangeSet();
        changes.Looms.Add(loom with { IsActive = active, UpdatedAt = context.Now });
        changes.Audit.Add(context.Audit(AuditActions.LoomUpdated, "Loom", loom.Id, null, $"{loom.Name}: {(active ? "enabled" : "disabled")}"));
        await context.Store.CommitAsync(changes, cancellationToken);
        return Result.Success();
    }

    private static ErrorCode? Check(string name, string? loomId, IReadOnlyList<Loom> looms)
    {
        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > Loom.MaxNameLength)
        {
            return ErrorCode.NameRequired;
        }

        return looms.Any(l => l.Id != loomId && string.Equals(l.Name, trimmed, StringComparison.CurrentCultureIgnoreCase))
            ? ErrorCode.LoomNameTaken
            : null;
    }
}
