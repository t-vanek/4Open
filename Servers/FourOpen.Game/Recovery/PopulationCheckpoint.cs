using FourOpen.Game.Modules;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Recovery;

/// <summary>Restorable reporter data. NextDueMs uses the stream's elapsed simulation time.
/// A replacement retains the previous deadline and the last absolute count.</summary>
public sealed record PopulationCheckpoint(RegionKey Owner, PopulationState State, long Sequence, long NextDueMs)
{
    internal const long PeriodMs = 5_000;

    // Both supported reporters produce the same projection. Replaying a closed step never
    // loads a DLL, registers a timer, publishes a sample or invokes a gameplay handler.
    internal PopulationCheckpoint Close(long elapsedMs, int active, int version)
    {
        var state = State with { Version = version };
        if (elapsedMs < NextDueMs) return this with { State = state };
        return new(Owner, state with { LastActivePlayers = active }, Sequence + 1,
            elapsedMs + (PeriodMs - elapsedMs % PeriodMs));
    }

    internal void Validate(long elapsedMs, long closedSteps, int players)
    {
        if (State.Version is not (1 or 2) || Sequence < 0 || Sequence > closedSteps ||
            Sequence > elapsedMs / PeriodMs || (Sequence == 0) != (elapsedMs < PeriodMs) ||
            (Sequence == 0) != (State.LastActivePlayers == null) ||
            State.LastActivePlayers < 0 || State.LastActivePlayers > players ||
            NextDueMs != elapsedMs + (PeriodMs - elapsedMs % PeriodMs))
            throw new InvalidDataException("Invalid reporter state or deadline.");
    }

    /// <summary>Attach one real subscriber only after replay has reached the confirmed head.
    /// A v2 snapshot needs the signed v2 DLL and the independently trusted public key.</summary>
    public ModuleHost Resume(byte[]? trustedPublicKey = null, SignedModule? replacement = null)
    {
        if (NextDueMs < PeriodMs || NextDueMs % PeriodMs != 0 || Sequence < 0 ||
            State.Version is not (1 or 2) || (State.Version == 2) != (replacement != null))
            throw new InvalidDataException("Incompatible reporter or timer.");
        Validate(NextDueMs - PeriodMs, long.MaxValue, int.MaxValue);
        var host = new ModuleHost(NextDueMs - PeriodMs, trustedPublicKey, Sequence);
        try
        {
            if (replacement == null)
            {
                var reporter = new PopulationReporter();
                reporter.Restore(State);
                host.RegisterStatic(reporter);
            }
            else
            {
                // Supply the original v2 data directly to ModuleHost's verified restore path.
                // No downgrade to v1 and no code from the snapshot itself is executed.
                host.RegisterStatic(new CapturedState(State));
                if (host.Replace(replacement) != ModuleChange.Applied || host.State != State ||
                    host.ActiveVersion != State.Version)
                    throw new InvalidDataException("Unable to activate the verified reporter.");
            }
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private sealed class CapturedState(PopulationState state) : IPopulationReporter
    {
        public PopulationState Capture() => state;
        public void Restore(PopulationState snapshot) => throw new NotSupportedException();
        public PublishPopulation OnClosedStep(ClosedPopulationStep step) => throw new NotSupportedException();
    }
}
