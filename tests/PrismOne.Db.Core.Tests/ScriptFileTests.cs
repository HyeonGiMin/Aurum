using System.Text;

namespace PrismOne.Db.Core.Tests;

public sealed class ScriptFileTests
{
    private const string KoreanSql = "-- 환자 목록\nselect * from 환자 where 이름 = '홍길동';";

    [Fact]
    public void Decode_DetectsCp949_WhenBytesAreNotValidUtf8()
    {
        // Arrange — 예전 도구로 저장한 한글 스크립트
        var bytes = ScriptFile.Korean.GetBytes(KoreanSql);

        // Act
        var script = ScriptFile.Decode(bytes);

        // Assert
        Assert.Equal(KoreanSql, script.Text);
        Assert.Equal(ScriptFile.KoreanCodePage, script.Encoding.CodePage);
        Assert.Equal("CP949", ScriptFile.Label(script.Encoding));
    }

    [Fact]
    public void Decode_KeepsUtf8WithoutBom()
    {
        var script = ScriptFile.Decode(Encoding.UTF8.GetBytes(KoreanSql));

        Assert.Equal(KoreanSql, script.Text);
        Assert.Equal("UTF-8", ScriptFile.Label(script.Encoding));
    }

    [Fact]
    public void Decode_StripsUtf8Bom_AndEncodeWritesItBack()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(KoreanSql)];

        var script = ScriptFile.Decode(bytes);

        Assert.Equal(KoreanSql, script.Text);
        Assert.Equal("UTF-8 BOM", ScriptFile.Label(script.Encoding));
        Assert.Equal(bytes, ScriptFile.Encode(script.Text, script.Encoding));
    }

    [Fact]
    public void Decode_DetectsUtf16LittleEndianBom()
    {
        byte[] bytes = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(KoreanSql)];

        var script = ScriptFile.Decode(bytes);

        Assert.Equal(KoreanSql, script.Text);
        Assert.Equal(bytes, ScriptFile.Encode(script.Text, script.Encoding));
    }

    [Fact]
    public void Cp949_RoundTripsByteForByte()
    {
        var bytes = ScriptFile.Korean.GetBytes(KoreanSql);

        var script = ScriptFile.Decode(bytes);

        Assert.Equal(bytes, ScriptFile.Encode(script.Text, script.Encoding));
    }

    [Fact]
    public void EncodingForSave_FallsBackToUtf8_WhenCp949CannotHoldTheText()
    {
        var result = ScriptFile.EncodingForSave(KoreanSql + " -- 🚀", ScriptFile.Korean);

        Assert.Equal("UTF-8", ScriptFile.Label(result));
    }

    [Fact]
    public void EncodingForSave_KeepsCp949_WhenTextFits()
    {
        var result = ScriptFile.EncodingForSave(KoreanSql, ScriptFile.Korean);

        Assert.Equal(ScriptFile.KoreanCodePage, result.CodePage);
    }
}
