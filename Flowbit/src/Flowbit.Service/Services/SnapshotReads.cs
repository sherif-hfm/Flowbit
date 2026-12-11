using Flowbit.Service.Abstractions;

namespace Flowbit.Service.Services;

/// <summary>
/// Runs a read made of several statements in one database snapshot. A response that pairs
/// rows read at different moments can show what never existed together: an instance's new
/// positions beside its old variables, a task beside a later state of its instance, or a total
/// that disagrees with its page. Inside a caller's transaction the read shares it instead; the
/// engine reads there only while it holds the instance's lock.
/// </summary>
internal static class SnapshotReads
{
    public static async Task<T> ReadInSnapshotAsync<T>(
        this IUnitOfWork? unitOfWork,
        Func<Task<T>> read,
        CancellationToken cancellationToken)
    {
        await using var snapshot = unitOfWork is null
            ? null
            : await unitOfWork.BeginSnapshotReadAsync(cancellationToken);
        var result = await read();
        if (snapshot is not null)
        {
            await snapshot.CommitAsync(cancellationToken);
        }

        return result;
    }
}
