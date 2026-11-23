using Avalonia.Controls;
using Avalonia.Media;

namespace ProcessYard.App.Editors;

internal sealed class FieldFeedback
{
    private readonly TextBox _field;
    private readonly Func<string?> _validate;
    private readonly TextBlock _message = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap, Classes = { "failed" } };
    private bool _visited;

    internal FieldFeedback(Panel parent, TextBox field, Func<string?> validate, Action changed)
    {
        this._field = field;
        this._validate = validate;
        parent.Children.Insert(parent.Children.IndexOf(field) + 1, this._message);

        field.TextChanged += (_, _) => Visit();
        field.LostFocus += (_, _) => Visit();

        void Visit()
        {
            this._visited = true;
            this.Refresh();
            changed();
        }
    }

    internal bool HasError { get; private set; }

    internal void Refresh()
    {
        var error = this._visited ? this._validate() : null;
        this.HasError = error is not null;
        this._message.Text = error;
        this._message.IsVisible = this.HasError;
        this._field.Classes.Set("invalid", this.HasError);
    }
}