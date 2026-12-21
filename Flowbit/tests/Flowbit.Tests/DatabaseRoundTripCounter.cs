using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Flowbit.Tests;

/// <summary>
/// What an API host sent to PostgreSQL through EF since the last reset (PERF-01 phase 5): the connections
/// it took from the pool, its commands, and the savepoints, commits, and rollbacks EF sent beside them.
/// Npgsql sends seven reset statements with the first command after each connection taken; they are no
/// round trip of their own. A command may carry several statements; a savepoint is two round trips,
/// one to create it and one to release or roll back to it.
/// </summary>
public sealed class DatabaseRoundTripCounter
{
    private int _connections;
    private int _commands;
    private int _savepoints;
    private int _savepointEnds;
    private int _commits;
    private int _rollbacks;

    public DatabaseRoundTripCounter()
    {
        Interceptors = [new Connections(this), new Commands(this), new Transactions(this)];
    }

    /// <summary>Register all three with an AppDbContext.</summary>
    public IInterceptor[] Interceptors { get; }

    public DatabaseRoundTrips Read() => new(
        Volatile.Read(ref _connections),
        Volatile.Read(ref _commands),
        Volatile.Read(ref _savepoints),
        Volatile.Read(ref _savepointEnds),
        Volatile.Read(ref _commits),
        Volatile.Read(ref _rollbacks));

    public void Reset()
    {
        Interlocked.Exchange(ref _connections, 0);
        Interlocked.Exchange(ref _commands, 0);
        Interlocked.Exchange(ref _savepoints, 0);
        Interlocked.Exchange(ref _savepointEnds, 0);
        Interlocked.Exchange(ref _commits, 0);
        Interlocked.Exchange(ref _rollbacks, 0);
    }

    private sealed class Connections(DatabaseRoundTripCounter counter) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            Interlocked.Increment(ref counter._connections);

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter._connections);
            return Task.CompletedTask;
        }
    }

    private sealed class Commands(DatabaseRoundTripCounter counter) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
            Count(result);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(result));

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result) =>
            Count(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(result));

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result) =>
            Count(result);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(result));

        private T Count<T>(T result)
        {
            Interlocked.Increment(ref counter._commands);
            return result;
        }
    }

    private sealed class Transactions(DatabaseRoundTripCounter counter) : DbTransactionInterceptor
    {
        public override InterceptionResult CreatingSavepoint(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) =>
            Count(ref counter._savepoints, result);

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(ref counter._savepoints, result));

        public override InterceptionResult ReleasingSavepoint(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) =>
            Count(ref counter._savepointEnds, result);

        public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(ref counter._savepointEnds, result));

        public override InterceptionResult RollingBackToSavepoint(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) =>
            Count(ref counter._savepointEnds, result);

        public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(ref counter._savepointEnds, result));

        public override InterceptionResult TransactionCommitting(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) =>
            Count(ref counter._commits, result);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(ref counter._commits, result));

        public override InterceptionResult TransactionRollingBack(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) =>
            Count(ref counter._rollbacks, result);

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(ref counter._rollbacks, result));

        private static InterceptionResult Count(ref int field, InterceptionResult result)
        {
            Interlocked.Increment(ref field);
            return result;
        }
    }
}

/// <summary>One request's or one purchase request's database work, as <see cref="DatabaseRoundTripCounter"/> counts it.</summary>
public readonly record struct DatabaseRoundTrips(
    int Connections,
    int Commands,
    int Savepoints,
    int SavepointEnds,
    int Commits,
    int Rollbacks)
{
    public int RoundTrips => Commands + Savepoints + SavepointEnds + Commits + Rollbacks;

    public static DatabaseRoundTrips operator +(DatabaseRoundTrips left, DatabaseRoundTrips right) => new(
        left.Connections + right.Connections,
        left.Commands + right.Commands,
        left.Savepoints + right.Savepoints,
        left.SavepointEnds + right.SavepointEnds,
        left.Commits + right.Commits,
        left.Rollbacks + right.Rollbacks);

    public override string ToString() =>
        $"{Connections} connections, {Commands} commands, {Savepoints} savepoints, {Commits} commits, {Rollbacks} rollbacks: {RoundTrips} round trips";
}
