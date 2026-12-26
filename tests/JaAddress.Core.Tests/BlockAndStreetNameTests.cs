using JaAddress.Core;
using JaAddress.Core.Options;
using JaAddress.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace JaAddress.Core.Tests;

/// <summary>
/// 登記等で使われる番地の書き方（"第3号4番地"・"5番地の1"・"イ部6番地"）、名前に含まれる長音、京都市の通り名の解析を検証する。
/// </summary>
public sealed class BlockAndStreetNameTests : IDisposable {

    private readonly string _dataDir;
    private readonly IAddressService _sut;

    public BlockAndStreetNameTests() {
        this._dataDir = Path.Combine(Path.GetTempPath(), $"JaAddressBlock_{Guid.NewGuid():N}");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(this._dataDir).FullName, "ja.json"), """
            {
              "meta": { "updated": 20240101 },
              "data": [
                { "code": 180009, "pref": "福井県", "point": [136.2, 36.1], "cities": [ { "code": 182010, "city": "福井市", "point": [136.2, 36.1] } ] },
                { "code": 260002, "pref": "京都府", "point": [135.8, 35.0], "cities": [ { "code": 261041, "city": "京都市", "ward": "中京区", "point": [135.8, 35.0] } ] }
              ]
            }
            """);
        this.WriteTowns("福井県", "福井市", "開発町", "中里", "流通", "流通センター");
        this.WriteTowns("京都府", "京都市中京区", "烏丸", "大和大路", "手洗水町", "小松町", "本町", "本町十三丁目", "下三栖町", "三栖町");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJaAddress(new JaAddressOptions { DataDirectory = this._dataDir });
        this._sut = services.BuildServiceProvider().GetRequiredService<IAddressService>();
    }

    private void WriteTowns(string prefecture, string city, params string[] towns) {
        var rows = towns.Select(t => $$"""{ "oaza_cho": "{{t}}", "chome": null, "chome_n": null, "koaza": null, "rsdt": false, "point": null }""");
        var dir = Directory.CreateDirectory(Path.Combine(this._dataDir, "ja", prefecture)).FullName;
        File.WriteAllText(Path.Combine(dir, $"{city}.json"), $$"""{ "meta": { "updated": 20240101 }, "data": [{{string.Join(",", rows)}}] }""");
    }

    public void Dispose() => Directory.Delete(this._dataDir, recursive: true);

    private static readonly AddressParseOptions SplitOptions = new() { SplitRemainder = true };

    [Theory]
    [InlineData("第3号4番地", "3-4", "")]
    [InlineData("第３号４番地５", "3-4-5", "")]
    [InlineData("第3号4番地の5", "3-4-5", "")]
    [InlineData("第4番地", "4", "")]
    [InlineData("第1号棟", null, "第1号棟")]               // 番地ではない
    [InlineData("5番地の1", "5-1", "")]
    [InlineData("5番地ノ1の2サンプルビル", "5-1-2", "サンプルビル")]
    [InlineData("5番地の2階", "5", "の2階")]               // 階数は枝番にしない
    [InlineData("2番5番6号", "2-5", "番6号")]              // 番の後ろの数字を前の数字とつなげない
    public async Task 番地の書き方(string street, string? expectedBlock, string expectedRemainder) {
        var result = await this._sut.ParseAsync("福井県福井市開発町" + street, SplitOptions);

        Assert.NotNull(result);
        Assert.Equal("開発町", result.Town?.Name);
        Assert.Equal(expectedBlock, result.Block);
        Assert.Equal(expectedRemainder, result.Remainder);
    }

    [Theory]
    [InlineData("イ部6番地", "イ部", "6")]
    [InlineData("ロ6番地1", "ロ", "6-1")]
    [InlineData("ハの6番地", "ハ", "6")]
    public async Task 地番の冠称がカタカナの場合_小字として読む(string street, string expectedKoaza, string expectedBlock) {
        var result = await this._sut.ParseAsync("福井県福井市開発町" + street, SplitOptions);

        Assert.NotNull(result);
        Assert.Equal(expectedKoaza, result.Koaza);
        Assert.Equal(expectedBlock, result.Block);
    }

    [Theory]
    [InlineData("福井県福井市流通センター1ー2サンプルタワー", "流通センター", "1-2", "サンプルタワー")]
    [InlineData("福井県福井市中里町1-2", "中里", "1-2", "")]   // 辞書は "町" の付かない "中里"
    public async Task 町字名の長音を残し_辞書にない町を読み飛ばす(string address, string expectedTown, string expectedBlock, string expectedRemainder) {
        var result = await this._sut.ParseAsync(address, SplitOptions);

        Assert.NotNull(result);
        Assert.Equal(expectedTown, result.Town?.Name);
        Assert.Equal(expectedBlock, result.Block);
        Assert.Equal(expectedRemainder, result.Remainder);
    }

    [Theory]
    [InlineData("烏丸通蛸薬師下る手洗水町1番地", "手洗水町", "烏丸通蛸薬師下る")]             // 通り名の先頭が町字 "烏丸" と同じ
    [InlineData("新町通四条上ル東入手洗水町1番地", "手洗水町", "新町通四条上ル東入")]         // 方向が 2 つ
    [InlineData("大和大路通四条下る四丁目小松町1番地", "小松町", "大和大路通四条下る四丁目")] // 通りの側の丁目
    [InlineData("本町通五条下ル本町十三丁目1番地", "本町十三丁目", "本町通五条下ル")]         // 町字の側の丁目
    [InlineData("手洗水町1番地", "手洗水町", null)]
    [InlineData("下三栖町1番地", "下三栖町", null)]                                           // "下" を方向と読まない
    public async Task 京都市の通り名を読み飛ばして町字を取る(string street, string expectedTown, string? expectedKyotoStreet) {
        var result = await this._sut.ParseAsync("京都府京都市中京区" + street, SplitOptions);

        Assert.NotNull(result);
        Assert.Equal(expectedTown, result.Town?.Name);
        Assert.Equal(expectedKyotoStreet, result.KyotoStreet);
        Assert.Equal("1", result.Block);
        Assert.Equal("", result.Remainder);
    }
}
