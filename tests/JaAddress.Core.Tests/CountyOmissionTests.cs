using JaAddress.Core;
using JaAddress.Core.Options;
using JaAddress.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace JaAddress.Core.Tests;

/// <summary>
/// 郡名を省いた町村（"奈良県川西町…"）の補正を検証する。
/// 同じ都道府県に、町村名と同じ・町村名の前半と同じ町字があっても、町字からの逆引きより郡名の補正を優先する。
/// </summary>
public sealed class CountyOmissionTests : IDisposable {

    private readonly string _dataDir;
    private readonly IAddressService _sut;

    public CountyOmissionTests() {
        this._dataDir = Path.Combine(Path.GetTempPath(), $"JaAddressCounty_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(this._dataDir, "ja", "奈良県"));

        File.WriteAllText(Path.Combine(this._dataDir, "ja.json"), """
            {
              "meta": { "updated": 20240101 },
              "data": [
                {
                  "code": 29000, "pref": "奈良県", "point": [135.8, 34.7],
                  "cities": [
                    { "code": 29205, "city": "橿原市", "point": [135.8, 34.5] },
                    { "code": 29361, "county": "磯城郡", "city": "川西町", "point": [135.8, 34.6] },
                    { "code": 29425, "county": "北葛城郡", "city": "王寺町", "point": [135.7, 34.6] }
                  ]
                }
              ]
            }
            """);
        this.WriteTowns("橿原市", "川西町", "八木町");
        this.WriteTowns("磯城郡川西町", "大字結崎");
        this.WriteTowns("北葛城郡王寺町", "王寺", "大字王寺");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJaAddress(new JaAddressOptions { DataDirectory = this._dataDir });
        this._sut = services.BuildServiceProvider().GetRequiredService<IAddressService>();
    }

    private void WriteTowns(string city, params string[] towns) {
        var rows = towns.Select(t => $$"""{ "oaza_cho": "{{t}}", "chome": null, "chome_n": null, "koaza": null, "rsdt": false, "point": null }""");
        File.WriteAllText(
            Path.Combine(this._dataDir, "ja", "奈良県", $"{city}.json"),
            $$"""{ "meta": { "updated": 20240101 }, "data": [{{string.Join(",", rows)}}] }""");
    }

    public void Dispose() => Directory.Delete(this._dataDir, recursive: true);

    private static readonly AddressParseOptions SplitOptions = new() { SplitRemainder = true };

    [Theory]
    [InlineData("奈良県川西町結崎1-2", "磯城郡川西町", "大字結崎")]     // 別の市に町村名と同じ町字がある
    [InlineData("奈良県王寺町王寺1-2", "北葛城郡王寺町", "大字王寺")]   // 町村名の前半と同じ町字がある
    public async Task 郡名の省略_町字からの逆引きより優先して補正する(string address, string expectedCity, string expectedTown) {
        var result = await this._sut.ParseAsync(address, SplitOptions);

        Assert.NotNull(result);
        Assert.Equal(expectedCity, result.City.Name);
        Assert.Equal(expectedTown, result.Town?.Name);
        Assert.Equal("1-2", result.Block);
        Assert.True(result.Corrected);
    }

    [Fact]
    public async Task 市区町村名の省略_町村名に一致しなければ町字から逆引きする() {
        var result = await this._sut.ParseAsync("奈良県八木町1-2", SplitOptions);

        Assert.NotNull(result);
        Assert.Equal("橿原市", result.City.Name);
        Assert.Equal("八木町", result.Town?.Name);
        Assert.Equal("1-2", result.Block);
        Assert.True(result.Corrected);
    }

    [Fact]
    public async Task 郡名も市区町村名も省略しない_補正しない() {
        var result = await this._sut.ParseAsync("奈良県橿原市川西町1-2", SplitOptions);

        Assert.NotNull(result);
        Assert.Equal("橿原市", result.City.Name);
        Assert.Equal("川西町", result.Town?.Name);
        Assert.False(result.Corrected);
    }
}
