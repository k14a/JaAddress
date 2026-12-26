using System.IO.Compression;
using System.Text;

namespace JaAddress.Evaluation;

/// <summary>全件データの所在地。</summary>
/// <param name="Prefecture">国内所在地（都道府県）（10列目）。</param>
/// <param name="City">国内所在地（市区町村）（11列目）。郡名・政令指定都市の市名を含む。</param>
/// <param name="Street">国内所在地（丁目番地等）（12列目）。</param>
/// <param name="CityCode">都道府県コード＋市区町村コード（14・15列目、5桁）。</param>
internal sealed record HoujinAddress(string Prefecture, string City, string Street, string CityCode);

/// <summary>
/// 法人番号公表サイトの全件データ（Unicode 版、UTF-8、ヘッダなし、30列の CSV）から、閉鎖していない法人の国内所在地を読む。
/// zip のままでも、展開した CSV でもよい。
/// </summary>
internal static class HoujinCsvReader {
    private const int ColumnCount = 30;

    public static IEnumerable<HoujinAddress> Read(string path) {
        using var zip = path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ZipFile.OpenRead(path) : null;
        using var stream = zip is null
            ? File.OpenRead(path)
            : (zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"{path} に CSV がありません。")).Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 20);

        var fields = new List<string>(ColumnCount);
        var lineNumber = 0;
        while (reader.ReadLine() is { } line) {
            lineNumber++;
            // 引用符の中の改行に備えて、引用符が閉じるまで次の行をつなぐ
            while (!TrySplit(line, fields)) {
                line += "\n" + (reader.ReadLine() ?? throw new InvalidDataException($"{lineNumber} 行目：引用符が閉じていません。"));
            }
            if (fields.Count != ColumnCount) {
                throw new InvalidDataException($"{lineNumber} 行目：列の数が {fields.Count} です（{ColumnCount} のはず）。");
            }

            // 閉鎖した法人（19列目が閉鎖年月日）は、合併前の古い市区町村名が残っているため除く。国外の法人は市区町村コードがない
            if (fields[18].Length == 0 && fields[13].Length > 0 && fields[14].Length > 0) {
                yield return new HoujinAddress(fields[9], fields[10], fields[11], fields[13] + fields[14]);
            }
        }
    }

    // RFC 4180 の形。引用符の中の "" は " を表す。引用符が閉じていなければ false
    private static bool TrySplit(string line, List<string> fields) {
        fields.Clear();
        var sb = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++) {
            var c = line[i];
            if (c == '"') {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') {
                    sb.Append('"');
                    i++;
                } else {
                    inQuotes = !inQuotes;
                }
            } else if (c == ',' && !inQuotes) {
                fields.Add(sb.ToString());
                sb.Clear();
            } else {
                sb.Append(c);
            }
        }
        fields.Add(sb.ToString());
        return !inQuotes;
    }
}
