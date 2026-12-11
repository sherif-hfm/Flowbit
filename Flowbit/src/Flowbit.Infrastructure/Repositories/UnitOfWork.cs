using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Flowbit.Infrastructure.Data;
using Flowbit.Service.Abstractions;

namespace Flowbit.Infrastructure.Repositories;

public sealed class UnitOfWork(AppDbContext dbContext) : IUnitOfWork
{
    private EfWorkflowTransaction? _open;

    public async Task<IWorkflowTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        _open = new EfWorkflowTransaction(transaction, dbContext, this);
        return _open;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) =>
        dbContext.SaveChangesAsync(cancellationToken);

    public void DiscardChanges() =>
        dbContext.ChangeTracker.Clear();

    public void AfterCommit(Action callback)
    {
        if (_open is null)
        {
            callback();
            return;
        }

        _open.AfterCommit.Add(callback);
    }

    public async Task<IWorkflowTransaction?> BeginSnapshotReadAsync(CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is not null)
        {
            return null;
        }

        // Npgsql sends BEGIN with the first statement, so the snapshot costs no round trip
        // until the commit. PostgreSQL takes it at that first statement.
        var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken);
        dbContext.InSnapshotRead = true;
        return new SnapshotReadTransaction(transaction, dbContext);
    }

    // A snapshot read has no writes and no after-commit observations, so ending it never
    // clears the change tracker, which may still hold the caller's committed entities.
    private sealed class SnapshotReadTransaction(
        IDbContextTransaction transaction,
        AppDbContext dbContext) : IWorkflowTransaction
    {
        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                dbContext.InSnapshotRead = false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync();
            }
            finally
            {
                dbContext.InSnapshotRead = false;
            }
        }
    }

    private sealed class EfWorkflowTransaction(
        IDbContextTransaction transaction,
        AppDbContext dbContext,
        UnitOfWork owner) : IWorkflowTransaction
    {
        private bool _committed;

        public List<Action> AfterCommit { get; } = [];

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            await transaction.CommitAsync(cancellationToken);
            _committed = true;
            Close();
            foreach (var callback in AfterCommit)
            {
                callback();
            }

            AfterCommit.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            Close();
            await transaction.DisposeAsync();
            if (!_committed)
            {
                // A rolled-back transaction's observations describe work that never existed.
                AfterCommit.Clear();
                // EF keeps entity mutations after a database rollback. Leaving
                // them tracked lets a later job-only SaveChanges accidentally
                // re-persist workflow state that was intentionally rolled back.
                dbContext.ChangeTracker.Clear();
            }
        }

        private void Close()
        {
            if (ReferenceEquals(owner._open, this))
            {
                owner._open = null;
            }
        }
    }
}
