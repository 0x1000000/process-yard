using Avalonia.Controls;
using Avalonia.Layout;
using ProcessYard.Core;

namespace ProcessYard.App.Editors;

internal static class DefinitionIdField
{
    internal static Control WithPrefix(TextBox input, string? ns, TextBox? namespaceInput = null)
    {
        var prefix = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new("Auto,*"), Children = { prefix, input } };
        Grid.SetColumn(input, 1);
        Update(ns);
        if (namespaceInput is not null)
        {
            namespaceInput.TextChanged += (_, _) => Update(namespaceInput.Text?.Trim());
        }

        return row;

        void Update(string? value)
        {
            prefix.IsVisible = !string.IsNullOrEmpty(value);
            prefix.Text = CatalogIds.Qualify(value, "");
        }
    }
}
