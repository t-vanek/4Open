using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Persistence;

/// <summary>Stable input for one closed simulation step. A retry retains all fields.
/// Only the region writer assigns the expected and resulting journal versions.</summary>
public sealed record MovementCommand(Guid OperationId, EntityId Entity, Position Position,
    long Step, long ElapsedMs, DateTimeOffset OccurredAt, int? ReporterVersion = null);

/// <summary>One local writer per movement stream. Open it before routing inputs to the
/// region. A suspended stream needs a fresh recovery before it can accept work again.</summary>
public sealed class MovementWriter
{
    private readonly GameStore _store;
    private readonly RegionLoop _region;
    private readonly GameActor _authority;
    private readonly MovementStream _stream;
    private readonly RegionRecovery _live;
    private readonly Guid _resource;
    private volatile bool _suspended;

    private MovementWriter(GameStore store, RegionLoop region, GameActor actor, MovementStream stream,
        RegionRecovery live)
    {
        (_store, _region, _authority, _stream, _live) = (store, region, actor, stream, live);
        _resource = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(stream.StreamId)).AsSpan(0, 16));
    }

    public bool IsSuspended => _suspended || _region.Faulted.IsCompleted;

    public static async Task<MovementWriter> OpenAsync(GameStore store, RegionLoop region, GameActor actor,
        MovementStream stream, CancellationToken token = default)
    {
        if (region.Key != new RegionKey(stream.Areas[0].Key.Scope, actor.Region, stream.Generation))
            throw new GameRuleException("The movement stream belongs to a different region writer.");
        var live = await store.RestoreRegionAsync(actor, stream, token);
        return new MovementWriter(store, region, actor, stream, live);
    }

    /// <summary>Cancellation withdraws only an input still waiting for admission. Once
    /// accepted, its completion and any receipt lookup keep the stream reservation.</summary>
    public Task<GameReceipt> MoveAsync(GameActor actor, MovementCommand command, CancellationToken token = default)
        => SubmitAsync<GameReceipt>((turn, done) =>
    {
        if (actor.CharacterId is <= 0 or > uint.MaxValue ||
            actor with { CharacterId = _authority.CharacterId } != _authority)
            throw new GameRuleException("The player is outside this movement authority.");

        var move = _live.PrepareMove(command.OperationId, new((uint)actor.CharacterId), command.Entity,
            command.Position, command.Step, command.ElapsedMs, command.OccurredAt, command.ReporterVersion);
        var store = _store;
        var stream = _stream;
        var admission = turn.TryStartIo(_resource, 128, () => store.CommitOrVerifyMoveAsync(actor, stream, move),
            (_, reply) =>
            {
                if (reply.Error is GameRuleException rejection)
                {
                    done.SetException(rejection);
                    return;
                }
                try
                {
                    if (reply.Error != null) ExceptionDispatchInfo.Throw(reply.Error);
                    if (reply.Value != new GameReceipt(move.OperationId, Guid.Empty, StreamVersion: move.Sequence))
                        throw new InvalidDataException("Movement receipt does not match the prepared input.");
                    _live.Apply(move); // A verified duplicate leaves the projection unchanged.
                    done.SetResult(reply.Value);
                }
                catch (Exception error)
                {
                    _suspended = true;
                    done.SetException(new InvalidOperationException("Movement suspended pending recovery.", error));
                }
            }, alias: command.Entity.Value);
        if (admission != Admission.Accepted)
            throw new InvalidOperationException($"Movement I/O reservation refused ({admission}).");
    }, token);

    public Task<byte[]> SnapshotAsync(CancellationToken token = default) =>
        SubmitAsync<byte[]>((_, done) => done.SetResult(_live.Snapshot()), token);

    private async Task<T> SubmitAsync<T>(Action<RegionTurn, TaskCompletionSource<T>> start, CancellationToken token)
    {
        if (IsSuspended) throw new InvalidOperationException("Movement stream is suspended.");
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = await _region.PostAsync(turn =>
        {
            // Check here too: a command already queued behind an uncertain operation
            // must not prepare a new version from a stale projection.
            if (IsSuspended) done.SetException(new InvalidOperationException("Movement stream is suspended."));
            else
            {
                try { start(turn, done); }
                catch (Exception error) { done.SetException(error); }
            }
            return ValueTask.CompletedTask;
        }, bytes: 128, resource: _resource, kind: RegionInput.Durable, generation: _stream.Generation,
            cancellationToken: token);
        if (admission != Admission.Accepted)
            throw new InvalidOperationException($"Movement input refused ({admission}).");
        if (await Task.WhenAny(done.Task, _region.Faulted) == _region.Faulted)
            throw new InvalidOperationException("The region writer stopped.", await _region.Faulted);
        return await done.Task;
    }
}

public sealed partial class GameStore
{
    internal async Task<GameReceipt> CommitOrVerifyMoveAsync(GameActor actor, MovementStream stream, MovementEvent move)
    {
        try { return await CommitMoveAsync(actor, stream, move); }
        catch (Exception write) when (write is not (GameRuleException or InvalidDataException))
        {
            try
            {
                // BeginAsync waits for the original transaction and checks the actor,
                // kind and exact payload digest. Never issue the write a second time.
                return await TransactionAsync(async db =>
                {
                    var receipt = await BeginAsync(db, actor, move.OperationId, "move",
                        SHA256.HashData(move.Encode()), default);
                    if (receipt == null || await MovementHeadAsync(db, actor, stream, create: false, default) < move.Sequence)
                        throw new InvalidDataException("No confirmed movement at the requested version.");
                    return receipt;
                }, default);
            }
            catch (Exception lookup)
            {
                throw new AggregateException("Unable to confirm the original movement.", write, lookup);
            }
        }
    }
}
