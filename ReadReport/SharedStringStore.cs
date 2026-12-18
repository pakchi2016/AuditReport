using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

public sealed class SharedStringStore : IDisposable
{
    private static readonly Regex OoxmlEscapeRegex = new Regex(@"_x([0-9A-Fa-f]{4})_", RegexOptions.Compiled);

    private readonly FileStream _tempStream;
    private readonly List<long> _offsets = new List<long>();

    // 読み込み時に使い回すバッファ（シングルスレッド用途）
    private byte[] _byteReadBuf = new byte[4096];
    private char[] _charReadBuf = new char[4096];
    private bool _disposed;

    public int Count => _offsets.Count > 0 ? _offsets.Count - 1 : 0;

    public SharedStringStore(ZipArchive archive, string entryPath = "xl/sharedStrings.xml")
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"sst_{Guid.NewGuid():N}.bin");
        _tempStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536, FileOptions.DeleteOnClose);

        char[] charWriteBuf = ArrayPool<char>.Shared.Rent(8192);
        byte[] byteWriteBuf = ArrayPool<byte>.Shared.Rent(65536);

        try
        {
            ZipArchiveEntry? entry = archive.GetEntry(entryPath);
            if (entry != null) BuildIndex(entry, charWriteBuf, byteWriteBuf);
            else _offsets.Add(0);

            // RandomAccess.Read から全バイトが見えるようマネージドバッファをフラッシュ
            _tempStream.Flush();
        }
        catch
        {
            _tempStream.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(charWriteBuf);
            ArrayPool<byte>.Shared.Return(byteWriteBuf);
        }
    }

    private void BuildIndex(ZipArchiveEntry entry, char[] charWriteBuf, byte[] byteWriteBuf)
    {
        var nameTable = new NameTable();
        object sstName = nameTable.Add("sst");
        object siName = nameTable.Add("si");
        object tName = nameTable.Add("t");
        object rPhName = nameTable.Add("rPh");
        object rPrName = nameTable.Add("rPr");

        var settings = new XmlReaderSettings
        {
            NameTable = nameTable,
            IgnoreWhitespace = false, // <t> 内の空白を落とさないため false
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };

        Encoder utf8Encoder = Encoding.UTF8.GetEncoder();
        var sb = new StringBuilder(256);
        long currentOffset = 0;

        bool inSi = false;
        bool inText = false;
        int skipDepth = -1; // >= 0 の間は <rPh> や <rPr> の内側を読み飛ばす

        using Stream entryStream = entry.Open();
        using XmlReader reader = XmlReader.Create(entryStream, settings);

        while (reader.Read())
        {
            if (skipDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == skipDepth) skipDepth = -1;
                continue;
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    {
                        string localName = reader.LocalName;
                        if (!inSi)
                        {
                            if (ReferenceEquals(localName, siName))
                            {
                                sb.Clear();
                                if (reader.IsEmptyElement) WriteEntry(sb, charWriteBuf, byteWriteBuf, utf8Encoder, ref currentOffset);
                                else inSi = true;
                            }
                            else if (ReferenceEquals(localName, sstName))
                            {
                                string? uc = reader.GetAttribute("uniqueCount");
                                if (int.TryParse(uc, NumberStyles.Integer, CultureInfo.InvariantCulture, out int uniqueCount) && uniqueCount > 0) _offsets.Capacity = Math.Max(_offsets.Capacity, uniqueCount + 1);
                            }
                        }
                        else
                        {
                            if (ReferenceEquals(localName, tName))
                            {
                                if (!reader.IsEmptyElement) inText = true;
                            }
                            else if (ReferenceEquals(localName, rPhName) || ReferenceEquals(localName, rPrName))
                            {
                                if (!reader.IsEmptyElement) skipDepth = reader.Depth;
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
                        else if (inSi && ReferenceEquals(localName, siName))
                        {
                            WriteEntry(sb, charWriteBuf, byteWriteBuf, utf8Encoder, ref currentOffset);
                            inSi = false;
                        }
                        break;
                    }

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    if (inText) sb.Append(reader.Value);
                    break;
            }
        }

        // 末尾の番兵オフセット（i 番目の長さ = _offsets[i + 1] - _offsets[i]）
        _offsets.Add(currentOffset);
    }

    private void WriteEntry(StringBuilder sb, char[] charWriteBuf, byte[] byteWriteBuf, Encoder utf8Encoder, ref long currentOffset)
    {
        _offsets.Add(currentOffset);
        if (sb.Length == 0) return;

        if (sb.Length <= charWriteBuf.Length)
        {
            sb.CopyTo(0, charWriteBuf, 0, sb.Length);
            ReadOnlySpan<char> span = charWriteBuf.AsSpan(0, sb.Length);

            // "_x" を含まない通常ケースは string 化せずにそのまま UTF-8 へ落とす
            if (span.IndexOf("_x".AsSpan(), StringComparison.Ordinal) < 0)
            {
                WriteUtf8(span, byteWriteBuf, utf8Encoder, ref currentOffset);
                return;
            }

            string decoded = UnescapeOoxml(new string(span));
            WriteUtf8(decoded.AsSpan(), byteWriteBuf, utf8Encoder, ref currentOffset);
            return;
        }

        string raw = sb.ToString();
        string text = raw.Contains("_x", StringComparison.Ordinal) ? UnescapeOoxml(raw) : raw;
        WriteUtf8(text.AsSpan(), byteWriteBuf, utf8Encoder, ref currentOffset);
    }

    private void WriteUtf8(ReadOnlySpan<char> chars, byte[] byteWriteBuf, Encoder utf8Encoder, ref long currentOffset)
    {
        utf8Encoder.Reset();
        bool completed = false;

        while (!completed)
        {
            utf8Encoder.Convert(chars, byteWriteBuf, flush: true, out int charsUsed, out int bytesUsed, out completed);

            if (bytesUsed > 0)
            {
                _tempStream.Write(byteWriteBuf, 0, bytesUsed);
                currentOffset += bytesUsed;
            }

            chars = chars.Slice(charsUsed);
        }
    }

    // 単一パスの置換なので、_x005F_x000D_ は正しく _x000D_ へ戻る
    public static string UnescapeOoxml(string text) =>
        OoxmlEscapeRegex.Replace(text, static match =>
        {
            int code = int.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return ((char)code).ToString();
        });

    /// <summary>
    /// 戻り値の ReadOnlySpan は次に GetSpan を呼ぶまで有効よ（マルチスレッド非対応）。
    /// </summary>
    public ReadOnlySpan<char> GetSpan(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));

        long start = _offsets[index];
        int length = checked((int)(_offsets[index + 1] - start));
        if (length == 0) return ReadOnlySpan<char>.Empty;

        if (_byteReadBuf.Length < length) Array.Resize(ref _byteReadBuf, length);

        // _tempStream.SafeFileHandle は _tempStream が所有しているので using で囲まないこと
        int totalRead = 0;
        while (totalRead < length)
        {
            int read = RandomAccess.Read(
                _tempStream.SafeFileHandle,
                _byteReadBuf.AsSpan(totalRead, length - totalRead),
                start + totalRead);

            if (read == 0)
            {
                throw new EndOfStreamException("一時ファイルから期待したバイト数を読み込めなかったわ。");
            }
            totalRead += read;
        }

        int maxChars = Encoding.UTF8.GetMaxCharCount(length);
        if (_charReadBuf.Length < maxChars) Array.Resize(ref _charReadBuf, maxChars);

        int charsWritten = Encoding.UTF8.GetChars(_byteReadBuf.AsSpan(0, length), _charReadBuf);
        return _charReadBuf.AsSpan(0, charsWritten);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tempStream.Dispose(); // DeleteOnClose のため、ここで一時ファイルが自動削除される
    }
}