using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace BookingEngine.IntegrationTests.Infrastructure;

public enum TransientCommitFaultPoint
{
    BeforeCommit = 1,
    AfterCommit = 2
}

public sealed class TransientCommitFaultInjector : DbTransactionInterceptor
{
    private int _armedFaultPoint;

    public int FaultsTriggered { get; private set; }

    public void Arm(TransientCommitFaultPoint faultPoint)
    {
        FaultsTriggered = 0;
        Volatile.Write(ref _armedFaultPoint, (int)faultPoint);
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        return ConsumeFault(TransientCommitFaultPoint.BeforeCommit)
            ? ValueTask.FromException<InterceptionResult>(CreateTransientException())
            : base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        return ConsumeFault(TransientCommitFaultPoint.AfterCommit)
            ? Task.FromException(CreateTransientException())
            : base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }

    private bool ConsumeFault(TransientCommitFaultPoint faultPoint)
    {
        if (Interlocked.CompareExchange(ref _armedFaultPoint, 0, (int)faultPoint) != (int)faultPoint)
        {
            return false;
        }

        FaultsTriggered++;
        return true;
    }

    private static NpgsqlException CreateTransientException() =>
        new("Injected transient database interruption.", new IOException("Injected socket interruption."));
}

public sealed class CommitVerificationFaultInjector(TransientCommitFaultInjector transactionFaults) : DbCommandInterceptor
{
    private int _armed;
    private int _faultsTriggered;

    public int FaultsTriggered => Volatile.Read(ref _faultsTriggered);

    public void Arm()
    {
        Volatile.Write(ref _faultsTriggered, 0);
        Volatile.Write(ref _armed, 1);
    }

    public void Disarm() => Volatile.Write(ref _armed, 0);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (transactionFaults.FaultsTriggered > 0 &&
            command.CommandText.Contains("SELECT EXISTS", StringComparison.OrdinalIgnoreCase) &&
            command.CommandText.Contains("bookings", StringComparison.OrdinalIgnoreCase) &&
            Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
        {
            Interlocked.Increment(ref _faultsTriggered);
            var table = new DataTable();
            table.Columns.Add("exists", typeof(bool));
            table.Rows.Add(false);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}