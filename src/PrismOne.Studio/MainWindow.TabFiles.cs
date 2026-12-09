using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PrismOne.Db.Core;

namespace PrismOne.Studio;

/// <summary>
/// Query 탭과 파일 — 열기·저장(Ctrl+S 는 붙은 파일에 바로), 최근 스크립트, 다른 곳에서 바뀐 파일 다시 읽기,
/// 그리고 앱을 다시 켜면 탭이 돌아오는 세션 복원 (<see cref="TabSession"/>).
/// </summary>
public partial class MainWindow
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan SessionAutosaveInterval = TimeSpan.FromSeconds(30);

    /// <summary>스크린샷 하니스는 사용자 파일(세션)을 읽지도 쓰지도 않는다.</summary>
    private static bool IsShotMode => Environment.GetEnvironmentVariable("IAPDM_SHOT_DIR") is not null;

    private TabSession _tabSession = IsShotMode ? new TabSession() : TabSession.Load(TabSession.DefaultPath);
    private bool _sessionDirty;          // 최근 목록처럼 탭 말고 바뀐 것이 있어 꼭 써야 할 때
    private bool _closeConfirmed;
    private bool _closePrompting;       // 종료 확인 창이 떠 있는 동안 ✕ 를 또 눌러도 창이 겹치지 않게
    private bool _checkingExternalChanges;

    private void HookTabFiles()
    {
        Closing += OnMainWindowClosing;
        Activated += OnMainWindowActivated;
        RebuildRecentMenu();
        if (IsShotMode)
            return;
        // 앱이 갑자기 죽어도 잃는 것이 30초 안쪽이 되게
        var autosave = new DispatcherTimer { Interval = SessionAutosaveInterval };
        autosave.Tick += (_, _) => SaveSession();
        autosave.Start();
    }

    // ---------- 열기 ----------

    private static readonly FilePickerFileType SqlFileType = new("SQL Script") { Patterns = ["*.sql"] };

    private async void OnMenuOpen(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Script",
            FileTypeFilter = [SqlFileType],
            AllowMultiple = true,
        });
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
            {
                await OpenScriptPathAsync(path);
                continue;
            }
            // 로컬 경로가 없는 저장소 — 내용만 연다 (Ctrl+S 는 저장 창)
            try
            {
                await using var stream = await file.OpenReadAsync();
                using var reader = new StreamReader(stream);
                await NewTabAsync(null, file.Name, await reader.ReadToEndAsync());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusLabel.Text = $"Open failed: {ex.Message}";
            }
        }
    }

    /// <summary>스크립트를 연다 — 이미 열린 파일이면 그 탭으로 간다. 접속 전이어도 열린다 (로그온하면 붙는다).</summary>
    private async Task OpenScriptPathAsync(string path)
    {
        if (_tabs.FirstOrDefault(t => t.Content is QueryTabView v && SamePath(v.FilePath, path)) is { } open)
        {
            QueryTabs.SelectedItem = open;
            RememberRecent(path);
            return;
        }
        try
        {
            var sql = await File.ReadAllTextAsync(path);
            var view = await NewTabAsync(null, Path.GetFileName(path), sql);
            AttachTabFile(view, path, saved: true);
            RememberRecent(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(path))
                ForgetRecent(path);
            StatusLabel.Text = $"Open failed: {ex.Message}";
            Toast.Show(this, "열지 못했습니다", Path.GetFileName(path));
        }
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>탭을 파일에 붙인다. saved 면 지금 내용을 저장된 상태로 본다.</summary>
    private void AttachTabFile(QueryTabView view, string? path, bool saved)
    {
        view.FilePath = path;
        view.FileStamp = path is not null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        if (saved)
            view.MarkSaved();
        else
            view.MarkUnsaved();   // 디스크와 다르다 — 편집 기록과 무관하게 ● 와 닫기 전 확인이 걸리게
        if (_tabs.FirstOrDefault(t => ReferenceEquals(t.Content, view)) is { } item)
            RefreshTabState(item, view);
    }

    /// <summary>되살린 탭(세션·워크스페이스·닫은 탭) — SQL 이 디스크 파일과 같을 때만 "저장됨", 다르면 ● 로 남긴다.</summary>
    private void AttachFileSnapshot(QueryTabView view, string path, string sql)
    {
        bool sameAsDisk;
        try
        {
            sameAsDisk = File.Exists(path) && File.ReadAllText(path) == sql;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sameAsDisk = false;   // 못 읽으면 바뀐 것으로 본다 — 저장하면 다시 쓴다
        }
        AttachTabFile(view, path, saved: sameAsDisk);
    }

    private void AttachWorkspaceFile(QueryTabView view, WorkspaceTab tab)
    {
        if (tab.FilePath is { } path)
            AttachFileSnapshot(view, path, tab.Sql);
    }

    // ---------- 저장 ----------

    /// <summary>
    /// 파일에 붙은 탭은 그 파일에 바로 쓰고(Ctrl+S), 아니면(또는 saveAs) 저장 창을 띄운다. 성공하면 true.
    /// </summary>
    private async Task<bool> SaveTabAsync(TabItem item, QueryTabView view, bool saveAs)
    {
        try
        {
            if (!saveAs && view.FilePath is { } path)
            {
                await File.WriteAllTextAsync(path, view.GetSql(), Utf8NoBom);
                CompleteSave(item, view, path, Path.GetFileName(path), rename: false);
                return true;
            }

            var suggested = view.FilePath is { } current ? Path.GetFileName(current) : TabTitle(item, "script");
            if (!suggested.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                suggested += ".sql";
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Script As",
                SuggestedFileName = suggested,
                DefaultExtension = "sql",
                FileTypeChoices = [SqlFileType],
            });
            if (file is null)
                return false;
            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, Utf8NoBom))
                await writer.WriteAsync(view.GetSql());
            CompleteSave(item, view, file.TryGetLocalPath(), file.Name, rename: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusLabel.Text = $"Save failed: {ex.Message}";
            Toast.Show(this, "저장 실패", ex.Message);
            return false;
        }
    }

    private void CompleteSave(TabItem item, QueryTabView view, string? path, string fileName, bool rename)
    {
        AttachTabFile(view, path, saved: true);
        if (rename)
            item.Header = fileName;
        if (path is not null)
            RememberRecent(path);
        StatusLabel.Text = $"Saved {path ?? fileName}";
        Toast.Show(this, "저장 완료", fileName);
    }

    private async void OnMenuSave(object? sender, RoutedEventArgs e)
    {
        if (QueryTabs.SelectedItem is TabItem { Content: QueryTabView view } item)
            await SaveTabAsync(item, view, saveAs: false);
    }

    private async void OnMenuSaveAs(object? sender, RoutedEventArgs e)
    {
        if (QueryTabs.SelectedItem is TabItem { Content: QueryTabView view } item)
            await SaveTabAsync(item, view, saveAs: true);
    }

    /// <summary>파일 관리자에서 그 파일을 골라 보여 준다.</summary>
    private void RevealInFolder(string path)
    {
        try
        {
            ProcessStartInfo start;
            if (OperatingSystem.IsWindows())
                start = new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"");   // explorer 는 이 꼴만 알아듣는다
            else if (OperatingSystem.IsMacOS())
                start = new ProcessStartInfo("open") { ArgumentList = { "-R", path } };
            else
                start = new ProcessStartInfo("xdg-open") { ArgumentList = { Path.GetDirectoryName(path) ?? path } };
            start.UseShellExecute = false;
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            StatusLabel.Text = $"폴더를 열지 못했습니다: {ex.Message}";
        }
    }

    // ---------- 최근 스크립트 ----------

    private void RememberRecent(string path)
    {
        _tabSession = _tabSession with { RecentFiles = TabSession.PushRecent(_tabSession.RecentFiles, path) };
        _sessionDirty = true;
        RebuildRecentMenu();
    }

    private void ForgetRecent(string path)
    {
        _tabSession = _tabSession with { RecentFiles = TabSession.RemoveRecent(_tabSession.RecentFiles, path) };
        _sessionDirty = true;
        RebuildRecentMenu();
    }

    private void RebuildRecentMenu()
    {
        RecentScriptsMenu.Items.Clear();
        var recent = _tabSession.RecentFiles;
        if (recent.Count == 0)
        {
            RecentScriptsMenu.Items.Add(new MenuItem { Header = "(최근 스크립트 없음)", IsEnabled = false });
            return;
        }
        for (var i = 0; i < recent.Count; i++)
        {
            var path = recent[i];
            var item = new MenuItem { Header = $"{i + 1}  {MenuText(Path.GetFileName(path))}" };
            ToolTip.SetTip(item, path);
            item.Click += async (_, _) => await OpenScriptPathAsync(path);
            RecentScriptsMenu.Items.Add(item);
        }
        RecentScriptsMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear Recent" };
        clear.Click += (_, _) =>
        {
            _tabSession = _tabSession with { RecentFiles = [] };
            _sessionDirty = true;
            RebuildRecentMenu();
        };
        RecentScriptsMenu.Items.Add(clear);
    }

    // ---------- 다른 곳에서 바뀐 파일 ----------

    /// <summary>창으로 돌아올 때 — 다른 편집기에서 고친 파일은 다시 읽는다 (이 탭에 저장 안 한 변경이 있으면 묻는다).</summary>
    private async void OnMainWindowActivated(object? sender, EventArgs e)
    {
        if (_checkingExternalChanges)
            return;
        _checkingExternalChanges = true;   // 확인 창이 떴다 닫히면 다시 Activated 가 온다
        try
        {
            foreach (var item in _tabs.ToList())
            {
                if (item.Content is QueryTabView view)
                    await ReloadIfChangedOnDiskAsync(item, view);
            }
        }
        finally
        {
            _checkingExternalChanges = false;
        }
    }

    private async Task ReloadIfChangedOnDiskAsync(TabItem item, QueryTabView view)
    {
        if (view.FilePath is not { } path || view.FileStamp is not { } stamp)
            return;
        string disk;
        try
        {
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) == stamp)
                return;
            view.FileStamp = File.GetLastWriteTimeUtc(path);   // 한 번 바뀐 것은 한 번만 묻는다
            disk = await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (disk == view.GetSql())
        {
            view.MarkSaved();
            return;
        }
        var name = Path.GetFileName(path);
        if (view.IsModified)
        {
            QueryTabs.SelectedItem = item;
            if (!await ConfirmAsync($"'{name}' 이(가) 다른 곳에서 바뀌었습니다.\n" +
                                    "디스크의 내용으로 다시 읽을까요? (이 탭의 저장 안 한 변경은 Ctrl+Z 로 되돌릴 수 있습니다)"))
                return;
        }
        view.ReplaceSqlUndoable(disk);
        view.MarkSaved();
        Toast.Show(this, "다시 읽음", $"{name} — 다른 곳에서 바뀐 내용");
    }

    // ---------- 세션 (다시 켜면 탭이 돌아온다) ----------

    /// <summary>시작할 때 — 지난 탭을 되살렸으면 true.</summary>
    private async Task<bool> RestoreSessionAsync()
    {
        if (IsShotMode || !_options.RestoreTabsOnStartup || _tabSession.Tabs.Count == 0)
            return false;
        foreach (var tab in _tabSession.Tabs)
            await RestoreTabAsync(tab);
        _tabCounter = Math.Max(_tabCounter, HighestQueryNumber());
        QueryTabs.SelectedIndex = Math.Clamp(_tabSession.ActiveIndex, 0, _tabs.Count - 1);
        StatusLabel.Text = $"지난번 탭 {_tabSession.Tabs.Count}개를 되살렸습니다 — 로그온하면 접속에 붙습니다";
        return true;
    }

    /// <summary>"Query 7" 같은 이름의 가장 큰 번호 — 새 탭 이름이 되살린 탭과 겹치지 않게.</summary>
    private int HighestQueryNumber() =>
        _tabs.Select(t => TabTitle(t, ""))
             .Select(h => Regex.Match(h, @"^(?:Query|Private) (\d+)$"))
             .Where(m => m.Success)
             .Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : 0)
             .DefaultIfEmpty(0)
             .Max();

    /// <summary>
    /// 지금 탭들을 세션 파일에 쓴다 (빈 새 탭과 Claude 전용 탭은 뺀다). 바뀐 것이 없으면 쓰지 않는다.
    /// 쓰기에 실패하면 false — 종료할 때는 그러면 평소처럼 묻는다.
    /// </summary>
    private bool SaveSession()
    {
        if (IsShotMode)
            return true;
        var kept = _options.RestoreTabsOnStartup
            ? _tabs.Where(t => t.Content is QueryTabView v && !ReferenceEquals(t.Tag, ClaudeTabTag)
                               && (v.FilePath is not null || !string.IsNullOrWhiteSpace(v.GetSql())))
                   .ToList()
            : [];
        var next = _tabSession with
        {
            Tabs = [.. kept.Select(t => Snapshot(t, (QueryTabView)t.Content!))],
            ActiveIndex = QueryTabs.SelectedItem is TabItem selected ? Math.Max(0, kept.IndexOf(selected)) : 0,
        };
        if (!_sessionDirty && next.ActiveIndex == _tabSession.ActiveIndex && next.Tabs.SequenceEqual(_tabSession.Tabs))
            return true;
        try
        {
            next.Save(TabSession.DefaultPath);
            _tabSession = next;
            _sessionDirty = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusLabel.Text = $"탭 세션 저장 실패: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 끌 때 — 탭 복원이 켜져 있고 세션을 썼으면 묻지 않는다 (다음 실행에 그대로 돌아온다).
    /// 아니면 잃게 되는 것이 있을 때 한 번 묻는다: 저장 안 한 파일 탭, 그리고 세션 저장이
    /// 실패했다면 파일 없는 탭에 써 둔 SQL 까지.
    /// </summary>
    private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed)
            return;
        if (_closePrompting)
        {
            e.Cancel = true;
            return;
        }
        var sessionSaved = SaveSession();
        if (sessionSaved && _options.RestoreTabsOnStartup)
            return;
        var lost = _tabs
            .Where(t => t.Content is QueryTabView v
                        && (HasUnsavedFile(v) || (!sessionSaved && v.FilePath is null && !string.IsNullOrWhiteSpace(v.GetSql()))))
            .Select(t => TabTitle(t, "Query"))
            .ToList();
        if (lost.Count == 0)
            return;
        e.Cancel = true;
        var list = string.Join(", ", lost.Take(5)) + (lost.Count > 5 ? " …" : "");
        var why = sessionSaved ? "" : "\n(탭 세션을 저장하지 못해 다음 실행에 돌아오지 않습니다)";
        _closePrompting = true;
        try
        {
            if (!await ConfirmAsync($"저장하지 않은 탭이 {lost.Count}개 있습니다: {list}{why}\n저장하지 않고 종료할까요?"))
                return;
        }
        finally
        {
            _closePrompting = false;
        }
        _closeConfirmed = true;
        Close();
    }
}
