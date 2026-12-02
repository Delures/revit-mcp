using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace RevitMCP.Localization
{
    /// <summary>
    /// Lightweight zero-dependency Markdown renderer for WPF TextBlock.
    /// Supports headings (###), bullet lists (- / *), **bold**, and `inline code`.
    /// </summary>
    public static class MarkdownText
    {
        private static readonly Brush HeadingBrush = CreateFrozenBrush(0x9C, 0xDC, 0xFE);
        private static readonly Brush BulletBrush = CreateFrozenBrush(0x4E, 0xC9, 0xB0);
        private static readonly Brush BoldBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);
        private static readonly Brush CodeForegroundBrush = CreateFrozenBrush(0x9C, 0xDC, 0xFE);
        private static readonly Brush CodeBackgroundBrush = CreateFrozenBrush(0x2D, 0x2D, 0x30);
        private static readonly FontFamily CodeFont = new FontFamily("Consolas");

        public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
            "Text",
            typeof(string),
            typeof(MarkdownText),
            new PropertyMetadata(string.Empty, OnTextChanged));

        public static string GetText(DependencyObject obj) => (string)obj.GetValue(TextProperty);
        public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is TextBlock textBlock))
                return;

            Render(textBlock, e.NewValue as string);
        }

        private static void Render(TextBlock textBlock, string? markdown)
        {
            textBlock.Inlines.Clear();
            if (string.IsNullOrWhiteSpace(markdown))
                return;

            string[] rawLines = markdown!.Replace("\r\n", "\n").Split('\n');
            int start = 0;
            int end = rawLines.Length - 1;
            while (start <= end && string.IsNullOrWhiteSpace(rawLines[start])) start++;
            while (end >= start && string.IsNullOrWhiteSpace(rawLines[end])) end--;

            bool firstOutput = true;
            for (int i = start; i <= end; i++)
            {
                string line = rawLines[i].TrimEnd();
                if (string.IsNullOrWhiteSpace(line))
                {
                    if (!firstOutput)
                    {
                        textBlock.Inlines.Add(new LineBreak());
                    }
                    continue;
                }

                if (!firstOutput)
                {
                    textBlock.Inlines.Add(new LineBreak());
                }
                firstOutput = false;

                string trimmed = line.TrimStart();

                if (trimmed.StartsWith("### ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("## ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    int spaceIdx = trimmed.IndexOf(' ');
                    string heading = trimmed.Substring(spaceIdx + 1).Trim();
                    textBlock.Inlines.Add(new Run(heading)
                    {
                        FontWeight = FontWeights.SemiBold,
                        Foreground = HeadingBrush
                    });
                    continue;
                }

                if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("* ", StringComparison.Ordinal))
                {
                    textBlock.Inlines.Add(new Run("•  ")
                    {
                        FontWeight = FontWeights.Bold,
                        Foreground = BulletBrush
                    });
                    AppendInlineRuns(textBlock.Inlines, trimmed.Substring(2));
                    continue;
                }

                AppendInlineRuns(textBlock.Inlines, trimmed);
            }
        }

        private static void AppendInlineRuns(InlineCollection inlines, string text)
        {
            int pos = 0;
            while (pos < text.Length)
            {
                int nextBold = text.IndexOf("**", pos, StringComparison.Ordinal);
                int nextCode = text.IndexOf('`', pos);

                int nextToken = -1;
                bool isBold = false;

                if (nextBold >= 0 && (nextCode < 0 || nextBold < nextCode))
                {
                    nextToken = nextBold;
                    isBold = true;
                }
                else if (nextCode >= 0)
                {
                    nextToken = nextCode;
                    isBold = false;
                }

                if (nextToken < 0)
                {
                    inlines.Add(new Run(text.Substring(pos)));
                    break;
                }

                if (nextToken > pos)
                {
                    inlines.Add(new Run(text.Substring(pos, nextToken - pos)));
                }

                if (isBold)
                {
                    int close = text.IndexOf("**", nextToken + 2, StringComparison.Ordinal);
                    if (close > nextToken + 2)
                    {
                        string inner = text.Substring(nextToken + 2, close - (nextToken + 2));
                        var bold = new Bold { Foreground = BoldBrush };
                        AppendInlineRuns(bold.Inlines, inner);
                        inlines.Add(bold);
                        pos = close + 2;
                    }
                    else
                    {
                        inlines.Add(new Run("**"));
                        pos = nextToken + 2;
                    }
                }
                else
                {
                    int close = text.IndexOf('`', nextToken + 1);
                    if (close > nextToken + 1)
                    {
                        string code = text.Substring(nextToken + 1, close - (nextToken + 1));
                        inlines.Add(new Run(" " + code + " ")
                        {
                            FontFamily = CodeFont,
                            Foreground = CodeForegroundBrush,
                            Background = CodeBackgroundBrush
                        });
                        pos = close + 1;
                    }
                    else
                    {
                        inlines.Add(new Run("`"));
                        pos = nextToken + 1;
                    }
                }
            }
        }

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
