using System.Text.Json;

namespace PrismOne.Db.Core;

/// <summary>다시 열 수 있게 기억해 두는 Query 탭 하나 (세션 복원 · 닫은 탭 다시 열기).</summary>
public sealed record SessionTab(
    string Title, string Sql, string? FilePath = null, bool IsModified = false, bool IsPrivate = false,
    bool IsPinned = false);

/// <summary>
/// 앱을 껐다 켜도 Query 탭이 그대로 돌아오게 하는 저장소 (VS Code 의 hot exit 와 같은 생각) —
/// 열린 탭의 이름·SQL·파일 경로와 최근 연 스크립트 목록.
/// 파일: <c>~/.prismone-studio/session.json</c>.
/// </summary>
public sealed record TabSession
{
    public const int MaxRecentFiles = 10;

    public IReadOnlyList<SessionTab> Tabs { get; init; } = [];
    public int ActiveIndex { get; init; }
    public IReadOnlyList<string> RecentFiles { get; init; } = [];

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".prismone-studio", "session.json");

    /// <summary>파일이 없거나 깨졌으면 빈 세션 — 복원 실패로 앱이 못 뜨면 안 된다.</summary>
    public static TabSession Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<TabSession>(File.ReadAllText(path)) ?? new TabSession()
                : new TabSession();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new TabSession();
        }
    }

    /// <summary>임시 파일에 쓴 뒤 바꿔 끼운다 — 쓰는 도중 앱이 죽어도 이전 세션은 남는다.</summary>
    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>최근 목록 맨 앞에 넣는다 (같은 경로는 하나만, 대소문자 무시, 최대 <see cref="MaxRecentFiles"/>).</summary>
    public static IReadOnlyList<string> PushRecent(IReadOnlyList<string> recent, string path) =>
        [path, .. recent.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).Take(MaxRecentFiles - 1)];

    /// <summary>최근 목록에서 뺀다 (지워진 파일을 눌렀을 때).</summary>
    public static IReadOnlyList<string> RemoveRecent(IReadOnlyList<string> recent, string path) =>
        [.. recent.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))];
}
