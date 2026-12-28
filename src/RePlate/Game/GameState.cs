using Dalamud.Game.ClientState.Conditions;

namespace RePlate.Game;

public static class GameState
{
    /// <summary>
    /// True when this character isn't the one playing any more, or is on a loading screen: anything still running in the
    /// game's windows has to stop.
    /// </summary>
    public static bool Left(ulong owner) =>
        !Plugin.PlayerState.IsLoaded || Plugin.PlayerState.ContentId != owner ||
        Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] ||
        Plugin.Condition[ConditionFlag.LoggingOut];
}
