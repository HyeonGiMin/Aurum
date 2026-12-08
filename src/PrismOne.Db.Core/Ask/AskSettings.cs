using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PrismOne.Db.Core.Ask;

/// <summary>
/// Ask 패널 설정 (~/.prismone-studio/ask.json). 패널은 사용자의 Claude Code(<c>claude</c> CLI)를 띄워
/// 쓰므로 API 키는 없다 — Claude Code 에 로그인한 계정(구독)으로 돈다.
/// </summary>
public sealed record AskSettings
{
    /// <summary>claude 실행 파일 경로. 비우면 흔한 설치 위치와 PATH 에서 찾는다.</summary>
    public string? ClaudePath { get; init; }

    /// <summary>모델 (sonnet · opus · 전체 이름). 비우면 Claude Code 의 기본 모델.</summary>
    public string? Model { get; init; }

    /// <summary>low · medium · high — 낮을수록 빠르다. 대화형이라 medium 이 기본.</summary>
    public string Effort { get; init; } = "medium";

    /// <summary>
    /// 마지막으로 보고 있던 탭 (다음 실행 때 그대로 연다). 예전 파일의 <c>"Mode"</c> 도 읽는다.
    /// </summary>
    public AskMode Tab { get; init; } = AskMode.Sql;

    /// <summary>
    /// 조회 결과 행을 Claude 에게 보낼지. 기본은 끔 — 켜지 않으면 컬럼·행 수만 보낸다
    /// (스키마는 항상 보낸다). "데이터 질문" 탭에서만 의미가 있다.
    /// </summary>
    public bool SendResultRows { get; init; }

    private static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".prismone-studio", "ask.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AskSettings Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            return File.Exists(file) ? Parse(File.ReadAllText(file)) : new AskSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AskSettings();
        }
    }

    /// <summary>
    /// 설정 JSON 읽기. 탭이 토글이던 때의 파일은 <c>"Mode"</c> 에 같은 값("Sql"/"Agent")을 담고 있어
    /// <c>"Tab"</c> 이 없으면 그것을 쓴다. 깨진 파일·모르는 값은 기본값으로.
    /// </summary>
    public static AskSettings Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
                return new AskSettings();
            if (root.Remove("Mode", out var legacy) && !root.ContainsKey("Tab"))
                root["Tab"] = legacy;
            return root.Deserialize<AskSettings>(JsonOptions) ?? new AskSettings();
        }
        catch (JsonException)
        {
            return new AskSettings();
        }
    }

    public void Save(string? path = null)
    {
        var file = path ?? DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, JsonOptions));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
