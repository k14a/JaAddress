using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JaAddress.Core.Models;
using JaAddress.Core.Options;
using Microsoft.Extensions.Logging;

namespace JaAddress.Core.Services;

internal sealed partial class AddressService(
    JaAddressOptions options,
    IItaijiFolder itaijiFolder,
    ILogger<AddressService> logger) : IAddressService {

    private readonly string _dataDir = options.DataDirectory;
    private readonly JaAddressOptions _options = options;
    private readonly IItaijiFolder _itaijiFolder = itaijiFolder;
    private readonly ILogger<AddressService> _logger = logger;

    private static readonly Func<string, string> Identity = static s => s;

    // キャッシュ
    private JaRootResponse? _jaRoot;
    private IReadOnlyList<Prefecture>? _prefectures;
    private readonly ConcurrentDictionary<string, IReadOnlyList<City>> _cityCache = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<Town>> _townCache = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<TownEntry>> _rawEntryCache = new();

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNameCaseInsensitive = true,
    };

    // -------------------------------------------------------
    // 都道府県一覧
    // -------------------------------------------------------
    public async Task<IReadOnlyList<Prefecture>> GetPrefecturesAsync(CancellationToken ct = default) {
        if (this._prefectures is not null) {
            return this._prefectures;
        }

        var root = await this.LoadJaRootAsync(ct);

        this._prefectures = root.Data
            .Select(p => new Prefecture {
                Code = p.Code,
                Name = p.Pref,
                Latitude = p.Point.Length > 1 ? p.Point[1] : 0m,
                Longitude = p.Point.Length > 0 ? p.Point[0] : 0m,
            })
            .ToList()
            .AsReadOnly();

        return this._prefectures;
    }

    // -------------------------------------------------------
    // 市区町村一覧
    // -------------------------------------------------------
    public async Task<IReadOnlyList<City>> GetCitiesAsync(string prefName, CancellationToken ct = default) {
        if (this._cityCache.TryGetValue(prefName, out var cached)) {
            return cached;
        }

        var root = await this.LoadJaRootAsync(ct);

        var pref = root.Data.FirstOrDefault(p => p.Pref == prefName)
            ?? throw new ArgumentException($"都道府県が見つかりません: {prefName}");

        var cities = pref.Cities
            .Select(c => new City {
                Code = c.Code,
                PrefectureName = prefName,
                Name = c.Ward is not null ? $"{c.City}{c.Ward}" :
                       c.County is not null ? $"{c.County}{c.City}" :
                       c.City,
                County = c.County,
                Ward = c.Ward,
                Latitude = c.Point.Length > 1 ? c.Point[1] : 0m,
                Longitude = c.Point.Length > 0 ? c.Point[0] : 0m,
            })
            .ToList()
            .AsReadOnly();

        this._cityCache[prefName] = cities;
        return cities;
    }

    // -------------------------------------------------------
    // 町字一覧
    // -------------------------------------------------------
    public async Task<IReadOnlyList<Town>> GetTownsAsync(
        string prefName, string cityName, CancellationToken ct = default) {

        var cacheKey = $"{prefName}/{cityName}";
        if (this._townCache.TryGetValue(cacheKey, out var cached)) {
            return cached;
        }

        var entries = await this.LoadTownEntriesAsync(prefName, cityName, ct);

        IReadOnlyList<Town> towns;
        if (entries.Count > 0) {
            towns = EntriesToTowns(prefName, cityName, entries);
        } else {
            // ファイルが見つからない場合は政令市（区）または郡として結合する
            // 各サブ市区町村の GetTownsAsync を再帰的に呼び出すことで
            // Town.CityName に正しい区・町村名がセットされる
            towns = await this.AggregateSubCityTownsAsync(prefName, cityName, ct);
        }

        this._townCache[cacheKey] = towns;
        return towns;
    }

    // -------------------------------------------------------
    // 住所パース
    // -------------------------------------------------------
    public async Task<AddressParseResult?> ParseAsync(
        string address,
        AddressParseOptions? options = null,
        CancellationToken ct = default) =>
        (await this.ParseWithReasonAsync(address, options, ct)).Result;

    public async Task<AddressParseOutcome> ParseWithReasonAsync(
        string address,
        AddressParseOptions? options = null,
        CancellationToken ct = default) {

        options ??= new AddressParseOptions();
        var input = options.NormalizeNumber ? NormalizeNumber(address) : address;

        // 異体字（旧字体）の畳み込みと、小書きのヶ・ヵ・ゖ をケに畳み込む表記揺れの吸収（常に有効）。入力と辞書名称の双方に同じ変換を適用する。
        // 辞書は名前ごとにヶ・ケが混在する（"古ケ場"・"三ヶ尻"、"茅ヶ崎市"・"鎌ケ谷市"）ため、入力の表記と一致しないと町字・市区町村が取れない。
        // いずれも 1 文字 → 1 文字の置換なので、以降のオフセット計算（*.Length による slice）は影響を受けない。
        var foldItaiji = this._itaijiFolder.Enabled && (options.FoldItaiji ?? true);
        Func<string, string> fold = foldItaiji ? s => FoldCharacters(this._itaijiFolder.Fold(s)) : FoldCharacters;
        input = fold(input);

        // 都道府県を特定
        var prefectures = await this.GetPrefecturesAsync(ct);

        if (!options.BestEffort) {
            var prefecture = prefectures.FirstOrDefault(p => input.StartsWith(fold(p.Name), StringComparison.Ordinal));
            if (prefecture is null) {
                this._logger.LogDebug("都道府県を特定できませんでした: {Address}", address);
                return AddressParseOutcome.Failure(AddressParseFailureReason.PrefectureNotFound);
            }
            var result = await this.TryParseFromAsync(input, prefecture, offset: 0, options, fold, ct);
            return result is null
                ? AddressParseOutcome.Failure(AddressParseFailureReason.CityNotFound)
                : AddressParseOutcome.Success(result);
        }

        // BestEffort: テキスト中に出現するすべての都道府県名の位置を候補として解析し、
        // 最も情報量の多い（町字・番地まで取れた）結果を採用する。
        // 会社名などノイズに紛れた都道府県名を先に掴んで解析失敗するケースを避けるため。
        // 例: "株式会社サンプル(東京都中央区内の社員食堂) 東京都中央区日本橋本石町1-2-3"
        var occurrences = FindAllPrefectureOccurrences(input, prefectures, fold);
        if (occurrences.Count == 0) {
            this._logger.LogDebug("都道府県を特定できませんでした: {Address}", address);
            return AddressParseOutcome.Failure(AddressParseFailureReason.PrefectureNotFound);
        }

        AddressParseResult? best = null;
        var bestScore = int.MinValue;
        foreach (var (prefecture, occOffset) in occurrences) {
            var candidate = await this.TryParseFromAsync(input[occOffset..], prefecture, occOffset, options, fold, ct);
            if (candidate is null) {
                continue;
            }
            var score = CompletenessScore(candidate);
            // 同点は occurrences が offset 昇順のため先勝ち（従来どおり早い出現位置を優先）
            if (score > bestScore) {
                best = candidate;
                bestScore = score;
                if (score == MaxCompletenessScore) {
                    break;
                }
            }
        }

        // 都道府県名は出現したが、いずれの出現位置からも市区町村を特定できなかった
        if (best is null) {
            this._logger.LogDebug("市区町村を特定できませんでした: {Address}", address);
            return AddressParseOutcome.Failure(AddressParseFailureReason.CityNotFound);
        }
        if (best.Offset > 0) {
            this._logger.LogDebug("BestEffort: offset={Offset} で住所を検出しました: {Address}", best.Offset, address);
        }
        return AddressParseOutcome.Success(best);
    }

    /// <summary>
    /// 都道府県が確定した位置から市区町村・町字・Street・Block を解析する。
    /// <paramref name="text"/> は都道府県名で始まる文字列、<paramref name="offset"/> は
    /// 元の入力文字列における <paramref name="text"/> の開始位置（結果の Offset に格納する）。
    /// </summary>
    private async Task<AddressParseResult?> TryParseFromAsync(
        string text, Prefecture prefecture, int offset,
        AddressParseOptions options, Func<string, string> fold, CancellationToken ct) {

        // 異体字マップは 1 文字 → 1 文字のため、畳み込み後も文字列長は不変（Name.Length で slice して問題ない）
        var afterPref = text[prefecture.Name.Length..];

        // 島名の付いた住所（"八丈島八丈町…"・"三宅島三宅村…"）。辞書（アドレス・ベース・レジストリ）に島名はないが、慣習として町村名の前に島名を書くことが多い。
        // 島名のあとに町村名が続けば島名を読み飛ばし、町村名がなければ（"八丈島三根…"）島名を町村名に置き換えて補正として扱う
        var islandCorrected = false;
        foreach (var (islandPref, island, islandCity) in IslandNames) {
            if (prefecture.Name != islandPref || !afterPref.StartsWith(fold(island), StringComparison.Ordinal)) {
                continue;
            }
            var afterIsland = afterPref[island.Length..];
            if (afterIsland.StartsWith(fold(islandCity), StringComparison.Ordinal)) {
                afterPref = afterIsland;
            } else {
                afterPref = fold(islandCity) + afterIsland;
                islandCorrected = true;
                this._logger.LogDebug("町村名の省略された島名を補正しました: {Island} → {City}", island, islandCity);
            }
            break;
        }

        // 市区町村を特定
        var cities = await this.GetCitiesAsync(prefecture.Name, ct);
        var city = cities
            .OrderByDescending(c => c.DisplayName.Length)
            .FirstOrDefault(c => afterPref.StartsWith(fold(c.DisplayName), StringComparison.Ordinal));

        var corrected = islandCorrected;
        Town? correctedTown = null;

        // 補正1: ward省略 "北区…" → ward 単体でマッチして親 city を補完
        if (city is null) {
            city = cities
                .Where(c => c.Ward is not null)
                .OrderByDescending(c => c.Ward!.Length)
                .FirstOrDefault(c => afterPref.StartsWith(fold(c.Ward!), StringComparison.Ordinal));
            if (city is not null) {
                corrected = true;
                this._logger.LogDebug("区名省略を補正しました: {Ward} → {DisplayName}", city.Ward, city.DisplayName);
            }
        }

        // 補正2: county省略 "熊取町…" → county なしで市区町村をマッチして補完
        // 町字からの逆引き（補正3）より先に調べる。同じ都道府県に、町村名と同じ・町村名の前半と同じ町字（奈良県橿原市の "川西町"、
        // 北葛城郡王寺町の "王寺" 等）があると、逆引きが先に一致して別の市区町村になったり、町村名の一部を町字として読んだりするため
        if (city is null) {
            city = cities
                .Where(c => c.County is not null)
                .OrderByDescending(c => c.Name.Length - c.County!.Length)
                .FirstOrDefault(c => afterPref.StartsWith(fold(c.Name[c.County!.Length..]), StringComparison.Ordinal));
            if (city is not null) {
                corrected = true;
                this._logger.LogDebug("郡名省略を補正しました: {City}", city.DisplayName);
            }
        }

        // 補正3: city完全省略 "西新宿…" → 町字から市区町村を逆引き
        if (city is null) {
            (city, correctedTown) = await this.FindCityByTownAsync(prefecture.Name, afterPref, cities, fold, ct);
            if (city is not null) {
                corrected = true;
                this._logger.LogDebug("市区町村省略を補正しました: {Town} → {City}", correctedTown!.Name, city.DisplayName);
            }
        }

        if (city is null) {
            this._logger.LogDebug("市区町村を特定できませんでした: {Text}", text);
            return null;
        }

        // 消費長: city完全省略=0、ward省略=ward長、county省略=郡名を除いた市区町村名長、通常=DisplayName長
        var consumedLength =
            correctedTown is not null ? 0 :
            corrected && city.Ward is not null ? city.Ward.Length :
            corrected && city.County is not null ? city.Name.Length - city.County.Length :
            city.DisplayName.Length;
        var remainder = afterPref[consumedLength..];

        // SplitRemainder=false の場合はここで返す
        if (!options.SplitRemainder) {
            return new AddressParseResult {
                Prefecture = prefecture,
                City = city,
                Corrected = corrected,
                Offset = offset,
                Remainder = remainder,
            };
        }

        // 町字・Street・Block を分割
        // city逆引き補正時はすでに town が確定しているため再検索しない
        Town? town;
        int consumedTownLength;
        string? kyotoStreet = null;
        if (correctedTown is not null) {
            town = correctedTown;
            consumedTownLength = town.Name.Length;
        } else {
            var towns = await this.GetTownsAsync(prefecture.Name, city.Name, ct);
            (town, consumedTownLength) = (null, 0);
            if (city.Name.StartsWith("京都市", StringComparison.Ordinal)) {
                (town, consumedTownLength, kyotoStreet) = FindTownAfterKyotoStreet(remainder, towns, options.NormalizeOaza, fold);
            }
            if (town is null) {
                (town, consumedTownLength) = FindTown(remainder, towns, options.NormalizeOaza, fold);
            }
            if (town is null) {
                var entries = await this.LoadTownEntriesAsync(prefecture.Name, city.Name, ct);
                (town, consumedTownLength) = FindKoazaOnlyTown(remainder, prefecture.Name, city.Name, entries, fold);
            }
            if (town is null) {
                (town, consumedTownLength) = FindTownWithoutPrefix(remainder, towns, options.NormalizeOaza, fold);
            }
        }

        if (town is null) {
            return new AddressParseResult {
                Prefecture = prefecture,
                City = city,
                Corrected = corrected,
                Offset = offset,
                Remainder = remainder,
            };
        }

        var afterTown = remainder[consumedTownLength..];

        // 町名がそのまま連続で重複している場合（例: "西新宿西新宿1丁目…"）は重複分を読み飛ばす。
        // 元データ（勤務地テキスト等）で町名が二重記載されるケースへの対応。
        // 1 文字町字での過剰消費を避けるため 2 文字以上の町名のみ対象とする。
        var foldedTownName = fold(town.Name);
        if (foldedTownName.Length >= 2) {
            while (afterTown.StartsWith(foldedTownName, StringComparison.Ordinal)) {
                this._logger.LogDebug("重複した町名 {Town} を読み飛ばしました", town.Name);
                afterTown = afterTown[foldedTownName.Length..];
            }
        }

        // 辞書では "町" の付かない町字を "町" 付きで書いた住所（辞書 "中里" ↔ 入力 "中里町1-2"）は、直後に数字が続く場合だけ "町" を読み飛ばす
        if (afterTown.Length > 1 && afterTown[0] == '町' && afterTown[1] is >= '0' and <= '9' && !town.Name.EndsWith('町')) {
            afterTown = afterTown[1..];
        }

        // 丁目名をデータから引くために生エントリを使う（GetTownsAsync 内でキャッシュ済み）
        // 辞書に同じ町字がヶ・ケ違い等の表記で重複している（"野向町牛ヶ谷"・"野向町牛ケ谷"）場合、畳み込みで一致した町字はどちらか一方になるため、
        // 畳み込み後の名前が同じエントリの丁目・小字をまとめて使う（畳み込みは長さを変えないため、長さが同じものだけ畳み込んで比べる）
        var rawEntries = await this.LoadTownEntriesAsync(prefecture.Name, city.Name, ct);
        var chomeEntries = rawEntries
            .Where(e => e.OazaCho is not null && e.OazaCho.Length == town.Name.Length
                && (e.OazaCho == town.Name || fold(e.OazaCho) == foldedTownName))
            .ToList();
        var (street, block, tail) = SplitStreetBlock(afterTown, chomeEntries);

        // 町字のあとに小字（"字大地内95-5" 等）があれば読み取り、その後ろを丁目・番地として分割する。
        // 小字のある地域に丁目はないため、小字の後ろは丁目省略形（"1-3" → 1丁目3）・漢字丁目形として解釈しない（明示的な "N丁目" のみ丁目とする）
        string? koaza = null;
        var afterKoaza = afterTown;
        var normalize = options.NormalizeNumber ? NormalizeNumber : Identity;
        var koazaNames = chomeEntries
            .Where(e => !string.IsNullOrEmpty(e.Koaza))
            .Select(e => e.Koaza!)
            .Distinct()
            .ToList();
        var dictionaryMatch = koazaNames.Count > 0 ? FindKoaza(afterTown, koazaNames, s => fold(normalize(s))) : (null, 0);

        // 数字を含む辞書の小字（札幌の "十一丁目北"、岩手の "１４地割" 等）は、丁目・番地として読むより優先する
        // （"11丁目北6-19" を 丁目 "11丁目"＋番地なし、"14地割453-5" を 番地 "14" と読まないようにする）。
        // ただし直後に丁目・番地が続くか住所がそこで終わる場合に限る（"八反田町1" を小字 "八反田"＋"町1" と読まないようにする）
        var preferNumberedKoaza = false;
        if (dictionaryMatch.Koaza is not null && ContainsNumeral(dictionaryMatch.Koaza)) {
            var rest = afterTown[dictionaryMatch.ConsumedLength..];
            var (s, b, _) = SplitStreetBlock(rest, NoChomeEntries);
            preferNumberedKoaza = rest.Length == 0 || !string.IsNullOrEmpty(s) || !string.IsNullOrEmpty(b);
        }
        if (preferNumberedKoaza || (string.IsNullOrEmpty(street) && string.IsNullOrEmpty(block))) {
            var explicitMatch = Regex.Match(afterTown, @"^字[^0-9\-\s　]+?(?=[0-9]|第[0-9]+(?:号[0-9]+)?番)");
            var prefixMatch = Regex.Match(afterTown, "^(?<koaza>[甲乙丙丁戊己庚辛壬癸]|[ァ-ヴ]部?)の?(?=[0-9])");

            // 採用順：
            // 1. 辞書の小字で、直後に丁目・番地が続くか住所がそこで終わるもの（数字を含む小字は常に）
            //    （「字」の付かない小字は建物名等の先頭と偶然一致しうるため、この条件を満たす場合のみ採用する）
            // 2. 辞書にない "字○○" で、直後に数字が続くもの（辞書の小字が "字○○" の前半だけに一致した場合もこちらを優先する）
            // 3. 地番の冠称（"甲680"・"庚154-2" の甲・庚、石川県の "イ部42"・"ヘの6"、島根県の "ロ414" 等）で、直後に数字が続くもの
            // 4. 「字」で始まる辞書の小字（直後が建物名等でも採用する）
            (string Koaza, string AfterKoaza, string Street, string Block, string Tail)? accepted = null;
            if (dictionaryMatch.Koaza is not null) {
                var rest = afterTown[dictionaryMatch.ConsumedLength..];
                var (s, b, t) = SplitStreetBlock(rest, NoChomeEntries);
                if (preferNumberedKoaza || rest.Length == 0 || !string.IsNullOrEmpty(s) || !string.IsNullOrEmpty(b)) {
                    accepted = (dictionaryMatch.Koaza, rest, s, b, t);
                }
            }
            if (accepted is null && explicitMatch.Success) {
                var rest = afterTown[explicitMatch.Length..];
                var (s, b, t) = SplitStreetBlock(rest, NoChomeEntries);
                accepted = (explicitMatch.Value, rest, s, b, t);
            }
            if (accepted is null && prefixMatch.Success) {
                var rest = afterTown[prefixMatch.Length..];
                var (s, b, t) = SplitStreetBlock(rest, NoChomeEntries);
                accepted = (prefixMatch.Groups["koaza"].Value, rest, s, b, t);
            }
            if (accepted is null && dictionaryMatch.Koaza is not null && afterTown.StartsWith('字')) {
                var rest = afterTown[dictionaryMatch.ConsumedLength..];
                accepted = (dictionaryMatch.Koaza, rest, string.Empty, string.Empty, rest);
            }

            if (accepted is { } a) {
                (koaza, afterKoaza, street, block, tail) = a;
                this._logger.LogDebug("小字 {Koaza} を読み取りました", koaza);
            }
        }

        return new AddressParseResult {
            Prefecture = prefecture,
            City = city,
            Corrected = corrected,
            Offset = offset,
            Town = town,
            KyotoStreet = kyotoStreet,
            Koaza = koaza,
            Street = string.IsNullOrEmpty(street) ? null : street,
            Block = string.IsNullOrEmpty(block) ? null : block,
            Remainder = string.IsNullOrEmpty(street) && string.IsNullOrEmpty(block) ? afterKoaza : tail,
        };
    }

    /// <summary>
    /// 慣習として町村名の前に書かれる島名（都道府県, 島名, 町村名）。辞書（アドレス・ベース・レジストリ）には島名がない。
    /// 町村名が島名を含まないものだけを持つ（利島村・新島村・神津島村・御蔵島村・青ヶ島村・大島町は町村名に島名を含み、
    /// 小笠原村の父島・母島は町字として辞書にある）。
    /// </summary>
    private static readonly (string Prefecture, string Island, string City)[] IslandNames = [
        ("東京都", "八丈島", "八丈町"),
        ("東京都", "三宅島", "三宅村"),
    ];

    /// <summary>解析結果の情報量（大きいほど詳細）。BestEffort の候補選択に使う。</summary>
    private const int MaxCompletenessScore = 3;

    private static int CompletenessScore(AddressParseResult result) =>
        result.Town is not null && (result.Street is not null || result.Block is not null) ? 3 :
        result.Town is not null ? 2 :
        1;

    // -------------------------------------------------------
    // ユーティリティ
    // -------------------------------------------------------

    /// <summary>
    /// 全市区町村の町字データを順に検索し、入力文字列の先頭に一致する town を持つ city を返す。
    /// 市区町村名が完全省略された住所の補正に使用する。
    /// </summary>
    private async Task<(City? City, Town? Town)> FindCityByTownAsync(
        string prefName,
        string input,
        IReadOnlyList<City> cities,
        Func<string, string> fold,
        CancellationToken ct) {

        foreach (var city in cities.OrderByDescending(c => c.DisplayName.Length)) {
            var towns = await this.GetTownsAsync(prefName, city.Name, ct);
            var town = towns
                .Where(t => t.Name.Length >= 2)
                .OrderByDescending(t => t.Name.Length)
                .FirstOrDefault(t => input.StartsWith(fold(t.Name), StringComparison.Ordinal));
            if (town is not null) {
                return (city, town);
            }
        }
        return (null, null);
    }

    /// <summary>
    /// 入力文字列中に出現するすべての都道府県名とその位置を、位置の昇順で返す。
    /// 同一都道府県が複数回出現する場合はそのすべてを含む。見つからない場合は空。
    /// </summary>
    private static IReadOnlyList<(Prefecture Prefecture, int Offset)> FindAllPrefectureOccurrences(
        string input, IReadOnlyList<Prefecture> prefectures, Func<string, string> fold) {

        var occurrences = new List<(Prefecture Prefecture, int Offset)>();

        foreach (var pref in prefectures) {
            var name = fold(pref.Name);
            if (name.Length == 0) {
                continue;
            }
            var start = 0;
            while (start <= input.Length) {
                var idx = input.IndexOf(name, start, StringComparison.Ordinal);
                if (idx < 0) {
                    break;
                }
                occurrences.Add((pref, idx));
                start = idx + name.Length;
            }
        }

        return occurrences.OrderBy(o => o.Offset).ToList();
    }

    /// <summary>
    /// 異体字マップの設定によらず、同じ字として扱う文字を畳み込む。1 文字 → 1 文字の置換。
    /// 小書きのヶ・ヵ（片仮名）・ゖ（平仮名）はケに（"古ヶ場" → "古ケ場"）、CJK 互換漢字は Unicode で同じ字とされる通常の漢字にする（U+FA10 → "塚"）。
    /// </summary>
    private static string FoldCharacters(string value) {
        if (value.AsSpan().IndexOfAny(FoldedCharacters) < 0) {
            return value;
        }
        return string.Create(value.Length, value, static (span, src) => {
            for (var i = 0; i < src.Length; i++) {
                span[i] = CharacterFolds.GetValueOrDefault(src[i], src[i]);
            }
        });
    }

    private static readonly FrozenDictionary<char, char> CharacterFolds = CreateCharacterFolds();
    private static readonly SearchValues<char> FoldedCharacters = SearchValues.Create([.. CharacterFolds.Keys]);

    private static FrozenDictionary<char, char> CreateCharacterFolds() {
        var folds = new Dictionary<char, char> { ['ヶ'] = 'ケ', ['ヵ'] = 'ケ', ['ゖ'] = 'ケ' };
        for (var c = '\uF900'; c <= '\uFAFF'; c++) {
            // 未割り当ての文字と、変換先がサロゲートペアになる文字は対象にしない
            if (char.GetUnicodeCategory(c) == UnicodeCategory.OtherLetter
                && c.ToString().Normalize() is [var normalized] && normalized != c) {
                folds[c] = normalized;
            }
        }
        return folds.ToFrozenDictionary();
    }

    /// <summary>
    /// 全角数字・ハイフン類を半角に正規化する。長音（ー）は、番地の区切りの代わりに書かれたもの（"2ー3"・"1丁目ー2"）だけをハイフンにし、
    /// 名前の一部（"流通センター"）はそのまま残す。
    /// </summary>
    private static string NormalizeNumber(string input) {
        var result = string.Create(input.Length, input, (span, src) => {
            for (var i = 0; i < src.Length; i++) {
                span[i] = src[i] switch {
                    >= '０' and <= '９' => (char)(src[i] - '０' + '0'),
                    '－' or '―' or '‐' or '–' or '−' => '-',
                    'ー' when i > 0 && i + 1 < src.Length && char.IsDigit(src[i + 1])
                        && (char.IsDigit(src[i - 1]) || src[i - 1] is '目' or '番' or '地' or '号') => '-',
                    _ => src[i],
                };
            }
        });
        return result;
    }

    /// <summary>TownEntry リストを Town リストに変換する。</summary>
    private static IReadOnlyList<Town> EntriesToTowns(
        string prefName, string cityName, IReadOnlyList<TownEntry> entries) =>
        entries
            .Where(t => !string.IsNullOrEmpty(t.OazaCho))
            .GroupBy(t => t.OazaCho!)
            .Select(g => ToTown(prefName, cityName, g.Key, g.First().Point))
            .ToList()
            .AsReadOnly();

    private static Town ToTown(string prefName, string cityName, string name, decimal[]? point) => new() {
        PrefectureName = prefName,
        CityName = cityName,
        Name = name,
        Latitude = point is { Length: > 1 } ? point[1] : null,
        Longitude = point is { Length: > 0 } ? point[0] : null,
    };

    /// <summary>
    /// 政令市名（区なし）または郡名に対してサブ市区町村の GetTownsAsync を再帰的に呼び出し
    /// 全町字を結合して返す。Town.CityName には各区・町村名が正しくセットされる。
    /// </summary>
    private async Task<IReadOnlyList<Town>> AggregateSubCityTownsAsync(
        string prefName, string baseName, CancellationToken ct) {

        var root = await this.LoadJaRootAsync(ct);

        var pref = root.Data.FirstOrDefault(p => p.Pref == prefName);
        if (pref is null) { return []; }

        // 政令市（区あり）: City == baseName && Ward != null
        List<string> subNames = [.. pref.Cities
            .Where(c => c.City == baseName && c.Ward is not null)
            .Select(c => $"{c.City}{c.Ward}")];

        // 郡: County == baseName
        if (subNames.Count == 0) {
            subNames = [.. pref.Cities
                .Where(c => c.County == baseName)
                .Select(c => $"{c.County}{c.City}")];
        }

        if (subNames.Count == 0) { return []; }

        this._logger.LogDebug(
            "{BaseName} のサブ市区町村 {Count} 件を結合します", baseName, subNames.Count);

        var allTowns = new List<Town>();
        foreach (var subName in subNames) {
            var subTowns = await this.GetTownsAsync(prefName, subName, ct);
            allTowns.AddRange(subTowns);
        }
        return allTowns.AsReadOnly();
    }

    /// <summary>市区町村の町字データ（生エントリ）を読み込みキャッシュする。</summary>
    private async Task<IReadOnlyList<TownEntry>> LoadTownEntriesAsync(
        string prefName, string cityName, CancellationToken ct) {

        var cacheKey = $"{prefName}/{cityName}";
        if (this._rawEntryCache.TryGetValue(cacheKey, out var cached)) {
            return cached;
        }

        var path = Path.Combine(this._dataDir, "ja", prefName, $"{cityName}.json");
        this._logger.LogDebug("町字データを読み込み中: {Path}", path);

        var root = await LoadJsonAsync<TownRootResponse>(path, ct);
        if (root is null) {
            this._logger.LogWarning("町字データが見つかりません: {Path}", path);
        }

        IReadOnlyList<TownEntry> entries = root is not null ? root.Data.AsReadOnly() : [];
        this._rawEntryCache[cacheKey] = entries;
        return entries;
    }

    /// <summary>
    /// remainder の先頭に一致する町字を探す。
    /// NormalizeOaza=true の場合、「大字XXX」データへの「XXX」入力も一致とみなし
    /// 正規形（大字付き）の Town を返す。戻り値の ConsumedLength は入力から消費した文字数。
    /// </summary>
    private static (Town? Town, int ConsumedLength) FindTown(
        string remainder, IReadOnlyList<Town> towns, bool normalizeOaza, Func<string, string> fold) {

        // 入力から消費する文字数が最長の町字を選ぶ（長い名前を優先して誤検知を防ぐ）。
        // 「大字」を外した一致は消費文字数が Name.Length - 2 になるため、Name.Length の順に調べて最初の一致を返すと
        // 「大字本城」（消費2文字）が「本城東」（消費3文字）より先に一致してしまう。消費文字数で比較する。
        // 消費文字数が同じ場合は従来どおり Name.Length の長い方（先に調べた方）を優先する。
        // 辞書の町字名の漢数字・全角数字を算用数字にした表記（"美園二条" → "美園2条"、"古町通五番町" → "古町通5番町"）とも照合する
        Town? best = null;
        var bestConsumed = 0;
        foreach (var t in towns.OrderByDescending(t => t.Name.Length)) {
            foreach (var name in NameVariants(t.Name)) {
                var foldedName = fold(name);
                var consumed =
                    remainder.StartsWith(foldedName, StringComparison.Ordinal) ? name.Length :
                    normalizeOaza && foldedName.Length > 2 && foldedName.StartsWith("大字", StringComparison.Ordinal) && remainder.StartsWith(foldedName[2..], StringComparison.Ordinal) ? name.Length - 2 :
                    0;
                // "N丁" で終わる町字（堺市の "蔵前町二丁" 等）が "蔵前町2丁目" の "丁目" の途中まで一致した場合は採用しない（町字 "蔵前町"＋2丁目とする）
                if (consumed > 0 && name.EndsWith('丁') && remainder.Length > consumed && remainder[consumed] == '目') {
                    consumed = 0;
                }
                if (consumed > bestConsumed) {
                    (best, bestConsumed) = (t, consumed);
                }
            }
        }
        return (best, bestConsumed);
    }

    /// <summary>
    /// 大字の欄が空で小字だけに名前がある行から、remainder の先頭に一致する名前を探し、町字として返す。通常の町字が見つからないときに使う。
    /// 辞書では、実在する大字の一部がこの形になっている（鳥取市の "古海" 等）。本来の小字と見分ける印はなく、短い名前が別の地名の先頭に
    /// 偶然一致しうるため、直後に丁目・番地・小字が続くか住所がそこで終わる場合だけ採用する（"諸富町山領" を "諸富" と読まない）。
    /// 入力・辞書の先頭の「大字」「字」の有無は問わない。
    /// </summary>
    private static (Town? Town, int ConsumedLength) FindKoazaOnlyTown(
        string remainder, string prefName, string cityName, IReadOnlyList<TownEntry> entries, Func<string, string> fold) {

        var prefixLength = OazaPrefixLength(remainder);
        var body = remainder[prefixLength..];

        TownEntry? best = null;
        var bestLength = 0;
        foreach (var entry in entries) {
            if (!string.IsNullOrEmpty(entry.OazaCho) || string.IsNullOrEmpty(entry.Koaza)) {
                continue;
            }
            foreach (var variant in NameVariants(entry.Koaza)) {
                var name = variant.Length > 1 && variant[0] == '字' ? variant[1..] : variant;
                if (name.Length > bestLength
                    && body.StartsWith(fold(name), StringComparison.Ordinal)
                    && AfterTownNamePattern().IsMatch(body[name.Length..])) {
                    (best, bestLength) = (entry, name.Length);
                }
            }
        }
        return best is null ? (null, 0) : (ToTown(prefName, cityName, best.Koaza!, best.Point), prefixLength + bestLength);
    }

    /// <summary>
    /// 入力の先頭の「大字」「字」を外して町字を探す（入力 "大字○○" ↔ 辞書 "○○"）。ほかの方法で町字が見つからないときに使う。
    /// 名前の途中までの一致（"大字松本新田" の "松本"）を避けるため、小字だけの行と同じく、直後に丁目・番地・小字が続くか
    /// 住所がそこで終わる場合だけ採用する。
    /// </summary>
    private static (Town? Town, int ConsumedLength) FindTownWithoutPrefix(
        string remainder, IReadOnlyList<Town> towns, bool normalizeOaza, Func<string, string> fold) {

        var prefixLength = OazaPrefixLength(remainder);
        if (prefixLength == 0) {
            return (null, 0);
        }
        var body = remainder[prefixLength..];
        var (town, consumed) = FindTown(body, towns, normalizeOaza, fold);
        return town is not null && AfterTownNamePattern().IsMatch(body[consumed..])
            ? (town, prefixLength + consumed)
            : (null, 0);
    }

    /// <summary>先頭の「大字」「字」の文字数。なければ 0。</summary>
    private static int OazaPrefixLength(string value) =>
        value.StartsWith("大字", StringComparison.Ordinal) ? 2 :
        value.StartsWith('字') ? 1 :
        0;

    // 住所の終わり、番地（"12"・"第3号4番地"）、漢数字の丁目、「字」で始まる小字、地番の冠称（"甲680"・"イ部42"）
    [GeneratedRegex(@"^(?:\z|第?[0-9]|[一二三四五六七八九十]+丁目|字|(?:[甲乙丙丁戊己庚辛壬癸]|[ァ-ヴ]部?)の?[0-9])")]
    private static partial Regex AfterTownNamePattern();

    /// <summary>
    /// 京都市の通り名（"烏丸通四条下る"・"一条通御前通西入2丁目"）を読み飛ばして、その後ろの町字を探す。
    /// 通り名は辞書にない。通り名の先頭が町字と同じことがある（"烏丸"・"竹屋町" 等）ため、通常の町字の検索より先に調べる。
    /// 方向（上る・下る・西入・東入 等）が複数ある場合は、後ろのものから順に、直後に町字が続くものを採用する。
    /// 戻り値の ConsumedLength は通り名を含めて入力から消費した文字数。見つからなければ Town は null。
    /// </summary>
    private static (Town? Town, int ConsumedLength, string? Street) FindTownAfterKyotoStreet(
        string remainder, IReadOnlyList<Town> towns, bool normalizeOaza, Func<string, string> fold) {

        foreach (var direction in KyotoDirectionPattern().Matches(remainder).Reverse()) {
            // 方向の後ろに、通りの側の丁目が付くことがある（"大和大路通四条下る四丁目小松町"）。
            // "本町十三丁目" のように町字の前に付かないものは、丁目を読み飛ばさずに一致する
            var start = direction.Index + direction.Length;
            foreach (var skip in new[] { 0, KyotoStreetChomePattern().Match(remainder[start..]).Length }) {
                var (town, consumed) = FindTown(remainder[(start + skip)..], towns, normalizeOaza, fold);
                if (town is not null) {
                    return (town, start + skip + consumed, remainder[..(start + skip)]);
                }
            }
        }
        return (null, 0, null);
    }

    [GeneratedRegex("(?<=.)(?:上る|上ル|上がる|下る|下ル|下がる|[東西南北]入る|[東西南北]入ル|[東西南北]入)")]
    private static partial Regex KyotoDirectionPattern();

    [GeneratedRegex("^(?:[0-9]+|[一二三四五六七八九十]+)丁目")]
    private static partial Regex KyotoStreetChomePattern();

    private static readonly IReadOnlyList<TownEntry> NoChomeEntries = [];

    private static readonly ConcurrentDictionary<string, string[]> NameVariantCache = new();

    /// <summary>
    /// 町字名・小字名の照合に使う表記：辞書の表記と、漢数字・全角数字を算用数字にした表記（異なる場合のみ）。
    /// 名前の末尾の数字は変換しない（"東一" 等を "東1" にすると、入力の "東1-2" の番地の数字を町字名として消費してしまうため）。
    /// </summary>
    internal static string[] NameVariants(string name) => NameVariantCache.GetOrAdd(name, static n => {
        var variant = NumeralRunPattern().Replace(n, m => ParseNumeral(m.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return variant == n ? [n] : [n, variant];
    });

    /// <summary>名前が漢数字・数字を含むか（数字を含む小字の判定用）。</summary>
    private static bool ContainsNumeral(string name) => NumeralPattern().IsMatch(name);

    /// <summary>漢数字（〇一二…九・十百千）または全角・半角数字の並びを数値にする（"十一" → 11、"二〇" → 20、"１４" → 14）。</summary>
    private static int ParseNumeral(string s) {
        static int Digit(char c) => c switch {
            >= '0' and <= '9' => c - '0',
            >= '０' and <= '９' => c - '０',
            '〇' => 0, '一' => 1, '二' => 2, '三' => 3, '四' => 4, '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9,
            _ => -1,
        };

        // 単位（十・百・千）を含まなければ位取り（"二〇" → 20）
        if (s.All(c => Digit(c) >= 0)) {
            return s.Aggregate(0, (acc, c) => (acc * 10) + Digit(c));
        }

        var total = 0;
        var current = 0;
        foreach (var c in s) {
            var unit = c switch { '十' => 10, '百' => 100, '千' => 1000, _ => 0 };
            if (unit > 0) {
                total += (current == 0 ? 1 : current) * unit;
                current = 0;
            } else {
                current = (current * 10) + Digit(c);
            }
        }
        return total + current;
    }

    // 末尾以外にある数字の並び（後ろに1文字以上続くもの）
    [GeneratedRegex("[〇一二三四五六七八九十百千0-9０-９]+(?=.)")]
    private static partial Regex NumeralRunPattern();

    [GeneratedRegex("[〇一二三四五六七八九十百千0-9０-９]")]
    private static partial Regex NumeralPattern();

    /// <summary>
    /// input の先頭に一致する小字を探す。辞書の小字（koazaNames）と「字」の有無を問わず照合し、
    /// 入力から消費する文字数が最長のものを選ぶ（例: 入力 "大地内" ↔ 辞書 "字大地内"、入力 "字中島" ↔ 辞書 "中島"）。
    /// 戻り値の Koaza は辞書の表記、ConsumedLength は入力から消費した文字数。
    /// </summary>
    private static (string? Koaza, int ConsumedLength) FindKoaza(
        string input, IReadOnlyList<string> koazaNames, Func<string, string> normalize) {

        // 辞書の小字名の漢数字・全角数字を算用数字にした表記（"十一丁目北" → "11丁目北"、"１４地割" → "14地割"）とも照合する
        string? best = null;
        var bestConsumed = 0;
        foreach (var name in koazaNames.OrderByDescending(n => n.Length)) {
            foreach (var variant in NameVariants(name)) {
                var normalizedName = normalize(variant);
                var consumed =
                    input.StartsWith(normalizedName, StringComparison.Ordinal) ? normalizedName.Length :
                    normalizedName.Length > 1 && normalizedName.StartsWith('字') && input.StartsWith(normalizedName[1..], StringComparison.Ordinal) ? normalizedName.Length - 1 :
                    !normalizedName.StartsWith('字') && input.StartsWith("字" + normalizedName, StringComparison.Ordinal) ? normalizedName.Length + 1 :
                    0;
                if (consumed > bestConsumed) {
                    (best, bestConsumed) = (name, consumed);
                }
            }
        }
        return (best, bestConsumed);
    }

    /// <summary>
    /// "1丁目2-3建物名" や "3-2-1建物名" を (Street, Block, Tail) に分割する。
    /// Tail には番地以降の建物名・フロア等が入る。
    /// </summary>
    private static (string Street, string Block, string Tail) SplitStreetBlock(
        string input, IReadOnlyList<TownEntry> chomeEntries) {

        string street = string.Empty;
        string afterStreet = input;

        // 明示的な丁目: "1丁目..." → street="1丁目"
        // 番地/番は street ではなく block に属するため対象外
        // [0-9] で半角数字のみにマッチさせる（\d は全角数字にもマッチするため使わない）
        var explicitMatch = Regex.Match(input, @"^([0-9]+丁目)(.*)$");
        if (explicitMatch.Success) {
            street = explicitMatch.Groups[1].Value;
            afterStreet = explicitMatch.Groups[2].Value.TrimStart('-', '－', '−', 'ー');
        } else if (chomeEntries.Any(e => e.ChomeN is not null)) {
            // 丁目省略形（丁目あり地区のみ）: "3-..." → 入力の半角数字 + "丁目" に変換
            // chomeEntry.Chome（漢字形）ではなく入力数字を使うことで出力形式を統一する
            // 該当する丁目番号が辞書にない場合は丁目とみなさず、先頭の数字も番地として残す
            // （例: 一丁目しかない「都町」の "13-9" は 13丁目ではなく番地 "13-9"）
            var bareChomeMatch = Regex.Match(input, @"^([0-9]+)[-－−ー](.*)$");
            if (bareChomeMatch.Success && int.TryParse(bareChomeMatch.Groups[1].Value, out var chomeN)) {
                if (chomeEntries.Any(e => e.ChomeN == chomeN)) {
                    street = bareChomeMatch.Groups[1].Value + "丁目";
                    afterStreet = bareChomeMatch.Groups[2].Value;
                }
            } else {
                // 漢字丁目形（"一丁目..."）: chomeEntries.Chome と前方一致して "N丁目" に変換
                var kanjiEntry = chomeEntries
                    .Where(e => e.Chome is not null)
                    .OrderByDescending(e => e.Chome!.Length)
                    .FirstOrDefault(e => input.StartsWith(e.Chome!, StringComparison.Ordinal));
                if (kanjiEntry is not null) {
                    street = kanjiEntry.ChomeN.HasValue ? kanjiEntry.ChomeN.Value + "丁目" : kanjiEntry.Chome!;
                    afterStreet = input[kanjiEntry.Chome!.Length..].TrimStart('-', '－', '−', 'ー');
                }
            }
        }

        if (afterStreet.Length == 0) {
            return (street, string.Empty, string.Empty);
        }

        // "第N号M番地" → "N-M番地"（福井県に多い）、"第N番地" → "N番地"。"第1号棟" 等は対象にしない
        var blockInput = Regex.Replace(afterStreet, @"^第([0-9]+)号(?=[0-9]+(?:-[0-9]+)*番)", "$1-");
        blockInput = Regex.Replace(blockInput, "^第(?=[0-9]+番)", "");
        // "N番(地?)M号?" → "N-M" に正規化（例: "1番20号" → "1-20"、"7番地5" → "7-5"）
        blockInput = Regex.Replace(blockInput, @"^([0-9]+(?:-[0-9]+)*)番地?([0-9]+)号?", "$1-$2");
        // "N番(地?)" 単独（後続数字なし）→ "N" に正規化して 番/番地 を除去
        blockInput = Regex.Replace(blockInput, @"^([0-9]+(?:-[0-9]+)*)番地?(?![0-9])", "$1");
        // 枝番の "の"（"5番地の1"・"5番地ノ1の2"）→ "5-1"・"5-1-2"。"5番地の2階" のような階数は対象にしない
        blockInput = Regex.Replace(blockInput, @"^[0-9]+(?:-[0-9]+)*(?:[のノ][0-9]+(?![0-9階FＦ]))+", m => Regex.Replace(m.Value, "[のノ]", "-"));
        // 番地と建物名を分離: "[0-9]+(-[0-9]+)*" を番地、残りを建物名等として返す
        var blockMatch = Regex.Match(blockInput, @"^([0-9]+(?:[-－−ー][0-9]+)*)(.*)$");
        if (blockMatch.Success) {
            var tail = blockMatch.Groups[2].Value.TrimStart('-', '－', '−', 'ー').Trim(' ', '　');
            return (street, blockMatch.Groups[1].Value, tail);
        }

        // 番地なし（建物名・フロア等が続く場合）
        return (street, string.Empty, afterStreet);
    }

    private async Task<JaRootResponse> LoadJaRootAsync(CancellationToken ct) {
        if (this._jaRoot is not null) {
            return this._jaRoot;
        }

        var path = Path.Combine(this._dataDir, "ja.json");
        this._logger.LogDebug("都道府県データを読み込み中: {Path}", path);

        this._jaRoot = await LoadJsonAsync<JaRootResponse>(path, ct)
            ?? throw new InvalidOperationException($"都道府県データの読み込みに失敗しました: {path}");

        return this._jaRoot;
    }

    private static async Task<T?> LoadJsonAsync<T>(string path, CancellationToken ct) {
        if (!File.Exists(path)) {
            return default;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct);
    }

    // -------------------------------------------------------
    // 内部JSONモデル（DataBuilderのModelsとは分離）
    // 座標は decimal で直接読む（double から変換すると、.NET 11 では 139.6917 が 139.69169999… になる）
    // -------------------------------------------------------
    private sealed class JaRootResponse {
        public List<JaPrefecture> Data { get; init; } = [];
    }
    private sealed class JaPrefecture {
        public int Code { get; init; }
        public string Pref { get; init; } = string.Empty;
        public decimal[] Point { get; init; } = [];
        public List<JaCity> Cities { get; init; } = [];
    }
    private sealed class JaCity {
        public int Code { get; init; }
        public string? County { get; init; }
        public string City { get; init; } = string.Empty;
        public string? Ward { get; init; }
        public decimal[] Point { get; init; } = [];
    }
    private sealed class TownRootResponse {
        public List<TownEntry> Data { get; init; } = [];
    }
    private sealed class TownEntry {
        [JsonPropertyName("oaza_cho")]
        public string? OazaCho { get; init; }

        [JsonPropertyName("chome")]
        public string? Chome { get; init; }

        [JsonPropertyName("chome_n")]
        public int? ChomeN { get; init; }

        [JsonPropertyName("koaza")]
        public string? Koaza { get; init; }

        public decimal[]? Point { get; init; }
    }
}
