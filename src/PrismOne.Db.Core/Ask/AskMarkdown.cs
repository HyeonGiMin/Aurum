using System.Text.RegularExpressions;

namespace PrismOne.Db.Core.Ask;

/// <summary>인라인 조각 — 보통 글 · 굵게 · `코드`.</summary>
public enum AskInlineKind { Text, Bold, Code }

public sealed record AskInline(string Text, AskInlineKind Kind);

/// <summary>답변 블록.</summary>
public abstract record AskBlock;

public sealed record AskParagraph(IReadOnlyList<AskInline> Inlines) : AskBlock;

public sealed record AskHeading(int Level, IReadOnlyList<AskInline> Inlines) : AskBlock;

/// <summary>목록 한 항목. <see cref="Marker"/> 는 "•" 또는 "1." 처럼 그릴 글자.</summary>
public sealed record AskListItem(string Marker, int Indent, IReadOnlyList<AskInline> Inlines) : AskBlock;

public sealed record AskCode(string Code, string? Language) : AskBlock;

public sealed record AskTable(IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows) : AskBlock
{
    /// <summary>가장 긴 줄의 칸 수 (머리 포함).</summary>
    public int ColumnCount => Math.Max(Header.Count, Rows.Count == 0 ? 0 : Rows.Max(r => r.Count));

    /// <summary>
    /// 그 열의 값이 전부 숫자인지 (빈 칸은 건너뛴다) — 숫자 열은 오른쪽으로 맞춰 그린다.
    /// "1,234" · "-3.5" · "42%" · "**9**" 같은 표기도 숫자로 본다.
    /// </summary>
    public bool IsNumericColumn(int column)
    {
        var any = false;
        foreach (var row in Rows)
        {
            var cell = column < row.Count ? row[column].Trim().Trim('*', '`') : "";
            if (cell.Length == 0)
                continue;
            if (!decimal.TryParse(cell.TrimEnd('%'),
                    System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _))
                return false;
            any = true;
        }
        return any;
    }
}

/// <summary>
/// Claude 답변용 작은 마크다운 해석기 — 패널에 그릴 만큼만 (문단·제목·목록·표·코드블록, 굵게·인라인 코드).
/// 링크·이미지·인용은 글자 그대로 둔다. 외부 라이브러리를 들이지 않으려고 직접 둔다.
/// </summary>
public static partial class AskMarkdown
{
    public static IReadOnlyList<AskBlock> Parse(string text)
    {
        var blocks = new List<AskBlock>();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0)
                return;
            blocks.Add(new AskParagraph(Inlines(string.Join("\n", paragraph))));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // ``` 코드 블록 — 닫히지 않으면 끝까지 코드
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var language = trimmed[3..].Trim();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal); i++)
                    code.Add(lines[i]);
                blocks.Add(new AskCode(string.Join("\n", code), language.Length > 0 ? language : null));
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (HeadingRegex().Match(trimmed) is { Success: true } heading)
            {
                FlushParagraph();
                blocks.Add(new AskHeading(heading.Groups[1].Length, Inlines(heading.Groups[2].Value)));
                continue;
            }

            // 표: | a | b | 다음 줄이 |---|---|
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && SeparatorRegex().IsMatch(lines[i + 1].Trim()))
            {
                FlushParagraph();
                var header = Cells(trimmed);
                var rows = new List<IReadOnlyList<string>>();
                for (i += 2; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                    rows.Add(Cells(lines[i].Trim()));
                i--;
                blocks.Add(new AskTable(header, rows));
                continue;
            }

            if (BulletRegex().Match(line) is { Success: true } bullet)
            {
                FlushParagraph();
                blocks.Add(new AskListItem("•", bullet.Groups[1].Length / 2, Inlines(bullet.Groups[2].Value)));
                continue;
            }

            if (NumberedRegex().Match(line) is { Success: true } numbered)
            {
                FlushParagraph();
                blocks.Add(new AskListItem(numbered.Groups[2].Value + ".", numbered.Groups[1].Length / 2,
                    Inlines(numbered.Groups[3].Value)));
                continue;
            }

            paragraph.Add(trimmed);
        }
        FlushParagraph();
        return blocks;
    }

    /// <summary>**굵게** 와 `코드` 를 나눈다. 짝이 안 맞는 표시는 글자 그대로 둔다.</summary>
    public static IReadOnlyList<AskInline> Inlines(string text)
    {
        var result = new List<AskInline>();
        var last = 0;
        foreach (Match m in InlineRegex().Matches(text))
        {
            if (m.Index > last)
                result.Add(new AskInline(text[last..m.Index], AskInlineKind.Text));
            result.Add(m.Groups["code"].Success
                ? new AskInline(m.Groups["code"].Value, AskInlineKind.Code)
                : new AskInline(m.Groups["bold"].Value, AskInlineKind.Bold));
            last = m.Index + m.Length;
        }
        if (last < text.Length)
            result.Add(new AskInline(text[last..], AskInlineKind.Text));
        return result;
    }

    private static IReadOnlyList<string> Cells(string row) =>
        row.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToList();

    [GeneratedRegex(@"^(#{1,4})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"^(\s*)[-*]\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex NumberedRegex();

    [GeneratedRegex(@"`(?<code>[^`]+)`|\*\*(?<bold>[^*]+)\*\*")]
    private static partial Regex InlineRegex();
}
