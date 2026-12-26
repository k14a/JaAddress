using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using JaAddress.Core;
using JaAddress.Core.Options;
using JaAddress.Core.Services;
using JaAddress.Evaluation;
using Microsoft.Extensions.DependencyInjection;

// 使い方: dotnet run --project tools/JaAddress.Evaluation -c Release -- <全件データの zip か CSV> <住所データのフォルダ> <出力先フォルダ> [間引き]
if (args.Length is < 3 or > 4) {
    Console.Error.WriteLine("usage: JaAddress.Evaluation <00_zenkoku_all_YYYYMMDD.zip|.csv> <data-dir> <output-dir> [every-nth]");
    return 2;
}

var every = args.Length == 4 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 1;
var outDir = args[2];
Directory.CreateDirectory(outDir);

var services = new ServiceCollection();
services.AddLogging();
services.AddJaAddress(new JaAddressOptions { DataDirectory = args[1], FoldItaiji = true });
using var provider = services.BuildServiceProvider();
var service = provider.GetRequiredService<IAddressService>();
var options = new AddressParseOptions { SplitRemainder = true };

var sw = Stopwatch.StartNew();
var full = new Tally(keepComplete: every > 1);
var withCounty = new Tally();
var noCounty = new Tally();

await Parallel.ForEachAsync(
    HoujinCsvReader.Read(args[0]).Where((_, i) => i % every == 0),
    async (address, ct) => {
        await Evaluate(full, address, address.City, ct);

        // 郡に属する町村は、郡名を省いた表記でも解析する（正解は元の市区町村コード）
        var county = address.City.IndexOf('郡', 1);
        if (county > 0 && address.City[^1] is '町' or '村' && county < address.City.Length - 2) {
            await Evaluate(withCounty, address, address.City, ct);
            await Evaluate(noCounty, address, address.City[(county + 1)..], ct);
        }
    });

async Task Evaluate(Tally tally, HoujinAddress address, string city, CancellationToken ct) {
    var input = address.Prefecture + city + address.Street;
    var result = await service.ParseAsync(input, options, ct);
    // JaAddress の市区町村コードは検査数字を含む 6 桁、法人番号のデータは含まない 5 桁
    var code = result is null ? null : (result.City.Code / 10).ToString("D5", CultureInfo.InvariantCulture);
    var outcome =
        result is null ? Outcome.CityNotFound :
        code != address.CityCode ? Outcome.WrongCity :
        result.Town is null ? Outcome.TownNotFound :
        result.Block is null && address.Street.Any(char.IsDigit) ? Outcome.BlockNotFound :
        Outcome.Complete;
    tally.Add(outcome, address.Prefecture, [input, address.CityCode, result?.City.Name ?? "", result?.Town?.Name ?? "", result?.Koaza ?? "", result?.Street ?? "", result?.Block ?? "", result?.Remainder ?? ""]);
}

var report = new StringBuilder();
string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
string Pct(long n, long d) => d == 0 ? "-" : (100.0 * n / d).ToString("0.00", CultureInfo.InvariantCulture) + "%";

(string Name, string File, Tally Tally)[] targets = [("全件", "full", full), ("郡に属する町村", "with-county", withCounty), ("郡に属する町村（郡名を省いて入力）", "no-county", noCounty)];

report.AppendLine("## 結果").AppendLine();
report.AppendLine("| 分類 | " + string.Join(" | ", targets.Select(t => t.Name)) + " |");
report.AppendLine("| --- |" + string.Concat(targets.Select(_ => " ---: |")));
report.AppendLine("| 件数 | " + string.Join(" | ", targets.Select(t => N(t.Tally.Total))) + " |");
foreach (var outcome in Enum.GetValues<Outcome>()) {
    report.AppendLine($"| {Label(outcome)} | " + string.Join(" | ", targets.Select(t => $"{N(t.Tally.Count(outcome))}（{Pct(t.Tally.Count(outcome), t.Tally.Total)}）")) + " |");
}

report.AppendLine().AppendLine("## 都道府県ごと（全件）").AppendLine();
report.AppendLine("| 都道府県 | 件数 | 番地まで取れた | 町字が取れない | 番地が取れない |").AppendLine("| --- | ---: | ---: | ---: | ---: |");
foreach (var (pref, counts) in full.ByPrefecture.OrderBy(p => (double)p.Value[(int)Outcome.Complete] / p.Value.Sum())) {
    var total = counts.Sum();
    report.AppendLine($"| {pref} | {N(total)} | {Pct(counts[(int)Outcome.Complete], total)} | {Pct(counts[(int)Outcome.TownNotFound], total)} | {Pct(counts[(int)Outcome.BlockNotFound], total)} |");
}

File.WriteAllText(Path.Combine(outDir, "report.md"), report.ToString());
foreach (var (_, file, tally) in targets) {
    foreach (var outcome in Enum.GetValues<Outcome>().Where(o => o != Outcome.Complete || (every > 1 && tally == full))) {
        File.WriteAllLines(
            Path.Combine(outDir, $"{file}-{outcome}.tsv"),
            tally.Rows(outcome).Select(r => string.Join('\t', r)).Order(StringComparer.Ordinal).Prepend("入力\t市区町村コード\tCity\tTown\tKoaza\tStreet\tBlock\tRemainder"));
    }
}
Console.Error.WriteLine($"{full.Total:N0} 件 {sw.Elapsed:mm\\:ss}");
return 0;

static string Label(Outcome outcome) => outcome switch {
    Outcome.Complete => "番地まで取れた",
    Outcome.CityNotFound => "市区町村が取れない",
    Outcome.WrongCity => "市区町村が違う",
    Outcome.TownNotFound => "町字が取れない",
    _ => "町字は取れたが番地が取れない",
};

/// <summary>解析結果の分類。先に当てはまったものに数える。</summary>
internal enum Outcome { Complete, CityNotFound, WrongCity, TownNotFound, BlockNotFound }

/// <summary>分類ごとの件数と、番地まで取れなかった行（<paramref name="keepComplete"/> なら取れた行も）。</summary>
internal sealed class Tally(bool keepComplete = false) {
    private readonly ConcurrentDictionary<Outcome, ConcurrentBag<string[]>> _rows = new();
    private readonly long[] _counts = new long[Enum.GetValues<Outcome>().Length];

    public ConcurrentDictionary<string, long[]> ByPrefecture { get; } = new();
    public long Total => this._counts.Sum();
    public long Count(Outcome outcome) => this._counts[(int)outcome];
    public IEnumerable<string[]> Rows(Outcome outcome) => this._rows.TryGetValue(outcome, out var rows) ? rows : [];

    public void Add(Outcome outcome, string prefecture, string[] row) {
        Interlocked.Increment(ref this._counts[(int)outcome]);
        Interlocked.Increment(ref this.ByPrefecture.GetOrAdd(prefecture, _ => new long[this._counts.Length])[(int)outcome]);
        if (keepComplete || outcome != Outcome.Complete) {
            this._rows.GetOrAdd(outcome, _ => []).Add(row);
        }
    }
}
