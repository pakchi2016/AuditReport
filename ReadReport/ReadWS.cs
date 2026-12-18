using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;

public sealed record SheetInfo(string Name, int SheetId, string EntryPath, string State);

public static class WorkbookReader
{
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelNs = "http://purl.oclc.org/ooxml/officeDocument/relationships";

    /// <summary>
    /// xl/workbook.xml と xl/_rels/workbook.xml.rels を突き合わせ、
    /// ワークシートのみを表示順で返す（グラフシート等は除外）。
    /// </summary>
    public static List<SheetInfo> GetWorksheets(ZipArchive archive, bool includeHidden = true)
    {
        // 1. xl/_rels/workbook.xml.rels から rId -> ワークシートXMLパス の辞書を作る
        Dictionary<string, string> worksheetTargets = LoadWorksheetTargets(archive);

        ZipArchiveEntry workbookEntry = archive.GetEntry("xl/workbook.xml") ?? throw new FileNotFoundException("ZIP内に xl/workbook.xml が見つからないわ。");

        var settings = new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        var result = new List<SheetInfo>();

        using Stream stream = workbookEntry.Open();
        using XmlReader reader = XmlReader.Create(stream, settings);

        // 2. xl/workbook.xml から <sheet name="..." sheetId="..." r:id="..." state="..."/> を順に読む
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "sheet") continue;

            string? name = reader.GetAttribute("name");
            string? relId = reader.GetAttribute("id", RelNs) ?? reader.GetAttribute("id", StrictRelNs);

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(relId)) continue;

            // グラフシートなど、worksheet 以外の r:id はここで自然に除外される
            if (!worksheetTargets.TryGetValue(relId, out string? entryPath)) continue;

            string state = reader.GetAttribute("state") ?? "visible";
            if (!includeHidden && !string.Equals(state, "visible", StringComparison.OrdinalIgnoreCase)) continue;

            int.TryParse(reader.GetAttribute("sheetId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sheetId);

            result.Add(new SheetInfo(name, sheetId, entryPath, state));
        }

        return result;
    }

    private static Dictionary<string, string> LoadWorksheetTargets(ZipArchive archive)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);

        ZipArchiveEntry relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels") ?? throw new FileNotFoundException("ZIP内に xl/_rels/workbook.xml.rels が見つからないわ。");

        var settings = new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        using Stream stream = relsEntry.Open();
        using XmlReader reader = XmlReader.Create(stream, settings);

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship") continue;

            string? targetMode = reader.GetAttribute("TargetMode");
            if (string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase)) continue;

            string? id = reader.GetAttribute("Id");
            string? type = reader.GetAttribute("Type");
            string? target = reader.GetAttribute("Target");

            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(type) || string.IsNullOrEmpty(target)) continue;

            // sharedStrings / styles / chartsheet などを弾き、worksheet だけ拾う
            if (!type.EndsWith("/worksheet", StringComparison.OrdinalIgnoreCase)) continue;

            targets[id] = NormalizeEntryPath(target);
        }

        return targets;
    }

    private static string NormalizeEntryPath(string target)
    {
        string normalized = target.Replace('\\', '/');

        // 絶対表記 (/xl/worksheets/sheet1.xml) と相対表記 (worksheets/sheet1.xml) の両方を揃える
        var baseUri = new Uri("https://dummy.local/xl/");
        Uri resolved = normalized.StartsWith('/') ? new Uri("https://dummy.local" + normalized) : new Uri(baseUri, normalized);

        return Uri.UnescapeDataString(resolved.AbsolutePath).TrimStart('/');
    }
}