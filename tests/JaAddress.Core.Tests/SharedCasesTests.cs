using System.Text.Json;
using JaAddress.Core;
using JaAddress.Core.Options;
using JaAddress.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace JaAddress.Core.Tests;

/// <summary>
/// Python 版と共有するテストケース（tests/fixtures/cases.json）を検証する。
/// </summary>
public sealed class SharedCasesTests {

    private static readonly string FixtureDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures");

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly IAddressService Service = BuildService(foldItaiji: false);
    private static readonly IAddressService FoldingService = BuildService(foldItaiji: true);

    private static IAddressService BuildService(bool foldItaiji) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJaAddress(new JaAddressOptions {
            DataDirectory = Path.Combine(FixtureDirectory, "addresses"),
            FoldItaiji = foldItaiji,
        });
        return services.BuildServiceProvider().GetRequiredService<IAddressService>();
    }

    public static TheoryData<string> Cases() {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDirectory, "cases.json")));
        return [.. document.RootElement.EnumerateArray().Select(e => e.GetRawText())];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task 共有のテストケースどおりに解析する(string json) {
        var testCase = JsonSerializer.Deserialize<Case>(json, JsonOptions)!;
        var service = testCase.ServiceFoldItaiji ? FoldingService : Service;

        var outcome = await service.ParseWithReasonAsync(testCase.Input, testCase.Options);

        var result = outcome.Result;
        var actual = result is null ? null : new Expected(
            result.Prefecture.Name, result.City.Name, result.Town?.Name, result.KyotoStreet, result.Koaza,
            result.Street, result.Block, result.Remainder, result.Corrected, result.Offset);
        Assert.Equal(testCase.Expected, actual);
        Assert.Equal(testCase.Failure ?? nameof(AddressParseFailureReason.None), outcome.FailureReason.ToString());
    }

    private sealed record Case(
        string Input, Expected? Expected = null, string? Failure = null, AddressParseOptions? Options = null, bool ServiceFoldItaiji = false);

    private sealed record Expected(
        string Prefecture, string City, string? Town = null, string? KyotoStreet = null, string? Koaza = null,
        string? Street = null, string? Block = null, string Remainder = "", bool Corrected = false, int Offset = 0);
}
