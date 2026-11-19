using System.IO.Compression;
using System.Text;

namespace YGServer.Infrastructure;

/// <summary>
/// 零依赖 PPTX 生成器：手写 OOXML 并打包成 zip（思路同 YaoGuang 的 OfficeDocumentWriter）。
/// 不引 OpenXML 模板依赖，产出可被 PowerPoint / python-pptx / LibreOffice 打开。
/// 版式固定 16:9（12192000 × 6858000 EMU）。
/// </summary>
public static class PptxWriter
{
    private const long SlideCx = 12192000L, SlideCy = 6858000L;

    public static void Write(string path, string markdown, string deckTitle)
    {
        var slides = Split(markdown, deckTitle);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        void Part(string name, string content)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(content);
        }

        var n = slides.Count;
        Part("[Content_Types].xml", ContentTypes(n));
        Part("_rels/.rels", RootRels());
        Part("docProps/core.xml", CoreProps(deckTitle));
        Part("docProps/app.xml", AppProps(deckTitle, n));
        Part("ppt/presentation.xml", PresentationXml(n));
        Part("ppt/_rels/presentation.xml.rels", PresentationRels(n));
        Part("ppt/theme/theme1.xml", ThemeXml());
        Part("ppt/slideMasters/slideMaster1.xml", SlideMasterXml());
        Part("ppt/slideMasters/_rels/slideMaster1.xml.rels", SlideMasterRels());
        Part("ppt/slideLayouts/slideLayout1.xml", SlideLayoutXml());
        Part("ppt/slideLayouts/_rels/slideLayout1.xml.rels", SlideLayoutRels());
        for (var i = 0; i < n; i++)
        {
            Part($"ppt/slides/slide{i + 1}.xml", SlideXml(slides[i]));
            Part($"ppt/slides/_rels/slide{i + 1}.xml.rels", SlideRels());
        }
    }

    public sealed record Slide(string Title, List<string> Bullets);

    /// <summary>Markdown → 幻灯片：按二级标题切页；一级标题作为封面标题。</summary>
    public static List<Slide> Split(string markdown, string fallbackTitle)
    {
        var slides = new List<Slide>();
        var deckTitle = "";
        string? cur = null;
        var bullets = new List<string>();

        void Flush()
        {
            if (cur == null) return;
            slides.Add(new Slide(cur, bullets));
            cur = null; bullets = new List<string>();
        }

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var l = raw.TrimEnd();
            if (l.StartsWith("## ", StringComparison.Ordinal)) { Flush(); cur = l[3..].Trim(); continue; }
            if (l.StartsWith("# ", StringComparison.Ordinal)) { Flush(); deckTitle = l[2..].Trim(); continue; }
            if (cur == null) continue;
            var t = l.TrimStart();
            if (t.StartsWith("- ", StringComparison.Ordinal) || t.StartsWith("* ", StringComparison.Ordinal)) bullets.Add(t[2..].Trim());
            else if (t.Length > 0) bullets.Add(t);
        }
        Flush();

        if (slides.Count == 0)
        {
            // 没有二级标题：整篇作为一页，标题取一级标题或文件名
            var body = markdown.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.TrimStart().TrimStart('-', '*').Trim()).Where(l => l.Length > 0).Take(12).ToList();
            slides.Add(new Slide(deckTitle.Length > 0 ? deckTitle : fallbackTitle, body));
            return slides;
        }
        if (deckTitle.Length > 0)
            slides.Insert(0, new Slide(deckTitle, new List<string>()));
        return slides;
    }

    // ===== XML 构件 =====

    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string ContentTypes(int n)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.Append("<Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/>");
        sb.Append("<Override PartName=\"/ppt/slideMasters/slideMaster1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml\"/>");
        sb.Append("<Override PartName=\"/ppt/slideLayouts/slideLayout1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml\"/>");
        sb.Append("<Override PartName=\"/ppt/theme/theme1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.theme+xml\"/>");
        for (var i = 1; i <= n; i++)
            sb.Append($"<Override PartName=\"/ppt/slides/slide{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
        sb.Append("<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
        sb.Append("<Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/>");
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string RootRels() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/>"
        + "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>"
        + "<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/>"
        + "</Relationships>";

    private static string CoreProps(string title) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>" + Esc(title) + "</dc:title><dc:creator>YGServer</dc:creator></cp:coreProperties>";

    private static string AppProps(string title, int n) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\"><Application>YGServer</Application><Slides>" + n + "</Slides><TitlesOfParts><vt:vector xmlns:vt=\"http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes\" size=\"1\" baseType=\"lpstr\"><vt:lpstr>" + Esc(title) + "</vt:lpstr></vt:vector></TitlesOfParts></Properties>";

    private static string PresentationXml(int n)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<p:presentation xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" saveSubsetFonts=\"1\">");
        sb.Append("<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst><p:sldIdLst>");
        for (var i = 1; i <= n; i++) sb.Append($"<p:sldId id=\"{255 + i}\" r:id=\"rId{1 + i}\"/>");
        sb.Append("</p:sldIdLst>");
        sb.Append($"<p:sldSz cx=\"{SlideCx}\" cy=\"{SlideCy}\" type=\"screen16x9\"/>");
        sb.Append("<p:notesSz cx=\"6858000\" cy=\"9144000\"/>");
        sb.Append("</p:presentation>");
        return sb.ToString();
    }

    private static string PresentationRels(int n)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        sb.Append("<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"slideMasters/slideMaster1.xml\"/>");
        for (var i = 1; i <= n; i++)
            sb.Append($"<Relationship Id=\"rId{1 + i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide{i}.xml\"/>");
        sb.Append($"<Relationship Id=\"rId{2 + n}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"theme/theme1.xml\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string ThemeXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"YGServer\"><a:themeElements>"
        + "<a:clrScheme name=\"YG\"><a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>"
        + "<a:dk2><a:srgbClr val=\"1F2937\"/></a:dk2><a:lt2><a:srgbClr val=\"F3F4F6\"/></a:lt2>"
        + "<a:accent1><a:srgbClr val=\"C21F30\"/></a:accent1><a:accent2><a:srgbClr val=\"1F2937\"/></a:accent2><a:accent3><a:srgbClr val=\"4B5563\"/></a:accent3>"
        + "<a:accent4><a:srgbClr val=\"6B7280\"/></a:accent4><a:accent5><a:srgbClr val=\"0F766E\"/></a:accent5><a:accent6><a:srgbClr val=\"B45309\"/></a:accent6>"
        + "<a:hlink><a:srgbClr val=\"0563C1\"/></a:hlink><a:folHlink><a:srgbClr val=\"954F72\"/></a:folHlink></a:clrScheme>"
        + "<a:fontScheme name=\"YG\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"Microsoft YaHei\"/><a:cs typeface=\"\"/></a:majorFont>"
        + "<a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"Microsoft YaHei\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme>"
        + "<a:fmtScheme name=\"YG\"><a:fillStyleLst>"
        + "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>"
        + "</a:fillStyleLst><a:lnStyleLst>"
        + "<a:ln w=\"6350\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:prstDash val=\"solid\"/></a:ln>"
        + "<a:ln w=\"12700\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:prstDash val=\"solid\"/></a:ln>"
        + "<a:ln w=\"19050\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:prstDash val=\"solid\"/></a:ln>"
        + "</a:lnStyleLst><a:effectStyleLst>"
        + "<a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle>"
        + "</a:effectStyleLst><a:bgFillStyleLst>"
        + "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>"
        + "</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>";

    private static string SlideMasterXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><p:sldMaster xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">"
        + "<p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val=\"FFFFFF\"/></a:solidFill><a:effectLst/></p:bgPr></p:bg><p:spTree>"
        + "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>"
        + "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>"
        + "</p:spTree></p:cSld>"
        + "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>"
        + "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>"
        + "</p:sldMaster>";

    private static string SlideMasterRels() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>"
        + "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme\" Target=\"../theme/theme1.xml\"/>"
        + "</Relationships>";

    private static string SlideLayoutXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><p:sldLayout xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" type=\"blank\" preserve=\"1\">"
        + "<p:cSld name=\"空白\"><p:spTree>"
        + "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>"
        + "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>"
        + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";

    private static string SlideLayoutRels() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/>"
        + "</Relationships>";

    private static string SlideRels() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>"
        + "</Relationships>";

    private static string SlideXml(Slide s)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><p:sld xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld><p:spTree>");
        sb.Append("<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>");
        sb.Append("<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>");

        // 标题
        sb.Append("<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"标题\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr>");
        sb.Append("<p:spPr><a:xfrm><a:off x=\"685800\" y=\"457200\"/><a:ext cx=\"10820400\" cy=\"1143000\"/></a:xfrm></p:spPr>");
        sb.Append("<p:txBody><a:bodyPr wrap=\"square\"/><a:lstStyle/><a:p><a:r><a:rPr lang=\"zh-CN\" altLang=\"en-US\" sz=\"3200\" b=\"1\"><a:solidFill><a:srgbClr val=\"1F2937\"/></a:solidFill><a:latin typeface=\"Calibri\"/><a:ea typeface=\"Microsoft YaHei\"/></a:rPr><a:t>" + Esc(s.Title) + "</a:t></a:r></a:p></p:txBody></p:sp>");

        // 正文
        if (s.Bullets.Count > 0)
        {
            sb.Append("<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"正文\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"body\" idx=\"1\"/></p:nvPr></p:nvSpPr>");
            sb.Append("<p:spPr><a:xfrm><a:off x=\"685800\" y=\"1828800\"/><a:ext cx=\"10820400\" cy=\"4114800\"/></a:xfrm></p:spPr>");
            sb.Append("<p:txBody><a:bodyPr wrap=\"square\"/><a:lstStyle/>");
            foreach (var b in s.Bullets.Take(14))
                sb.Append("<a:p><a:pPr marL=\"285750\" indent=\"-285750\"/><a:r><a:rPr lang=\"zh-CN\" altLang=\"en-US\" sz=\"1800\"><a:solidFill><a:srgbClr val=\"4B5563\"/></a:solidFill><a:latin typeface=\"Calibri\"/><a:ea typeface=\"Microsoft YaHei\"/></a:rPr><a:t>• " + Esc(b) + "</a:t></a:r></a:p>");
            sb.Append("</p:txBody></p:sp>");
        }

        sb.Append("</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>");
        return sb.ToString();
    }
}
