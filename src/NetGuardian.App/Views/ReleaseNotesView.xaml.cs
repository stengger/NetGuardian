using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace NetGuardian.App.Views;

/// <summary>纯本地安全 Markdown 更新说明渲染器（FlowDocument），支持标题、列表、粗体、行内代码与安全链接，不加载远程图片或 HTML。</summary>
public partial class ReleaseNotesView : UserControl
{
    private static readonly Regex HeadingRegex = new(@"^(#{1,3})\s+(.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex BulletRegex = new(@"^[-*+]\s+(.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex NumberedRegex = new(@"^\d+\.\s+(.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex InlineTokenRegex = new(
        @"(?<bold>\*\*(?<boldText>.+?)\*\*)|(?<code>`(?<codeText>[^`]+)`)|(?<link>\[(?<linkText>[^\]]+)\]\((?<linkUrl>https://[^\s)]+)\))",
        RegexOptions.CultureInvariant);

    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Courier New");

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(ReleaseNotesView),
        new PropertyMetadata(string.Empty, (d, _) => ((ReleaseNotesView)d).RenderMarkdown()));

    public static readonly DependencyProperty IsInlineModeProperty = DependencyProperty.Register(
        nameof(IsInlineMode), typeof(bool), typeof(ReleaseNotesView),
        new PropertyMetadata(false, (d, _) => ((ReleaseNotesView)d).ApplyScrollMode()));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsInlineMode
    {
        get => (bool)GetValue(IsInlineModeProperty);
        set => SetValue(IsInlineModeProperty, value);
    }

    public FlowDocument? Document => DocumentViewer.Document;

    public ReleaseNotesView()
    {
        InitializeComponent();
        ApplyScrollMode();
        RenderMarkdown();
    }

    public string GetPlainText()
    {
        if (DocumentViewer.Document is null) return string.Empty;
        return new TextRange(DocumentViewer.Document.ContentStart, DocumentViewer.Document.ContentEnd).Text.Trim();
    }

    public void SelectAll() => DocumentViewer.Selection?.Select(DocumentViewer.Document.ContentStart, DocumentViewer.Document.ContentEnd);

    public string SelectedText => DocumentViewer.Selection?.Text ?? string.Empty;

    private void ApplyScrollMode()
    {
        if (DocumentViewer is null) return;
        DocumentViewer.VerticalScrollBarVisibility = IsInlineMode ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private void RenderMarkdown()
    {
        if (DocumentViewer is null) return;
        var source = Markdown ?? string.Empty;
        FlowDocument doc;
        try
        {
            doc = BuildDocument(source);
        }
        catch
        {
            doc = BuildFallbackDocument(source);
        }

        DocumentViewer.Document = doc;
    }

    private FlowDocument BuildDocument(string markdown)
    {
        var doc = CreateBaseDocument();
        if (string.IsNullOrWhiteSpace(markdown)) return doc;

        using var reader = new StringReader(markdown);
        List? currentList = null;
        TextMarkerStyle? currentListStyle = null;
        var paragraphBuffer = new List<string>();

        void FlushParagraph()
        {
            if (paragraphBuffer.Count == 0) return;
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8), LineHeight = 22 };
            p.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
            AppendInlines(p.Inlines, string.Join(" ", paragraphBuffer));
            doc.Blocks.Add(p);
            paragraphBuffer.Clear();
        }

        void CloseList()
        {
            if (currentList is not null)
            {
                doc.Blocks.Add(currentList);
                currentList = null;
                currentListStyle = null;
            }
        }

        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                FlushParagraph();
                CloseList();
                continue;
            }

            var heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                FlushParagraph();
                CloseList();
                var level = heading.Groups[1].Value.Length;
                var p = new Paragraph
                {
                    FontWeight = FontWeights.SemiBold,
                    FontSize = level switch { 1 => 18, 2 => 15, _ => 13.5 },
                    Margin = level == 1
                        ? new Thickness(0, 0, 0, 10)
                        : new Thickness(0, doc.Blocks.Count > 0 ? 12 : 0, 0, 6),
                    LineHeight = level == 1 ? 26 : 22
                };
                p.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
                AppendInlines(p.Inlines, heading.Groups[2].Value.Trim());
                doc.Blocks.Add(p);
                continue;
            }

            var bullet = BulletRegex.Match(line);
            var numbered = !bullet.Success ? NumberedRegex.Match(line) : Match.Empty;
            if (bullet.Success || numbered.Success)
            {
                FlushParagraph();
                var targetStyle = bullet.Success ? TextMarkerStyle.Disc : TextMarkerStyle.Decimal;
                if (currentList is null || currentListStyle != targetStyle)
                {
                    CloseList();
                    currentList = new List
                    {
                        MarkerStyle = targetStyle,
                        Margin = new Thickness(0, 0, 0, 8),
                        Padding = new Thickness(20, 0, 0, 0)
                    };
                    currentListStyle = targetStyle;
                }

                var itemPara = new Paragraph { Margin = new Thickness(0, 0, 0, 5), LineHeight = 21 };
                itemPara.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
                AppendInlines(itemPara.Inlines, (bullet.Success ? bullet.Groups[1].Value : numbered.Groups[1].Value).Trim());
                currentList.ListItems.Add(new ListItem(itemPara));
                continue;
            }

            CloseList();
            paragraphBuffer.Add(line);
        }

        FlushParagraph();
        CloseList();
        return doc;
    }

    private FlowDocument BuildFallbackDocument(string raw)
    {
        var doc = CreateBaseDocument();
        var p = new Paragraph(new Run(raw)) { Margin = new Thickness(0), LineHeight = 21 };
        p.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
        doc.Blocks.Add(p);
        return doc;
    }

    private FlowDocument CreateBaseDocument()
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(2, 2, 8, 2),
            TextAlignment = TextAlignment.Left
        };
        doc.SetResourceReference(FlowDocument.FontFamilyProperty, "AppFontFamily");
        doc.SetResourceReference(FlowDocument.FontSizeProperty, "FontBody");
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "TextFillColorPrimaryBrush");
        return doc;
    }

    private static void AppendInlines(InlineCollection inlines, string text)
    {
        var lastIndex = 0;
        foreach (Match match in InlineTokenRegex.Matches(text))
        {
            if (match.Index > lastIndex)
            {
                inlines.Add(new Run(text[lastIndex..match.Index]));
            }

            if (match.Groups["bold"].Success)
            {
                var bold = new Bold(new Run(match.Groups["boldText"].Value));
                bold.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
                inlines.Add(bold);
            }
            else if (match.Groups["code"].Success)
            {
                var codeSpan = new Span(new Run(" " + match.Groups["codeText"].Value + " "))
                {
                    FontFamily = CodeFont,
                    FontSize = 12.5
                };
                codeSpan.SetResourceReference(TextElement.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                codeSpan.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
                inlines.Add(codeSpan);
            }
            else if (match.Groups["link"].Success)
            {
                var label = match.Groups["linkText"].Value;
                var url = match.Groups["linkUrl"].Value;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(uri.Host))
                {
                    var link = new Hyperlink(new Run(label)) { NavigateUri = uri };
                    link.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                    link.RequestNavigate += (_, e) =>
                    {
                        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                        catch { }
                        e.Handled = true;
                    };
                    inlines.Add(link);
                }
                else
                {
                    inlines.Add(new Run(label));
                }
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            inlines.Add(new Run(text[lastIndex..]));
        }
    }
}
