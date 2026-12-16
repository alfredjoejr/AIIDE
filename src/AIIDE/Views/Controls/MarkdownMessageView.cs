using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace AIIDE.Views.Controls;

public sealed class MarkdownMessageView : Grid
{
    public static readonly DependencyProperty MarkdownTextProperty = DependencyProperty.Register(
        nameof(MarkdownText),
        typeof(string),
        typeof(MarkdownMessageView),
        new PropertyMetadata(string.Empty, OnMarkdownTextChanged));

    private static readonly SolidColorBrush TextPrimaryBrush = new(Color.FromArgb(255, 212, 212, 212));
    private static readonly SolidColorBrush HeadingBrush = new(Color.FromArgb(255, 240, 240, 240));
    private static readonly SolidColorBrush MutedBrush = new(Color.FromArgb(255, 157, 157, 157));
    private static readonly SolidColorBrush InlineCodeBrush = new(Color.FromArgb(255, 206, 145, 120));
    private static readonly SolidColorBrush LinkBrush = new(Color.FromArgb(255, 55, 148, 255));
    private static readonly SolidColorBrush CodeBlockBgBrush = new(Color.FromArgb(255, 22, 22, 22));
    private static readonly SolidColorBrush CodeHeaderBgBrush = new(Color.FromArgb(255, 34, 34, 38));
    private static readonly SolidColorBrush CodeBorderBrush = new(Color.FromArgb(255, 52, 52, 56));
    private static readonly SolidColorBrush DividerBrush = new(Color.FromArgb(255, 58, 58, 62));
    private static readonly SolidColorBrush QuoteBgBrush = new(Color.FromArgb(255, 30, 34, 40));
    private static readonly SolidColorBrush QuoteAccentBrush = new(Color.FromArgb(255, 55, 148, 255));
    private static readonly FontFamily CodeFont = new("Cascadia Code");

    private readonly StackPanel _blocksPanel = new() { Spacing = 8 };

    public MarkdownMessageView()
    {
        Children.Add(_blocksPanel);
    }

    public string MarkdownText
    {
        get => (string)GetValue(MarkdownTextProperty);
        set => SetValue(MarkdownTextProperty, value);
    }

