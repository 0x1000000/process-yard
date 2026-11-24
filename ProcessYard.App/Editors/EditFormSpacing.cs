using Avalonia;

namespace ProcessYard.App.Editors;

internal static class EditFormSpacing
{
    internal const double LabelSpacing = 6;
    internal const double SectionSpacing = 12;

    private const double FieldGap = 10;
    internal static readonly Thickness BeforeField = new(0, FieldGap, 0, 0);
}