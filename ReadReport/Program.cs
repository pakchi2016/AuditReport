using System.IO.Compression;

class Program
{
    static void Main()
    {
        string path = @"D:\dev\projects\AuditReport\ReadReport\sample.xlsx";
        string? parent = Directory.GetParent(path)?.FullName;
        string csvBaseName = Path.GetFileNameWithoutExtension(path);

        using var archive = ZipFile.OpenRead(path);
        using var sst = new SharedStringStore(archive);
        foreach(ZipArchiveEntry entry in archive.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet")))
        {
            XlsxToCsvExporter.ExportSheetToCsv(entry, sst, Path.Combine(parent, $"{csvBaseName}_{entry.Name}.csv"));
        }

    }
}