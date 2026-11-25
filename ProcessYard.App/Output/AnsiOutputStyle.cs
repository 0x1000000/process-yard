using System.Text.RegularExpressions;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace ProcessYard.App.Output;

internal sealed partial class AnsiOutputStyle(IBrush defaultForeground)
{
    private static readonly IBrush[] Palette =
    [
        Brush("#000000"), Brush("#CD3131"), Brush("#0DBC79"), Brush("#E5E510"),
        Brush("#5796F2"), Brush("#BC3FBC"), Brush("#11A8CD"), Brush("#E5E5E5"),
        Brush("#666666"), Brush("#F14C4C"), Brush("#23D18B"), Brush("#F5F543"),
        Brush("#7AAEFF"), Brush("#D670D6"), Brush("#29B8DB"), Brush("#FFFFFF")
    ];

    private IBrush? _foreground;
    private IBrush? _background;
    private bool _bold;
    private bool _dim;
    private bool _italic;
    private bool _underlined;

    internal bool IsDefault => this._foreground is null && this._background is null &&
                               !this._bold && !this._dim && !this._italic && !this._underlined;

    internal static string Strip(string text) => TerminalSequence().Replace(text, "");

    internal static bool HasTerminalSequence(string text) => TerminalSequence().IsMatch(text);

    internal AnsiOutputStyle Copy() => (AnsiOutputStyle)this.MemberwiseClone();

    internal void Append(InlineCollection? inlines, string text)
    {
        var start = 0;
        foreach (Match match in TerminalSequence().Matches(text))
        {
            AddRun(start, match.Index);
            if (match.Groups["sgr"].Success)
            {
                this.Apply(match.Groups["sgr"].Value.Split(';'));
            }

            start = match.Index + match.Length;
        }

        AddRun(start, text.Length);

        void AddRun(int from, int to)
        {
            if (inlines is not null && from < to)
            {
                inlines.Add(
                    new Run(text[from..to])
                    {
                        Foreground = this.Foreground(),
                        Background = this._background,
                        FontWeight = this._bold ? FontWeight.Bold : FontWeight.Normal,
                        FontStyle = this._italic ? FontStyle.Italic : FontStyle.Normal,
                        TextDecorations = this._underlined ? TextDecorations.Underline : null
                    }
                );
            }
        }
    }

    private void Apply(string[] parameters)
    {
        for (var position = 0; position < parameters.Length; position++)
        {
            var parameter = parameters[position];
            if (parameter.Contains(':'))
            {
                var parts = parameter.Split(':');
                var color = parts switch
                {
                    [_, "5", var index] => ParseColor(["5", index]),
                    [_, "2", "" or "0", var red, var green, var blue] => ParseColor(["2", red, green, blue]),
                    [_, "2", var red, var green, var blue] => ParseColor(["2", red, green, blue]),
                    _ => null
                };
                this.SetColor(parts[0], color);
                continue;
            }

            if (!int.TryParse(parameter.Length == 0 ? "0" : parameter, out var code))
            {
                continue;
            }

            switch (code)
            {
                case 0:
                    this._foreground = this._background = null;
                    this._bold = this._dim = this._italic = this._underlined = false;
                    break;
                case 1:
                    this._bold = true;
                    break;
                case 2:
                    this._dim = true;
                    break;
                case 3:
                    this._italic = true;
                    break;
                case 4:
                    this._underlined = true;
                    break;
                case 22:
                    this._bold = this._dim = false;
                    break;
                case 23:
                    this._italic = false;
                    break;
                case 24:
                    this._underlined = false;
                    break;
                case >= 30 and <= 37:
                    this._foreground = Palette[code - 30];
                    break;
                case >= 40 and <= 47:
                    this._background = Palette[code - 40];
                    break;
                case >= 90 and <= 97:
                    this._foreground = Palette[code - 90 + 8];
                    break;
                case >= 100 and <= 107:
                    this._background = Palette[code - 100 + 8];
                    break;
                case 39:
                    this._foreground = null;
                    break;
                case 49:
                    this._background = null;
                    break;
                case 38:
                case 48:
                case 58:
                    var color = ReadExtendedColor(parameters, ref position);
                    if (color is null)
                    {
                        return;
                    }

                    this.SetColor(parameter, color);
                    break;
            }
        }

        static IBrush? ParseColor(string[] parameters)
        {
            var position = -1;
            return ReadExtendedColor(parameters, ref position);
        }
    }

    private IBrush Foreground()
    {
        const double dimOpacity = 0.65;
        var brush = this._foreground ?? defaultForeground;
        return this._dim && brush is ISolidColorBrush solid
            ? new SolidColorBrush(solid.Color, solid.Opacity * dimOpacity)
            : brush;
    }

    private void SetColor(string parameter, IBrush? color)
    {
        if (color is not null && int.TryParse(parameter, out var code))
        {
            switch (code)
            {
                case 38:
                    this._foreground = color;
                    break;
                case 48:
                    this._background = color;
                    break;
            }
        }
    }

    private static IBrush? ReadExtendedColor(string[] parameters, ref int position)
    {
        const int indexedColorMode = 5;
        const int rgbColorMode = 2;
        if (++position >= parameters.Length || !int.TryParse(parameters[position], out var mode))
        {
            return null;
        }

        if (mode == indexedColorMode && position + 1 < parameters.Length && byte.TryParse(parameters[++position], out var index))
        {
            return IndexedBrush(index);
        }

        if (mode == rgbColorMode && position + 3 < parameters.Length && byte.TryParse(parameters[++position], out var red) &&
            byte.TryParse(parameters[++position], out var green) && byte.TryParse(parameters[++position], out var blue))
        {
            return new SolidColorBrush(Color.FromRgb(red, green, blue));
        }

        return null;
    }

    private static IBrush IndexedBrush(byte index)
    {
        const int colorCubeStart = 16;
        const int grayscaleStart = 232;
        const int cubeSide = 6;
        if (index < colorCubeStart)
        {
            return Palette[index];
        }

        if (index >= grayscaleStart)
        {
            var gray = (byte)(8 + (index - grayscaleStart) * 10);
            return new SolidColorBrush(Color.FromRgb(gray, gray, gray));
        }

        var cubeIndex = index - colorCubeStart;
        return new SolidColorBrush(
            Color.FromRgb(
                Component(cubeIndex / (cubeSide * cubeSide)),
                Component(cubeIndex / cubeSide % cubeSide),
                Component(cubeIndex % cubeSide)
            )
        );

        static byte Component(int level) => level == 0 ? (byte)0 : (byte)(55 + level * 40);
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

    // SGR is rendered. Other CSI and terminal strings have no effect in the line-oriented console.
    [GeneratedRegex(
        @"\x1B(?:\[(?<sgr>[0-9:;]*)m|\[[0-?]*[ -/]*[@-~]|\][^\x1B\x07\r\n]*(?:\x07|\x1B\\)|[PX^_][^\x1B\r\n]*\x1B\\|[ -/]*[0-~])|\x07"
    )]
    private static partial Regex TerminalSequence();
}
