namespace ProcessYard.App.Output;

internal sealed record OutputAnchorLine(string Text, long? Sequence = null);

internal static class OutputAnchor
{
    public static int Find(OutputAnchorLine anchor, int previousIndex, IReadOnlyList<OutputAnchorLine> current)
    {
        if (current.Count == 0)
        {
            return 0;
        }

        if (anchor.Sequence is { } sequence)
        {
            for (var index = 0; index < current.Count; index++)
            {
                if (current[index].Sequence is { } candidate && candidate >= sequence)
                {
                    return index;
                }
            }

            return current.Count - 1;
        }

        var nearest = Math.Clamp(previousIndex, 0, current.Count - 1);
        var nearestDistance = int.MaxValue;
        for (var index = 0; index < current.Count; index++)
        {
            if (string.Equals(current[index].Text, anchor.Text, StringComparison.Ordinal) &&
                Math.Abs(index - previousIndex) < nearestDistance)
            {
                nearest = index;
                nearestDistance = Math.Abs(index - previousIndex);
            }
        }

        return nearest;
    }
}