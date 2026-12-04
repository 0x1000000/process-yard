using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal sealed class CountedLabel : TextBlock
{
    private const string CountSuffixClass = "count-suffix";

    private readonly string _name;
    private readonly Run _suffix = new() { Classes = { CountSuffixClass } };
    private readonly string _trailingText;

    internal CountedLabel(string name, int count, string trailingText = "")
    {
        this._name = name;
        this._trailingText = trailingText;
        this.Inlines = new InlineCollection { new Run(name), this._suffix };
        if (trailingText.Length > 0)
        {
            this.Inlines.Add(new Run(trailingText));
        }

        this.VerticalAlignment = VerticalAlignment.Center;
        this.TextTrimming = TextTrimming.CharacterEllipsis;
        this.SetCount(count);
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    internal string Caption => this._name + this._suffix.Text + this._trailingText;

    internal void SetCount(int count)
    {
        var suffix = FormattableString.Invariant($" ({count})");
        if (this._suffix.Text != suffix)
        {
            this._suffix.Text = suffix;
            AutomationProperties.SetName(this, this.Caption);
        }
    }
}