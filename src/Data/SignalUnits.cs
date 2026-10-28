using Bedrock;

namespace Signal.Data;

/// <summary>A unit of work on Signal's tables: a tenant's (on its cluster) or the system's, committed explicitly.</summary>
public sealed class SignalUnit(SignalDb db, Func<CancellationToken, Task> commit, IAsyncDisposable owner) : IAsyncDisposable
{
    public SignalDb Db { get; } = db;

    public Task CommitAsync(CancellationToken ct) => commit(ct);

    public ValueTask DisposeAsync() => owner.DisposeAsync();
}

/// <summary>Opens units: through Bedrock sessions (each tenant on its own cluster) or plain contexts.</summary>
public interface ISignalUnits
{
    Task<SignalUnit> OpenAsync(bool system, CancellationToken ct);
}

/// <summary>Plain contexts from an <see cref="ISignalDbFactory"/> (one database; tests and single-database products).</summary>
internal sealed class FactoryUnits(ISignalDbFactory factory) : ISignalUnits
{
    public Task<SignalUnit> OpenAsync(bool system, CancellationToken ct)
    {
        var db = system ? factory.CreateSystem() : factory.CreateTenant();
        return Task.FromResult(new SignalUnit(db, _ => Task.CompletedTask, db));
    }
}

/// <summary>Bedrock sessions: a tenant's unit runs in a transaction on the tenant's cluster; the system unit is a plain system context.</summary>
internal sealed class SessionUnits(IBedrockSessionFactory<SignalDb> sessions, IBedrockDbContextFactory<SignalDb> contexts) : ISignalUnits
{
    public async Task<SignalUnit> OpenAsync(bool system, CancellationToken ct)
    {
        if (system)
        {
            var db = contexts.CreateSystem();
            return new SignalUnit(db, _ => Task.CompletedTask, db);
        }

        var session = await sessions.OpenAsync(ct);
        return new SignalUnit(session.Db, session.CommitAsync, session);
    }
}
