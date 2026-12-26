using JaAddress.Core;
using JaAddress.Core.Options;
using JaAddress.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace JaAddress.Core.Tests;

/// <summary>
/// 大字の欄が空で小字だけに名前がある行を町字として返すときの、町字の内容を検証する。解析の動作は共有のテストケースで確かめる。
/// </summary>
public sealed class KoazaOnlyTownTests {

    private static readonly IAddressService Sut = new ServiceCollection()
        .AddLogging()
        .AddJaAddress(new JaAddressOptions { DataDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures", "addresses") })
        .BuildServiceProvider()
        .GetRequiredService<IAddressService>();

    [Fact]
    public async Task 小字だけの行の座標を町字に入れる() {
        var result = await Sut.ParseAsync("福井県福井市古海1-2", new AddressParseOptions { SplitRemainder = true });

        Assert.Equal("古海", result!.Town!.Name);
        Assert.Equal("福井市", result.Town.CityName);
        Assert.Equal(36.2m, result.Town.Latitude);
        Assert.Equal(136.1m, result.Town.Longitude);
    }

    [Fact]
    public async Task 小字だけの行は町字一覧に含めない() {
        var towns = await Sut.GetTownsAsync("福井県", "福井市");

        Assert.DoesNotContain(towns, t => t.Name == "古海");
    }
}
