using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

public static class XlsxToCsvExporter
{
    private enum CellType
    {
        Number, SharedString, InlineStr, FormulaStr, Boolean, Error, Date
    }

    public static void ExportAllSheetsToCsv(ZipArchive archive, SharedStringStore store, string outputPath, string csvBaseName)
    {
        List<SheetInfo> sheets = WorkbookReader.GetWorksheets(archive, false);
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        foreach (SheetInfo sheet in sheets)
        {
            ZipArchiveEntry? sheetEntry = archive.GetEntry(sheet.EntryPath);
            if (sheetEntry == null) continue;

            string safeName = SanitizeFileName(sheet.Name);

            string csvPath = Path.Combine(outputPath, $"{csvBaseName}_{safeName}.csv");

            using var writer = new StreamWriter(csvPath, append: false, utf8Bom, bufferSize: 65536)
            {
                NewLine = "\r\n"
            };

            // 前回の WriteSheet をそのまま呼び出すだけ
            WriteSheet(sheetEntry, store, writer);
        }
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }
        return new string(chars);
    }

    private static void WriteSheet(ZipArchiveEntry sheetEntry, SharedStringStore store, StreamWriter writer)
    {
        var nameTable = new NameTable();
        object rowName = nameTable.Add("row");
        object cName = nameTable.Add("c");
        object vName = nameTable.Add("v");
        object isName = nameTable.Add("is");
        object tName = nameTable.Add("t");
        object fName = nameTable.Add("f");
        object rPhName = nameTable.Add("rPh");
        object rPrName = nameTable.Add("rPr");

        var settings = new XmlReaderSettings
        {
            NameTable = nameTable,
            IgnoreWhitespace = false,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        var cellBuf = new StringBuilder(128);
        char[] scratchBuf = new char[4096];

        bool inRow = false;
        bool inCell = false;
        bool inValue = false;
        bool inInlineStr = false;
        bool inText = false;
        int skipDepth = -1;

        CellType cellType = CellType.Number;
        int currentRow = 0;
        int currentCol = -1;
        int lastRowWritten = 0;
        int lastColWritten = -1;

        using Stream entryStream = sheetEntry.Open();
        using XmlReader reader = XmlReader.Create(entryStream, settings);

        while (reader.Read())
        {
            if (skipDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == skipDepth)
                {
                    skipDepth = -1;
                }
                continue;
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    {
                        string localName = reader.LocalName;

                        if (ReferenceEquals(localName, rowName))
                        {
                            if (!reader.IsEmptyElement)
                            {
                                inRow = true;
                                currentCol = -1;

                                string? rAttr = reader.GetAttribute("r");
                                if (int.TryParse(rAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rNum)
                                    && rNum > 0)
                                {
                                    currentRow = rNum;
                                }
                                else
                                {
                                    currentRow++;
                                }
                            }
                        }
                        else if (inRow && ReferenceEquals(localName, cName))
                        {
                            int parsedCol = ParseColumnIndex(reader.GetAttribute("r"));
                            currentCol = parsedCol >= 0 ? parsedCol : currentCol + 1;
                            cellType = ParseCellType(reader.GetAttribute("t"));
                            cellBuf.Clear();

                            if (!reader.IsEmptyElement)
                            {
                                inCell = true;
                            }
                        }
                        else if (inCell)
                        {
                            if (ReferenceEquals(localName, vName))
                            {
                                if (cellType != CellType.InlineStr && !reader.IsEmptyElement)
                                {
                                    inValue = true;
                                }
                            }
                            else if (ReferenceEquals(localName, isName))
                            {
                                if (cellType == CellType.InlineStr && !reader.IsEmptyElement)
                                {
                                    inInlineStr = true;
                                }
                            }
                            else if (inInlineStr && ReferenceEquals(localName, tName))
                            {
                                if (!reader.IsEmptyElement)
                                {
                                    inText = true;
                                }
                            }
                            else if (ReferenceEquals(localName, fName)
                                || ReferenceEquals(localName, rPhName)
                                || ReferenceEquals(localName, rPrName))
                            {
                                if (!reader.IsEmptyElement)
                                {
                                    skipDepth = reader.Depth;
                                }
                            }
                        }
                        break;
                    }

                case XmlNodeType.EndElement:
                    {
                        string localName = reader.LocalName;

                        if (inText && ReferenceEquals(localName, tName))
                        {
                            inText = false;
                        }
                        else if (inInlineStr && ReferenceEquals(localName, isName))
                        {
                            inInlineStr = false;
                        }
                        else if (inValue && ReferenceEquals(localName, vName))
                        {
                            inValue = false;
                        }
                        else if (inCell && ReferenceEquals(localName, cName))
                        {
                            EmitCell(
                                writer, store, cellType, cellBuf, ref scratchBuf,
                                currentRow, currentCol, ref lastRowWritten, ref lastColWritten);

                            inCell = false;
                            inValue = false;
                            inInlineStr = false;
                            inText = false;
                        }
                        else if (inRow && ReferenceEquals(localName, rowName))
                        {
                            inRow = false;
                        }
                        break;
                    }

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    if (inValue || inText)
                    {
                        cellBuf.Append(reader.Value);
                    }
                    break;
            }
        }

        if (lastRowWritten > 0)
        {
            writer.WriteLine();
        }
    }

    private static void EmitCell(
        StreamWriter writer,
        SharedStringStore store,
        CellType cellType,
        StringBuilder cellBuf,
        ref char[] scratchBuf,
        int currentRow,
        int currentCol,
        ref int lastRowWritten,
        ref int lastColWritten)
    {
        if (cellBuf.Length == 0) return;

        switch (cellType)
        {
            case CellType.SharedString:
                {
                    if (TryParseInt(cellBuf, out int sstIndex))
                    {
                        ReadOnlySpan<char> value = store.GetSpan(sstIndex);
                        if (!value.IsEmpty)
                        {
                            WriteCell(writer, value, currentRow, currentCol, ref lastRowWritten, ref lastColWritten);
                        }
                    }
                    break;
                }

            case CellType.Boolean:
                {
                    ReadOnlySpan<char> raw = CopyToScratch(cellBuf, ref scratchBuf).Trim();
                    ReadOnlySpan<char> label = raw.SequenceEqual("1".AsSpan()) ? "TRUE".AsSpan()
                        : raw.SequenceEqual("0".AsSpan()) ? "FALSE".AsSpan()
                        : raw;

                    if (!label.IsEmpty)
                    {
                        WriteCell(writer, label, currentRow, currentCol, ref lastRowWritten, ref lastColWritten);
                    }
                    break;
                }

            case CellType.InlineStr:
            case CellType.FormulaStr:
                {
                    ReadOnlySpan<char> raw = CopyToScratch(cellBuf, ref scratchBuf);
                    ReadOnlySpan<char> value = raw.IndexOf("_x".AsSpan(), StringComparison.Ordinal) >= 0
                        ? SharedStringStore.UnescapeOoxml(new string(raw)).AsSpan()
                        : raw;

                    if (!value.IsEmpty)
                    {
                        WriteCell(writer, value, currentRow, currentCol, ref lastRowWritten, ref lastColWritten);
                    }
                    break;
                }

            default:
                {
                    ReadOnlySpan<char> value = CopyToScratch(cellBuf, ref scratchBuf);
                    WriteCell(writer, value, currentRow, currentCol, ref lastRowWritten, ref lastColWritten);
                    break;
                }
        }
    }

    private static void WriteCell(
        StreamWriter writer,
        ReadOnlySpan<char> value,
        int currentRow,
        int currentCol,
        ref int lastRowWritten,
        ref int lastColWritten)
    {
        if (currentRow != lastRowWritten)
        {
            int newLines = lastRowWritten == 0 ? currentRow - 1 : currentRow - lastRowWritten;
            for (int i = 0; i < newLines; i++)
            {
                writer.WriteLine();
            }
            lastRowWritten = currentRow;
            lastColWritten = -1;
        }

        int commas = currentCol - Math.Max(0, lastColWritten);
        for (int i = 0; i < commas; i++)
        {
            writer.Write(',');
        }
        lastColWritten = currentCol;

        WriteCsvField(writer, value);
    }

    private static void WriteCsvField(StreamWriter writer, ReadOnlySpan<char> value)
    {
        if (value.IndexOfAny(",\"\r\n".AsSpan()) < 0)
        {
            writer.Write(value);
            return;
        }

        writer.Write('"');
        while (true)
        {
            int quoteIdx = value.IndexOf('"');
            if (quoteIdx < 0)
            {
                writer.Write(value);
                break;
            }

            writer.Write(value.Slice(0, quoteIdx));
            writer.Write("\"\"");
            value = value.Slice(quoteIdx + 1);
        }
        writer.Write('"');
    }

    private static CellType ParseCellType(string? t) => t switch
    {
        "s" => CellType.SharedString,
        "inlineStr" => CellType.InlineStr,
        "str" => CellType.FormulaStr,
        "b" => CellType.Boolean,
        "e" => CellType.Error,
        "d" => CellType.Date,
        _ => CellType.Number
    };

    private static int ParseColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;

        int col = 0;
        bool hasLetter = false;
        foreach (char ch in cellRef)
        {
            if (ch >= 'A' && ch <= 'Z')
            {
                col = col * 26 + (ch - 'A' + 1);
                hasLetter = true;
            }
            else if (ch >= 'a' && ch <= 'z')
            {
                col = col * 26 + (ch - 'a' + 1);
                hasLetter = true;
            }
            else
            {
                break;
            }
        }
        return hasLetter ? col - 1 : -1;
    }

    private static bool TryParseInt(StringBuilder sb, out int value)
    {
        if (sb.Length <= 32)
        {
            Span<char> buf = stackalloc char[32];
            sb.CopyTo(0, buf, sb.Length);
            return int.TryParse(buf.Slice(0, sb.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        return int.TryParse(sb.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static ReadOnlySpan<char> CopyToScratch(StringBuilder sb, ref char[] scratch)
    {
        if (scratch.Length < sb.Length)
        {
            Array.Resize(ref scratch, sb.Length);
        }
        sb.CopyTo(0, scratch, 0, sb.Length);
        return scratch.AsSpan(0, sb.Length);
    }
}