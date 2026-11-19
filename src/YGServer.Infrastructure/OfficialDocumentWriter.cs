using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace YGServer.Infrastructure;

public static class OfficialDocumentPolisher
{
    private static readonly Regex[] ProtectedPatterns =
    [
        new(@"(?:https?|ftp)://\S+"),
        new(@"[\w.+-]+@[\w-]+\.[\w.-]+"),
        new(@"[A-Za-z]{1,10}\s\d+:\d{2,}"),
        new(@"(?<!\d)\d{1,2}:\d{2}(?::\d{2})?(?!\d)"),
    ];

    public static string Polish(string text) => string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(PolishLine));

    private static string PolishLine(string line)
    {
        if (!line.Any(IsCjk)) return line;
        var spans = ProtectedPatterns.SelectMany(p => p.Matches(line).Select(m => (Start: m.Index, End: m.Index + m.Length)))
            .Where(s => s.End > s.Start).OrderBy(s => s.Start).ToList();
        var output = new StringBuilder();
        var cursor = 0;
        foreach (var span in spans)
        {
            if (span.Start < cursor) continue;
            output.Append(FixSegment(line[cursor..span.Start]));
            output.Append(line[span.Start..span.End]);
            cursor = span.End;
        }
        output.Append(FixSegment(line[cursor..]));
        return output.ToString();
    }

    private static string FixSegment(string segment)
    {
        if (segment.Length == 0) return segment;
        var s = segment.Replace("(", "（").Replace(")", "）").Replace(":", "：").Replace(";", "；").Replace("?", "？").Replace("!", "！");
        s = Regex.Replace(s, @"([\u4E00-\u9FFF]),", "$1，");
        s = Regex.Replace(s, @",([\u4E00-\u9FFF])", "，$1");
        s = Regex.Replace(s, @"([\u4E00-\u9FFF])\.(\s|$)", "$1。$2");
        s = Regex.Replace(s, @"\.{2,}", "……");
        s = Regex.Replace(s, @"。{2,}", "……");
        s = Regex.Replace(s, @"(?<!-)-{2,}(?!-)", "——");
        s = Regex.Replace(s, @"—(?!—)", "——");
        s = PairQuotes(s, ['"', '“', '”', '„', '‟', '「', '」'], '“', '”');
        s = PairQuotes(s, ['\'', '‘', '’', '‚'], '‘', '’');
        return NormalizeSpaces(s);
    }

    private static string PairQuotes(string text, char[] quoteChars, char open, char close)
    {
        if (!text.Any(quoteChars.Contains)) return text;
        var isOpen = true;
        var output = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (!quoteChars.Contains(ch)) { output.Append(ch); continue; }
            output.Append(isOpen ? open : close);
            isOpen = !isOpen;
        }
        return output.ToString();
    }

    private static string NormalizeSpaces(string text)
    {
        var output = new StringBuilder();
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (ch is not (' ' or '\u3000')) { output.Append(ch); continue; }
            var previous = output.Length > 0 ? output[^1] : (char?)null;
            char? next = null;
            for (var j = i + 1; j < chars.Length; j++)
                if (!char.IsWhiteSpace(chars[j])) { next = chars[j]; break; }
            var previousCjk = previous.HasValue && IsCjk(previous.Value);
            var nextCjk = next.HasValue && IsCjk(next.Value);
            if (previousCjk && nextCjk) continue;
            if (previous.HasValue && next.HasValue && previousCjk != nextCjk)
            {
                var other = previousCjk ? next : previous;
                if (other.HasValue && char.IsLetterOrDigit(other.Value) && (output.Length == 0 || output[^1] != ' ')) output.Append(' ');
            }
            else output.Append(ch);
        }
        return output.ToString();
    }

    private static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF' or >= '\uF900' and <= '\uFAFF';
}

public static class OfficialDocumentWriter
{
    public static void Write(string path, string title, string markdown)
    {
        markdown = OfficialDocumentPolisher.Polish(markdown);
        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body());

