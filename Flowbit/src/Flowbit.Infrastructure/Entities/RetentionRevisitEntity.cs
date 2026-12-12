namespace Flowbit.Infrastructure.Entities;

/// <summary>
/// A finished instance that a retention scan position has passed and that still needs a visit
/// for one table: it was locked when the scan reached it, or a deletion in another category
/// released one of its rows. Only retention reads and writes it, in its batch transactions.
/// No foreign key: queuing a locked instance must not wait for that instance's lock.
/// </summary>
public sealed class RetentionRevisitEntity
{
    public string TableName { get; set; } = string.Empty;
    public long InstanceId { get; set; }
}
