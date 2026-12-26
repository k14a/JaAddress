using JaAddress.Core.Models;

namespace JaAddress.Core.Services;

/// <summary>住所の解析結果。</summary>
public sealed class AddressParseResult {
    /// <summary>特定できた都道府県。</summary>
    public Prefecture Prefecture { get; init; } = null!;
    /// <summary>特定できた市区町村。</summary>
    public City City { get; init; } = null!;
    /// <summary>町字まで分割できた場合</summary>
    public Town? Town { get; init; }
    /// <summary>
    /// 京都市の通り名（SplitRemainder=true で、町字の前に通り名があった場合）。入力の表記（例: "烏丸通四条下る"）。
    /// </summary>
    public string? KyotoStreet { get; init; }
    /// <summary>
    /// 小字（SplitRemainder=true で町字のあとに小字があった場合）。辞書に一致した場合は辞書の表記
    /// （例: "字大地内"、"中島"）、辞書にない "字○○" は入力の表記。
    /// </summary>
    public string? Koaza { get; init; }
    /// <summary>1丁目、一丁目 など</summary>
    public string? Street { get; init; }
    /// <summary>2-3、２－３ など</summary>
    public string? Block { get; init; }
    /// <summary>SplitRemainder=falseの場合の町字以降</summary>
    public string Remainder { get; init; } = string.Empty;
    /// <summary>市区名省略の補正が行われた場合 true（例: "大宮区…" → "さいたま市大宮区…"）</summary>
    public bool Corrected { get; init; }
    /// <summary>BestEffort=true 時、元の入力文字列中で住所が始まった位置。通常は 0。</summary>
    public int Offset { get; init; }
}
