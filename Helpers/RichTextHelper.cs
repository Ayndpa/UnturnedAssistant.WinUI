using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;

namespace UnturnedAssistant.WinUI.Helpers;

public static class RichTextHelper
{
    private static readonly Regex TagSplitRegex = new(@"(<\/?[a-zA-Z0-9]+(?:=[^>]+)?>)", RegexOptions.Compiled);

    private sealed class StyleState
    {
        public Color? Color { get; init; }
        public bool IsBold { get; init; }
        public bool IsItalic { get; init; }
        public double? FontSize { get; init; }
        public string Tag { get; init; } = "root";
    }

    public static void SetRichText(TextBlock target, string? text)
    {
        target.Inlines.Clear();
        if (string.IsNullOrEmpty(text))
            return;

        var tokens = TagSplitRegex.Split(text);
        var stack = new Stack<StyleState>();
        stack.Push(new StyleState());

        foreach (var token in tokens)
        {
            if (string.IsNullOrEmpty(token)) continue;

            if (token.StartsWith('<') && token.EndsWith('>'))
            {
                if (token.StartsWith("</", StringComparison.Ordinal))
                {
                    var closeTag = token[2..^1].Trim().ToLowerInvariant();
                    if (stack.Count > 1 && stack.Any(s => s.Tag == closeTag))
                    {
                        while (stack.Count > 1)
                        {
                            var popped = stack.Pop();
                            if (popped.Tag == closeTag) break;
                        }
                    }
                    else
                    {
                        AddRun(target, token, stack.Peek());
                    }
                }
                else
                {
                    var inner = token[1..^1];
                    var eqIdx = inner.IndexOf('=');
                    var tagName = eqIdx >= 0 ? inner[..eqIdx].Trim().ToLowerInvariant() : inner.Trim().ToLowerInvariant();
                    var tagVal = eqIdx >= 0 ? inner[(eqIdx + 1)..].Trim().Trim('"', '\'') : string.Empty;

                    var cur = stack.Peek();
                    var next = tagName switch
                    {
                        "color" => new StyleState
                        {
                            Tag = "color",
                            Color = ParseColor(tagVal) ?? cur.Color,
                            IsBold = cur.IsBold,
                            IsItalic = cur.IsItalic,
                            FontSize = cur.FontSize,
                        },
                        "b" => new StyleState
                        {
                            Tag = "b",
                            Color = cur.Color,
                            IsBold = true,
                            IsItalic = cur.IsItalic,
                            FontSize = cur.FontSize,
                        },
                        "i" => new StyleState
                        {
                            Tag = "i",
                            Color = cur.Color,
                            IsBold = cur.IsBold,
                            IsItalic = true,
                            FontSize = cur.FontSize,
                        },
                        "size" => new StyleState
                        {
                            Tag = "size",
                            Color = cur.Color,
                            IsBold = cur.IsBold,
                            IsItalic = cur.IsItalic,
                            FontSize = double.TryParse(tagVal, out var sz) && sz is > 6 and < 48 ? sz : cur.FontSize,
                        },
                        _ => new StyleState
                        {
                            Tag = tagName,
                            Color = cur.Color,
                            IsBold = cur.IsBold,
                            IsItalic = cur.IsItalic,
                            FontSize = cur.FontSize,
                        },
                    };
                    stack.Push(next);
                }
            }
            else
            {
                AddRun(target, token, stack.Peek());
            }
        }
    }

    private static void AddRun(TextBlock target, string text, StyleState style)
    {
        var run = new Run { Text = text };
        if (style.Color is Color c) run.Foreground = new SolidColorBrush(c);
        if (style.IsBold) run.FontWeight = FontWeights.Bold;
        if (style.IsItalic) run.FontStyle = FontStyle.Italic;
        if (style.FontSize is double sz) run.FontSize = sz;
        target.Inlines.Add(run);
    }

    private static Color? ParseColor(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        if (clean.StartsWith('#'))
        {
            var hex = clean[1..];
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, null, out var rgb))
            {
                return Color.FromArgb(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            }
            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, null, out var rgba))
            {
                return Color.FromArgb((byte)(rgba & 0xFF), (byte)((rgba >> 24) & 0xFF), (byte)((rgba >> 16) & 0xFF), (byte)((rgba >> 8) & 0xFF));
            }
        }

        return clean.ToLowerInvariant() switch
        {
            "red" => Color.FromArgb(255, 0xE7, 0x4C, 0x3C),
            "green" => Color.FromArgb(255, 0x2E, 0xCC, 0x71),
            "blue" => Color.FromArgb(255, 0x34, 0x98, 0xDB),
            "yellow" => Color.FromArgb(255, 0xF1, 0xC4, 0x0F),
            "orange" => Color.FromArgb(255, 0xE6, 0x7E, 0x22),
            "purple" => Color.FromArgb(255, 0x9B, 0x59, 0xB6),
            "cyan" => Color.FromArgb(255, 0x1A, 0xBC, 0x9C),
            "white" => Color.FromArgb(255, 0xFF, 0xFF, 0xFF),
            "gray" or "grey" => Color.FromArgb(255, 0x95, 0xA5, 0xA6),
            _ => null,
        };
    }
}
