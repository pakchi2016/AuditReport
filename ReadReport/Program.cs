using System.IO.Compression;

class Program
{
    static void Main()
    {
        string path = @"D:\dev\projects\AuditReport\中学漢字学習_問題集.xlsx";
        string? parent = Directory.GetParent(path)?.FullName;
        string csvBaseName = Path.GetFileNameWithoutExtension(path);

        using var archive = ZipFile.OpenRead(path);
        using var sst = new SharedStringStore(archive);
        XlsxToCsvExporter.ExportAllSheetsToCsv(archive, sst, parent, csvBaseName);
    }
}