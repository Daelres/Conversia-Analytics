using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Conversia.IntegrationTests;

/// <summary>
/// TEST HOSTS ONLY. Makes <c>SaveChanges</c> fail like a transient database error (a lost connection, a timeout) when what is being saved
/// matches the rule a test set, so the billing and report jobs can be proven to survive it. With no rule set it does nothing.
/// </summary>
internal sealed class SaveFaults : SaveChangesInterceptor
{
    private readonly Lock _gate = new();
    private Func<IEnumerable<EntityEntry>, bool>? _when;
    private int _remaining;
    private int _thrown;

    public int Thrown => Volatile.Read(ref _thrown);

    /// <summary>Fails the next <paramref name="times"/> saves whose tracked entries match <paramref name="when"/>.</summary>
    public void FailWhen(Func<IEnumerable<EntityEntry>, bool> when, int times = int.MaxValue)
    {
        lock (_gate)
        {
            _when = when;
            _remaining = times;
            _thrown = 0;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _when = null;
            _remaining = 0;
        }
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ThrowIfMatching(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ThrowIfMatching(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void ThrowIfMatching(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_when is null || _remaining <= 0 || !_when(context.ChangeTracker.Entries()))
            {
                return;
            }

            _remaining--;
            _thrown++;
        }

        throw new DbUpdateException("Simulated transient database failure.", new TimeoutException("Simulated timeout."));
    }
}

/// <summary>TEST HOSTS ONLY. Records the text of every command sent while recording is on.</summary>
internal sealed class CommandLog : DbCommandInterceptor
{
    private readonly ConcurrentQueue<string> _commands = new();
    private volatile bool _recording;

    public void Start()
    {
        _commands.Clear();
        _recording = true;
    }

    public IReadOnlyList<string> Stop()
    {
        _recording = false;
        return [.. _commands];
    }

    private void Record(DbCommand command)
    {
        if (_recording)
        {
            _commands.Enqueue(command.CommandText);
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}
