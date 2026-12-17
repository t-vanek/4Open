namespace FourOpen.Game.Modules;

/// <summary>Stack-only input after a region step commits. No player or map references cross the boundary.</summary>
public readonly ref struct ClosedPopulationStep
{
    internal ClosedPopulationStep(int activeMainPlayers) => ActiveMainPlayers = activeMainPlayers;
    public int ActiveMainPlayers { get; }
}

public readonly record struct PopulationState(int Version, int? LastActivePlayers);
public readonly record struct PublishPopulation(int ActivePlayers);

/// <summary>The host stamps a validated request. Delivery and the assignment envelope belong to the caller.</summary>
public readonly record struct PopulationCommand(long Sequence, int ActivePlayers);

/// <summary>The first module role intentionally has just one read and one typed output.</summary>
public interface IPopulationReporter
{
    PopulationState Capture();
    void Restore(PopulationState state);
    PublishPopulation OnClosedStep(ClosedPopulationStep step);
}

/// <summary>Built-in version registered explicitly by the map host.</summary>
public sealed class PopulationReporter : IPopulationReporter
{
    private PopulationState _state = new(1, null);

    public PopulationState Capture() => _state;

    public void Restore(PopulationState state)
    {
        if (state.Version != 1 || state.LastActivePlayers < 0)
            throw new InvalidOperationException("Unsupported population snapshot.");
        _state = state;
    }

    public PublishPopulation OnClosedStep(ClosedPopulationStep step)
    {
        _state = new(1, step.ActiveMainPlayers);
        return new(step.ActiveMainPlayers);
    }
}