    private static void OnMarkdownTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownMessageView view)
        {
            view.RebuildVisualTree();
        }
    }

    private void RebuildVisualTree()
    {
        _blocksPanel.Children.Clear();
        var blocks = MarkdownParser.Parse(MarkdownText);
        foreach (var block in blocks)
        {
            _blocksPanel.Children.Add(RenderBlock(block));
        }
    }

    private static UIElement RenderBlock(MarkdownBlock block)
    {
        return block switch
        {
            MarkdownHeadingBlock heading => RenderHeading(heading),
            MarkdownCodeBlock code => RenderCodeBlock(code),
            MarkdownThematicBreakBlock => new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(0, 2, 0, 2)
            },
            MarkdownQuoteBlock quote => new Border
            {
                Background = QuoteBgBrush,
                BorderBrush = QuoteAccentBrush,
                BorderThickness = new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(10, 6, 10, 6),
                Child = CreateRichTextBlock(quote.Inlines, fontSize: 13, TextPrimaryBrush)
            },
            MarkdownListBlock list => RenderList(list),
            MarkdownTableBlock table => RenderTable(table),
            MarkdownParagraphBlock paragraph => CreateRichTextBlock(paragraph.Inlines, fontSize: 13, TextPrimaryBrush),
            _ => new TextBlock()
        };
    }

    private static UIElement RenderHeading(MarkdownHeadingBlock heading)
    {
        var fontSize = heading.Level switch
        {
            1 => 18.0,
            2 => 16.0,
            3 => 14.5,
            _ => 13.5
        };
        var rtb = CreateRichTextBlock(heading.Inlines, fontSize, HeadingBrush, FontWeights.SemiBold);
        rtb.Margin = new Thickness(0, 2, 0, 0);
        return rtb;
    }

    private static UIElement RenderCodeBlock(MarkdownCodeBlock code)
    {
        var headerText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(code.Language) ? "code" : code.Language,
            FontSize = 11,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var copyBtn = new Button
        {
            Content = "Copy",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 0,
            MinHeight = 22,
            Background = new SolidColorBrush(Color.FromArgb(255, 45, 45, 48)),
            Foreground = TextPrimaryBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4)
        };
        var codeText = code.Code;
        copyBtn.Click += async (_, _) =>
        {
            var pkg = new DataPackage();
            pkg.SetText(codeText);
            Clipboard.SetContent(pkg);
            copyBtn.Content = "Copied";
            await Task.Delay(1400);
            copyBtn.Content = "Copy";
        };

        var headerGrid = new Grid
        {
            Background = CodeHeaderBgBrush,
            Padding = new Thickness(10, 4, 8, 4),
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            }
        };
        Grid.SetColumn(headerText, 0);
        Grid.SetColumn(copyBtn, 1);
        headerGrid.Children.Add(headerText);
        headerGrid.Children.Add(copyBtn);

        var codeBody = new TextBlock
        {
            Text = code.Code,
            FontFamily = CodeFont,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 220, 220)),
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap
        };

        var codeScroller = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(10, 8, 10, 8),
            Content = codeBody
        };

        var stack = new StackPanel();
        stack.Children.Add(headerGrid);
        stack.Children.Add(new Border { Height = 1, Background = CodeBorderBrush });
        stack.Children.Add(codeScroller);

        return new Border
        {
            Background = CodeBlockBgBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = stack
        };
    }

    private static UIElement RenderList(MarkdownListBlock list)
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var item in list.Items)
        {
            var row = new Grid
            {
                Margin = new Thickness(Math.Min(item.IndentLevel, 4) * 14, 0, 0, 0),
                ColumnSpacing = 6,
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                }
            };
            var marker = new TextBlock
            {
                Text = item.Marker,
                FontSize = 13,
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Top
            };
            var body = CreateRichTextBlock(item.Inlines, fontSize: 13, TextPrimaryBrush);
            Grid.SetColumn(marker, 0);
            Grid.SetColumn(body, 1);
            row.Children.Add(marker);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
    }

    private static UIElement RenderTable(MarkdownTableBlock table)
    {
        var grid = new Grid();
        for (var c = 0; c < table.Headers.Count; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < table.Headers.Count; c++)
        {
            var cell = new Border
            {
                Background = CodeHeaderBgBrush,
                BorderBrush = CodeBorderBrush,
                BorderThickness = new Thickness(0, 0, c < table.Headers.Count - 1 ? 1 : 0, 1),
                Padding = new Thickness(8, 5, 8, 5),
                Child = CreateRichTextBlock(table.Headers[c], fontSize: 12, HeadingBrush, FontWeights.SemiBold)
            };
            Grid.SetRow(cell, 0);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        for (var r = 0; r < table.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var rowCells = table.Rows[r];
            for (var c = 0; c < table.Headers.Count; c++)
            {
                var inlines = c < rowCells.Count ? rowCells[c] : [];
                var cell = new Border
                {
                    BorderBrush = CodeBorderBrush,
                    BorderThickness = new Thickness(0, 0, c < table.Headers.Count - 1 ? 1 : 0, r < table.Rows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(8, 5, 8, 5),
                    Child = CreateRichTextBlock(inlines, fontSize: 12, TextPrimaryBrush)
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            Background = CodeBlockBgBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = grid
        };
    }

    private static RichTextBlock CreateRichTextBlock(
        IReadOnlyList<MarkdownInline> inlines,
        double fontSize,
        Brush foreground,
        Windows.UI.Text.FontWeight? defaultWeight = null)
    {
        var rtb = new RichTextBlock
        {
            FontSize = fontSize,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            LineHeight = Math.Round(fontSize * 1.45)
        };
        if (defaultWeight.HasValue)
        {
            rtb.FontWeight = defaultWeight.Value;
        }

        var paragraph = new Paragraph();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case MarkdownTextInline text:
                {
                    var run = new Run { Text = text.Text };
                    if (text.Bold)
                    {
                        run.FontWeight = FontWeights.SemiBold;
                        run.Foreground = HeadingBrush;
                    }
                    if (text.Italic)
                    {
                        run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                    }
                    paragraph.Inlines.Add(run);
                    break;
                }
                case MarkdownCodeInline code:
                {
                    paragraph.Inlines.Add(new Run
                    {
                        Text = code.Code,
                        FontFamily = CodeFont,
                        Foreground = InlineCodeBrush
                    });
                    break;
                }
                case MarkdownLinkInline link:
                {
                    if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri))
                    {
                        var hl = new Hyperlink
                        {
                            NavigateUri = uri,
                            Foreground = LinkBrush
                        };
                        hl.Inlines.Add(new Run { Text = link.Label });
                        paragraph.Inlines.Add(hl);
                    }
                    else
                    {
                        paragraph.Inlines.Add(new Run { Text = link.Label, Foreground = LinkBrush });
                    }
                    break;
                }
            }
        }

        if (paragraph.Inlines.Count == 0)
        {
            paragraph.Inlines.Add(new Run { Text = string.Empty });
        }
        rtb.Blocks.Add(paragraph);
        return rtb;
    }
}
