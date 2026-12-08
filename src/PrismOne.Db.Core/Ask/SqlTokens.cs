namespace PrismOne.Db.Core.Ask;

public enum SqlTokenKind { Plain, Keyword, String, Comment, Number }

public sealed record SqlToken(string Text, SqlTokenKind Kind);

/// <summary>
/// 답변 속 SQL 블록 색칠용 토큰 나누기 — 에디터 하이라이팅(SqlHighlighting)과 같은 규칙
/// (키워드 · '문자열' · -- 주석 · /* 주석 */ · 숫자). 실행용이 아니라 보기용이다.
/// </summary>
public static class SqlTokens
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "from", "where", "insert", "into", "values", "update", "set", "delete", "create", "alter",
        "drop", "table", "view", "index", "and", "or", "not", "null", "is", "in", "as", "on", "by", "order",
        "group", "having", "join", "left", "right", "inner", "outer", "full", "cross", "union", "all",
        "distinct", "limit", "offset", "fetch", "first", "rows", "only", "between", "like", "ilike", "exists",
        "case", "when", "then", "else", "end", "with", "recursive", "returning", "using", "partition", "over",
        "asc", "desc", "interval", "date", "timestamp", "true", "false", "cast", "count", "sum", "avg", "min",
        "max", "coalesce", "nulls", "commit", "rollback", "explain", "analyze", "extract",
    };

    public static IReadOnlyList<SqlToken> Tokenize(string sql)
    {
        var tokens = new List<SqlToken>();
        var plain = new System.Text.StringBuilder();
        var i = 0;

        void Emit(string text, SqlTokenKind kind)
        {
            if (plain.Length > 0)
            {
                tokens.Add(new SqlToken(plain.ToString(), SqlTokenKind.Plain));
                plain.Clear();
            }
            tokens.Add(new SqlToken(text, kind));
        }

        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var end = sql.IndexOf('\n', i);
                end = end < 0 ? sql.Length : end;
                Emit(sql[i..end], SqlTokenKind.Comment);
                i = end;
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? sql.Length : end + 2;
                Emit(sql[i..end], SqlTokenKind.Comment);
                i = end;
            }
            else if (c == '\'')
            {
                var end = i + 1;
                while (end < sql.Length)
                {
                    if (sql[end] == '\'' && end + 1 < sql.Length && sql[end + 1] == '\'')
                        end += 2;   // '' 이스케이프
                    else if (sql[end] == '\'')
                        break;
                    else
                        end++;
                }
                end = Math.Min(end + 1, sql.Length);
                Emit(sql[i..end], SqlTokenKind.String);
                i = end;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var end = i;
                while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] is '_' or '$'))
                    end++;
                var word = sql[i..end];
                // 점 뒤의 단어(별칭.컬럼)는 컬럼 이름이다 — 키워드처럼 칠하지 않는다
                var afterDot = i > 0 && sql[i - 1] == '.';
                if (!afterDot && Keywords.Contains(word))
                    Emit(word, SqlTokenKind.Keyword);
                else
                    plain.Append(word);
                i = end;
            }
            else if (char.IsDigit(c))
            {
                var end = i;
                while (end < sql.Length && (char.IsDigit(sql[end]) || sql[end] == '.'))
                    end++;
                Emit(sql[i..end], SqlTokenKind.Number);
                i = end;
            }
            else
            {
                plain.Append(c);
                i++;
            }
        }
        if (plain.Length > 0)
            tokens.Add(new SqlToken(plain.ToString(), SqlTokenKind.Plain));
        return tokens;
    }
}