        var settings = main.AddNewPart<DocumentSettingsPart>();
        settings.Settings = new W.Settings(new W.EvenAndOddHeaders());
        settings.Settings.Save();
        var defaultFooter = main.AddNewPart<FooterPart>();
        defaultFooter.Footer = new W.Footer(FooterParagraph(W.JustificationValues.Right, rightChars: 100, right: 280));
        defaultFooter.Footer.Save();
        var evenFooter = main.AddNewPart<FooterPart>();
        evenFooter.Footer = new W.Footer(FooterParagraph(W.JustificationValues.Left, leftChars: 100, left: 280));
        evenFooter.Footer.Save();

        var body = main.Document.Body!;
        if (!string.IsNullOrWhiteSpace(title))
            body.Append(TitleParagraph(title.Trim()));
        AppendBody(markdown, body);
        body.Append(new W.SectionProperties(
            new W.FooterReference { Type = W.HeaderFooterValues.Default, Id = main.GetIdOfPart(defaultFooter) },
            new W.FooterReference { Type = W.HeaderFooterValues.Even, Id = main.GetIdOfPart(evenFooter) },
            new W.PageSize { Width = 11906U, Height = 16838U },
            new W.PageMargin { Top = 2098, Right = 1474U, Bottom = 1984, Left = 1588U, Header = 851U, Footer = 992U, Gutter = 0U }));
        main.Document.Save();
    }

    private static W.Paragraph TitleParagraph(string title) =>
        new(ParagraphProperties(indent: false, justification: W.JustificationValues.Center),
            new W.Run(RunProperties("宋体", 44, bold: true), Text(title)));

    private static void AppendBody(string markdown, W.Body body)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index].Trim();
            index++;
            if (line.Length == 0) continue;

            if (line.StartsWith('|') && TableCells(line).Count > 0)
            {
                var rows = new List<List<string>>();
                var current = line;
                while (current.StartsWith('|'))
                {
                    var cells = TableCells(current);
                    if (cells.Count == 0) break;
                    if (!IsTableSeparator(cells)) rows.Add(cells);
                    if (index >= lines.Length) { index++; break; }
                    current = lines[index].Trim();
                    index++;
                }
                if (rows.Count > 0) body.Append(OfficialTable(rows));
                continue;
            }

            if (BoldWrappedText(line) is { } bold)
            {
                body.Append(HeadingParagraph(bold));
                continue;
            }
            if (MarkdownHeading(line) is { } heading)
            {
                var (level, text) = heading;
                var font = level == 1 ? "黑体" : level == 2 ? "楷体_GB2312" : "仿宋_GB2312";
                body.Append(new W.Paragraph(ParagraphProperties(indent: false),
                    new W.Run(RunProperties(font, 32, level >= 3), Text(text))));
                continue;
            }
            if (IsBulletLine(line) || IsOrderedLine(line))
            {
                var text = IsBulletLine(line) ? StripMarker(line, bullet: true) : StripMarker(line, bullet: false);
                var item = new W.Paragraph(ParagraphProperties(indent: false, left: 640, hanging: 320));
                item.Append(Runs(text));
                body.Append(item);
                continue;
            }

            var paragraph = line;
            if (IsThematicBreak(paragraph)) continue;
            if (paragraph.StartsWith('>')) paragraph = paragraph[1..].TrimStart();
            var normal = new W.Paragraph(ParagraphProperties(indent: true));
            normal.Append(Runs(paragraph));
            body.Append(normal);
        }
        if (!body.Elements<W.Paragraph>().Any() && !body.Elements<W.Table>().Any()) body.Append(new W.Paragraph());
    }

    private static W.Paragraph HeadingParagraph(string text)
    {
        if (Regex.IsMatch(text, @"^[一二三四五六七八九十]+、"))
            return new W.Paragraph(ParagraphProperties(indent: false), new W.Run(RunProperties("黑体"), Text(text)));
        if (Regex.IsMatch(text, @"^（[一二三四五六七八九十]+）"))
            return new W.Paragraph(ParagraphProperties(indent: false), new W.Run(RunProperties("楷体_GB2312"), Text(text)));
        if (Regex.IsMatch(text, @"^\d+[.、]"))
            return new W.Paragraph(ParagraphProperties(indent: false), new W.Run(RunProperties("仿宋_GB2312", 32, bold: true), Text(text)));
        return new W.Paragraph(ParagraphProperties(indent: false), new W.Run(RunProperties("楷体_GB2312", 32, bold: true), Text(text)));
    }

    private static (int Level, string Text)? MarkdownHeading(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#') level++;
        if (level is < 1 or > 6 || level >= line.Length || line[level] != ' ') return null;
        var text = line[level..].Trim();
        return text.Length == 0 ? null : (level, text);
    }

    private static string? BoldWrappedText(string line)
    {
        var text = line.Trim();
        if (!text.StartsWith("**") || !text.EndsWith("**") || text.Length <= 4) return null;
        return text[2..^2].Trim();
    }

    private static bool IsBulletLine(string line) => Regex.IsMatch(line, @"^[-*+]\s+");
    private static bool IsOrderedLine(string line) => Regex.IsMatch(line, @"^\d+[.、]\s+");

    private static string StripMarker(string line, bool bullet)
    {
        var match = Regex.Match(line, bullet ? @"^[-*+]\s+" : @"^\d+[.、]\s+");
        return match.Success ? line[match.Length..] : line;
    }

    private static bool IsThematicBreak(string line)
    {
        var compact = line.Replace(" ", "");
        return compact.Length >= 3 && compact.All(c => c == '-');
    }

    private static List<string> TableCells(string line)
    {
        var text = line.Trim().Replace("\\|", "\uE003");
        if (!text.StartsWith('|') || !text.EndsWith('|')) return [];
        return text[1..^1].Split('|').Select(c => c.Trim().Replace("\uE003", "|")).ToList();
    }

    private static bool IsTableSeparator(IReadOnlyList<string> cells) =>
        cells.Count > 0 && cells.All(c => c.Replace(":", "").Length > 0 && c.Replace(":", "").All(ch => ch == '-'));

    private static W.Table OfficialTable(List<List<string>> rows)
    {
        var columns = Math.Max(1, rows.Max(r => r.Count));
        var width = 8844 / columns;
        var table = new W.Table(
            new W.TableProperties(
                new W.TableWidth { Width = (width * columns).ToString(), Type = W.TableWidthUnitValues.Dxa },
                new W.TableBorders(
                    Border("top"), Border("left"), Border("bottom"), Border("right"), Border("insideHorizontal"), Border("insideVertical")),
                new W.TableJustification { Val = W.TableRowAlignmentValues.Center }),
            new W.TableGrid(Enumerable.Range(0, columns).Select(_ => new W.GridColumn { Width = width.ToString() })));
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = new W.TableRow();
            if (rowIndex == 0) row.Append(new W.TableRowProperties(new W.TableHeader()));
            for (var column = 0; column < columns; column++)
            {
                var text = column < rows[rowIndex].Count ? rows[rowIndex][column] : "";
                var cellParagraph = new W.Paragraph(
                    new W.ParagraphProperties(
                        new W.SpacingBetweenLines { Line = "360", LineRule = W.LineSpacingRuleValues.Exact },
                        new W.Indentation { FirstLine = "0", FirstLineChars = 0 },
                        new W.Justification { Val = W.JustificationValues.Center }));
                cellParagraph.Append(Runs(text, font: rowIndex == 0 ? "黑体" : "仿宋_GB2312", size: 28, bold: rowIndex == 0));
                row.Append(new W.TableCell(
                    new W.TableCellProperties(new W.TableCellWidth { Width = width.ToString(), Type = W.TableWidthUnitValues.Dxa }, new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Center }),
                    cellParagraph));
            }
            table.Append(row);
        }
        return table;
    }

    private static W.BorderType Border(string name) => name switch
    {
        "top" => new W.TopBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
        "left" => new W.LeftBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
        "bottom" => new W.BottomBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
        "right" => new W.RightBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
        "insideHorizontal" => new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
        _ => new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4U, Space = 0U, Color = "000000" },
    };

    private static W.Paragraph FooterParagraph(W.JustificationValues justification, int? leftChars = null, int? left = null, int? rightChars = null, int? right = null)
    {
        var indentation = new W.Indentation
        {
            Left = left?.ToString(),
            Right = right?.ToString(),
        };
        if (leftChars.HasValue) indentation.LeftChars = leftChars.Value;
        if (rightChars.HasValue) indentation.RightChars = rightChars.Value;
        var properties = new W.ParagraphProperties(new W.Justification { Val = justification }, indentation);
        var runProperties = new W.RunProperties(new W.RunFonts { Ascii = "宋体", HighAnsi = "宋体", EastAsia = "宋体" }, new W.FontSize { Val = "28" });
        var paragraph = new W.Paragraph(properties);
        W.Run Run(OpenXmlElement content) => new((W.RunProperties)runProperties.CloneNode(true), content);
        paragraph.Append(
            Run(new W.Text("— ") { Space = SpaceProcessingModeValues.Preserve }),
            Run(new W.FieldChar { FieldCharType = W.FieldCharValues.Begin }),
            Run(new W.FieldCode(" PAGE ") { Space = SpaceProcessingModeValues.Preserve }),
            Run(new W.FieldChar { FieldCharType = W.FieldCharValues.End }),
            Run(new W.Text(" —") { Space = SpaceProcessingModeValues.Preserve }));
        return paragraph;
    }

    private static W.ParagraphProperties ParagraphProperties(bool indent, int line = 560, W.JustificationValues? justification = null, int left = 0, int hanging = 0)
    {
        var properties = new W.ParagraphProperties(new W.SpacingBetweenLines { Line = line.ToString(), LineRule = W.LineSpacingRuleValues.Exact });
        if (left > 0 || hanging > 0)
            properties.Append(new W.Indentation { Left = left.ToString(), Hanging = hanging.ToString(), FirstLine = "0", FirstLineChars = 0 });
        else if (indent) properties.Append(new W.Indentation { FirstLine = "640", FirstLineChars = 200 });
        properties.Append(new W.Justification { Val = justification ?? W.JustificationValues.Both });
        return properties;
    }

    private static W.RunProperties RunProperties(string font, int size = 32, bool bold = false)
    {
        var properties = new W.RunProperties(
            new W.RunFonts { Ascii = font, HighAnsi = font, EastAsia = font },
            new W.FontSize { Val = size.ToString() },
            new W.FontSizeComplexScript { Val = size.ToString() });
        if (bold) properties.Append(new W.Bold(), new W.BoldComplexScript());
        return properties;
    }

    private static IEnumerable<W.Run> Runs(string text, string font = "仿宋_GB2312", int size = 32, bool bold = false)
    {
        var rest = text;
        while (true)
        {
            var open = rest.IndexOf("**", StringComparison.Ordinal);
            if (open < 0) break;
            var before = rest[..open];
            if (before.Length > 0) yield return new W.Run(RunProperties(font, size, bold), Text(before));
            var afterOpen = rest[(open + 2)..];
            var close = afterOpen.IndexOf("**", StringComparison.Ordinal);
            if (close < 0)
            {
                rest = afterOpen;
                break;
            }
            var inner = afterOpen[..close];
            if (inner.Length > 0) yield return new W.Run(RunProperties(font, size, true), Text(inner));
            rest = afterOpen[(close + 2)..];
        }
        if (rest.Length > 0) yield return new W.Run(RunProperties(font, size, bold), Text(rest));
    }

    private static W.Text Text(string value) => new(value) { Space = SpaceProcessingModeValues.Preserve };
}
