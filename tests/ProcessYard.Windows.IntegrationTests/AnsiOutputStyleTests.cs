using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ProcessYard.App;
using Xunit;
using AnsiOutputStyle = ProcessYard.App.Output.AnsiOutputStyle;

namespace ProcessYard.Windows.IntegrationTests;

internal static class AnsiOutputStyleTests
{
    internal static void KeepsUnicodeAndHidesTerminalControlsInDisplayAndCopy()
    {
        const string text = "\u001b[?25l\u001b[2;3;4;38:2::12:34:56m\u221a Building...\u001b[K\u001b[0m" +
                            "\u001b]8;;https://example.com\u001b\\ link\u001b]8;;\a\u001b[?25h";
        var output = new SelectableTextBlock();
        var inlines = Assert.IsType<InlineCollection>(output.Inlines);

        new AnsiOutputStyle(Brushes.White).Append(inlines, text);

        var runs = inlines.OfType<Run>().ToArray();
        Assert.Equal(["\u221a Building...", " link"], runs.Select(static run => run.Text));
        Assert.Equal(Color.FromRgb(12, 34, 56), Assert.IsAssignableFrom<ISolidColorBrush>(runs[0].Foreground).Color);
        Assert.Equal(0.65, runs[0].Foreground?.Opacity);
        Assert.Equal(FontStyle.Italic, runs[0].FontStyle);
        Assert.Same(TextDecorations.Underline, runs[0].TextDecorations);
        Assert.Same(Brushes.White, runs[1].Foreground);
        Assert.Equal("\u221a Building... link", AnsiOutputStyle.Strip(text));
    }

    internal static void RendersColorsAcrossLinesAndResetsToStreamDefaults()
    {
        const string firstLine = "\u001b[32;46;1mgreen";
        const string secondLine = "still green\u001b[0m default \u001b[38;2;255;128;0morange";
        var output = new SelectableTextBlock();
        var inlines = Assert.IsType<InlineCollection>(output.Inlines);
        var style = new AnsiOutputStyle(Brushes.White);

        style.Append(inlines, firstLine);
        inlines.Add(new LineBreak());
        style.Append(inlines, secondLine);

        var runs = inlines.OfType<Run>().ToArray();
        Assert.Equal(["green", "still green", " default ", "orange"], runs.Select(static run => run.Text));
        Assert.Equal(Color.Parse("#0DBC79"), Assert.IsAssignableFrom<ISolidColorBrush>(runs[0].Foreground).Color);
        Assert.Equal(Color.Parse("#11A8CD"), Assert.IsAssignableFrom<ISolidColorBrush>(runs[0].Background).Color);
        Assert.Equal(FontWeight.Bold, runs[0].FontWeight);
        Assert.Same(runs[0].Foreground, runs[1].Foreground);
        Assert.Same(runs[0].Background, runs[1].Background);
        Assert.Same(Brushes.White, runs[2].Foreground);
        Assert.Null(runs[2].Background);
        Assert.Equal(FontWeight.Normal, runs[2].FontWeight);
        Assert.Equal(Color.FromRgb(255, 128, 0), Assert.IsAssignableFrom<ISolidColorBrush>(runs[3].Foreground).Color);
        Assert.Equal("still green default orange", AnsiOutputStyle.Strip(secondLine));
    }
}
