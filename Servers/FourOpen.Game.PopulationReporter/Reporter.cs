using FourOpen.Game.Modules;

namespace FourOpen.Game.PopulationReporter;

/// <summary>Independently built replacement. Version two can import the built-in reporter's snapshot.</summary>
public sealed class Reporter : IPopulationReporter
{
    private PopulationState _state = new(2, null);

    public PopulationState Capture() => _state;

    public void Restore(PopulationState state)
    {
        if (state.Version is not (1 or 2) || state.LastActivePlayers < 0)
            throw new InvalidOperationException("No compatible population state converter.");
        _state = new(2, state.LastActivePlayers);
    }

    public PublishPopulation OnClosedStep(ClosedPopulationStep step)
    {
        _state = new(2, step.ActiveMainPlayers);
        return new(step.ActiveMainPlayers);
    }
}
