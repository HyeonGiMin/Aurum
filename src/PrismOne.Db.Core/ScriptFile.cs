using System.Text;

namespace PrismOne.Db.Core;

/// <summary>읽은 스크립트 — 내용과, 다시 쓸 때 쓸 원래 인코딩.</summary>
public sealed record ScriptText(string Text, Encoding Encoding);

/// <summary>
/// .sql 스크립트 읽기·쓰기 — 인코딩을 알아내 그대로 되돌려 쓴다.
/// 예전 도구(Golden·Toad 등)로 만든 한글 스크립트는 CP949 인 경우가 많은데, UTF-8 로만 읽으면
/// 깨진 채 열리고 Ctrl+S 한 번에 깨진 내용으로 덮어써진다.
/// 판별 순서: BOM(UTF-8 / UTF-16) → 엄격한 UTF-8 → CP949.
/// </summary>
public static class ScriptFile
{
    public const int KoreanCodePage = 949;

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    static ScriptFile() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding Korean => Encoding.GetEncoding(KoreanCodePage);

    public static ScriptText Decode(byte[] bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..])
            return new ScriptText(Utf8Bom.GetString(bytes, 3, bytes.Length - 3), Utf8Bom);
        if (bytes is [0xFF, 0xFE, ..])
            return new ScriptText(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), Encoding.Unicode);
        if (bytes is [0xFE, 0xFF, ..])
            return new ScriptText(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), Encoding.BigEndianUnicode);
        try
        {
            return new ScriptText(StrictUtf8.GetString(bytes), Utf8NoBom);
        }
        catch (DecoderFallbackException)
        {
            return new ScriptText(Korean.GetString(bytes), Korean);
        }
    }

    /// <summary>BOM 이 있는 인코딩이면 BOM 까지 붙여서.</summary>
    public static byte[] Encode(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    /// <summary>
    /// 저장에 쓸 인코딩 — 원래 인코딩이 이 글을 다 담지 못하면(CP949 에 이모지 등) UTF-8 로 바꾼다.
    /// 그대로 쓰면 그 글자들이 '?' 로 조용히 바뀐다.
    /// </summary>
    public static Encoding EncodingForSave(string text, Encoding original)
    {
        if (original is UTF8Encoding or UnicodeEncoding)
            return original;
        var strict = Encoding.GetEncoding(original.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        try
        {
            strict.GetBytes(text);
            return original;
        }
        catch (EncoderFallbackException)
        {
            return Utf8NoBom;
        }
    }

    public static ScriptText Read(string path) => Decode(File.ReadAllBytes(path));

    public static async Task<ScriptText> ReadAsync(string path, CancellationToken ct = default) =>
        Decode(await File.ReadAllBytesAsync(path, ct));

    public static Task WriteAsync(string path, string text, Encoding encoding, CancellationToken ct = default) =>
        File.WriteAllBytesAsync(path, Encode(text, encoding), ct);

    /// <summary>상태 표시용 이름.</summary>
    public static string Label(Encoding encoding) => encoding.CodePage switch
    {
        65001 => encoding.GetPreamble().Length > 0 ? "UTF-8 BOM" : "UTF-8",
        KoreanCodePage => "CP949",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        _ => encoding.WebName,
    };
}
