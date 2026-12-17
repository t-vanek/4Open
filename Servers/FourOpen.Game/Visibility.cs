namespace FourOpen.Game;

public static class Visibility
{
    /// <summary>
    /// Append changes in scan order. A replacement session is a new occurrence even when the
    /// character ID matches. Only membership checks use a set, never output enumeration.
    /// </summary>
    public static void AppendChanges<T>(List<T> before, List<T> after, List<T> entered, List<T> left)
        where T : class
    {
        if (before.Count == 0)
        {
            entered.AddRange(after);
            return;
        }
        if (after.Count == 0)
        {
            left.AddRange(before);
            return;
        }

        var members = new HashSet<T>(Math.Max(before.Count, after.Count), ReferenceEqualityComparer.Instance);
        foreach (var item in before) members.Add(item);
        foreach (var item in after)
            if (!members.Contains(item)) entered.Add(item);

        members.Clear();
        foreach (var item in after) members.Add(item);
        foreach (var item in before)
            if (!members.Contains(item)) left.Add(item);
    }
}
