using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HerdrLauncher;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new LauncherForm(Settings.LocalFile, ConnectionLists.Ssh));
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            MessageBox.Show(error.Message, "設定を読み込めません", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal static class Remote
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string Ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
    private static readonly string Script = ReadScript();

    private static string ReadScript()
    {
        using var stream = typeof(Remote).Assembly.GetManifestResourceStream("HerdrLauncher.remote.py")
            ?? throw new InvalidOperationException("リモート処理が見つかりません。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Command(object request)
    {
        // The script is also embedded in Windows Terminal's encoded PowerShell command.
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(Script));
        var script = Convert.ToBase64String(compressed.ToArray());
        var data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, Json));
        // Avoid embedded double quotes in the native argument passed by Windows PowerShell.
        const string decoder = "exec(__import__(bytes([103,122,105,112]).decode()).decompress(__import__(bytes([98,97,115,101,54,52]).decode()).b64decode(__import__(bytes([115,121,115]).decode()).argv.pop(1))))";
        return $"python3 -c '{decoder}' {script} {data}";
    }

    internal static async Task<T> Query<T>(Settings settings, object request, CancellationToken closing, int timeoutSeconds = 15)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closing);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var info = new ProcessStartInfo(Ssh)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                     "-o", "ConnectTimeout=8", settings.Host, Command(request) })
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new IOException("SSH を起動できません。");
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);

        try
        {
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
                throw new IOException(Explain((await stderr).Trim(), process.ExitCode));
            return JsonSerializer.Deserialize<T>(await stdout, Json)
                ?? throw new JsonException("SSH の応答が空です。");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            if (closing.IsCancellationRequested)
                throw;
            throw new TimeoutException("SSH の処理がタイムアウトしました。");
        }
    }

    internal static async Task<Snapshot> Sessions(Settings settings, CancellationToken token)
    {
        var data = await Query<Snapshot>(settings, new { action = "sessions" }, token);
        if (data.Sessions is null || data.Version is null || data.Sessions.Any(row => row?.Name is null))
            throw new JsonException("セッション一覧の形式が不正です。");
        return data;
    }

    internal static Task<string[]> Projects(Settings settings, CancellationToken token) =>
        Query<string[]>(settings, new { action = "projects", root = settings.Root }, token);

    internal static Task<ProjectCreation> CreateProject(Settings settings, string name, CancellationToken token) =>
        Query<ProjectCreation>(settings, new { action = "create_project", root = settings.Root, name }, token);

    internal static Task<ProjectCheck> CheckProject(Settings settings, string project, CancellationToken token) =>
        Query<ProjectCheck>(settings, new { action = "check_project", root = settings.Root, project }, token);

    internal static bool IsQueryError(Exception error) =>
        error is Win32Exception or IOException or TimeoutException or JsonException or OperationCanceledException;

    private static string Explain(string stderr, int exitCode)
    {
        if (stderr.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase))
            return "ホスト鍵が変更されました。接続先の指紋を確認してください。\n" + stderr;
        if (stderr.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
            return "ホスト鍵を検証できません。通常の端末で接続先の指紋を確認してください。\n" + stderr;
        if (stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) && exitCode == 255)
            return "SSH 認証に失敗しました。鍵または ssh-agent を確認してください。\n" + stderr;
        return $"SSH または WSL 側の処理が終了しました (終了コード {exitCode})。\n{stderr}";
    }

    internal static void OpenTerminal(Settings settings, object request)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var command = $"& {Quote(Ssh)} '-t' '-o' 'BatchMode=no' '-o' 'StrictHostKeyChecking=yes' '-o' 'ConnectTimeout=8' "
            + $"{Quote(settings.Host)} {Quote(Command(request))}\n"
            + """
              if ($LASTEXITCODE -eq 0) { exit 0 }
              Write-Host "SSH または herdr が終了しました。上の出力を確認してください。"
              [void](Read-Host "Enter で閉じる")
              exit 1
              """;
        var payload = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var info = new ProcessStartInfo("wt.exe") { UseShellExecute = false };
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        foreach (var arg in new[] { "-w", "new", "new-tab", powershell, "-NoLogo", "-NoProfile",
                     "-EncodedCommand", payload })
            info.ArgumentList.Add(arg);
        using var terminal = Process.Start(info) ?? throw new IOException("Windows Terminal を起動できません。");
    }
}

internal sealed record Session(string Name, bool Running, string? ConnectionError, bool Default = false)
{
    internal bool CanDelete => !Running && ConnectionError is null && !Default && Name != "default";

    public override string ToString() =>
        $"{Name}  [{(Running ? "稼働中" : ConnectionError is null ? "停止済み" : "判定不能")}]";
}

internal sealed record Snapshot(Session[] Sessions, bool CanAttach, bool CanStop, string Version, bool CanDelete = false);
internal sealed record SessionOperationResult(string Outcome);
internal sealed record ProjectCheck(string Outcome);
internal sealed record ProjectCreation(string Outcome, string? Path = null, string? Message = null);

internal sealed record ConnectionLists(
    Func<Settings, CancellationToken, Task<Snapshot>> Sessions,
    Func<Settings, CancellationToken, Task<string[]>> Projects,
    Func<Settings, string, CancellationToken, Task<ProjectCheck>>? CheckProject = null)
{
    internal static readonly ConnectionLists Ssh = new(Remote.Sessions, Remote.Projects, Remote.CheckProject);

    /// <summary>Fetches both lists with the draft settings without saving them. Returns the message to show.</summary>
    internal async Task<string> Test(Settings candidate, CancellationToken token)
    {
        try
        {
            var sessions = Sessions(candidate, token);
            var projects = Projects(candidate, token);
            await Task.WhenAll(sessions, projects);
            return "接続に成功し、セッション一覧と検索ルートを確認しました。";
        }
        catch (Exception error) when (Remote.IsQueryError(error))
        {
            return $"接続テストに失敗しました。\r\n{error.Message}";
        }
    }
}

internal sealed class LauncherForm : Form
{
    private readonly string settingsFile;
    private readonly ConnectionLists lists;
    private ProfileStore store;
    private Settings? settings;
    // The host whose sessions are listed. Tabs on the same host share the session list.
    private string? sessionsHost;
    private bool syncingTabs;
    private readonly Func<Settings, Session, bool> confirmDelete;
    private readonly Func<Settings, string, CancellationToken, Task<SessionOperationResult>> deleteSession;
    private CancellationTokenSource? activeRefresh;
    private readonly CancellationTokenSource closing = new();
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, ShowToolTips = true };
    private readonly Button addTab = new() { Text = "＋", AutoSize = true };
    // Connection settings of the selected tab, edited in place below the tabs.
    private readonly TextBox editHost = new() { Dock = DockStyle.Fill, AccessibleName = "SSH の Host 別名" };
    private readonly TextBox editRoot = new() { Dock = DockStyle.Fill, AccessibleName = "WSL の検索ルート" };
    private readonly Button testEdit = new() { Text = "接続テスト", AutoSize = true };
    private readonly Button saveEdit = new() { Text = "保存", AutoSize = true };
    private readonly Button cancelEdit = new() { Text = "キャンセル", AutoSize = true };
    private readonly TextBox editStatus = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "接続設定の状態"
    };
    private bool editorTesting;
    private readonly ListBox sessions = new() { Dock = DockStyle.Fill };
    private readonly ComboBox projects = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button options = new() { Text = "オプション", AutoSize = true };
    private readonly Button refresh = new() { Text = "更新", AutoSize = true };
    private readonly Button attach = new() { Text = "再接続", AutoSize = true, Enabled = false };
    private readonly Button stop = new() { Text = "セッションを閉じる", AutoSize = true, Enabled = false };
    private readonly Button delete = new() { Text = "セッションを削除", AutoSize = true, Enabled = false };
    private readonly Button openProject = new() { Text = "既存プロジェクトを開く", AutoSize = true, Enabled = false };
    private readonly Button newProject = new() { Text = "新規プロジェクト", AutoSize = true, Enabled = false };
    private readonly Action<Settings, object> openTerminal;
    private readonly Func<Settings, string?> askProjectName;
    private readonly Func<Settings, string, CancellationToken, Task<ProjectCreation>> createProject;
    private readonly TextBox status = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private bool busy;
    private bool canAttach;
    private bool canStop;
    private bool canDelete;
    private readonly Dictionary<string, string[]> pendingByHost = new(StringComparer.OrdinalIgnoreCase);

    private string[] PendingNames =>
        settings is not null && pendingByHost.TryGetValue(settings.Host, out var names) ? names : [];

    internal LauncherForm(string settingsFile, ConnectionLists lists,
        Func<Settings, Session, bool>? confirmDelete = null,
        Func<Settings, string, CancellationToken, Task<SessionOperationResult>>? deleteSession = null,
        Action<Settings, object>? openTerminal = null,
        Func<Settings, string?>? askProjectName = null,
        Func<Settings, string, CancellationToken, Task<ProjectCreation>>? createProject = null)
    {
        this.openTerminal = openTerminal ?? Remote.OpenTerminal;
        this.askProjectName = askProjectName ?? (target => NewProjectForm.Ask(this, target));
        this.createProject = createProject ?? Remote.CreateProject;
        this.settingsFile = settingsFile;
        this.lists = lists;
        this.confirmDelete = confirmDelete ?? ConfirmDelete;
        this.deleteSession = deleteSession ?? ((current, name, token) =>
            Remote.Query<SessionOperationResult>(current, new { action = "delete", name }, token));
        store = ProfileStore.Load(settingsFile);
        ApplyActiveProfile();
        ClientSize = new Size(620, 600);
        MinimumSize = new Size(460, 490);
        AutoScaleMode = AutoScaleMode.Dpi;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 105));
        tabs.AccessibleName = "接続タブ";
        addTab.AccessibleName = "接続タブを追加";
        layout.Controls.Add(tabs, 0, 0);
        layout.Controls.Add(addTab, 1, 0);
        AddWide(layout, ConnectionEditor(), 1);
        AddWide(layout, new Label { Text = "セッション", AutoSize = true }, 2);
        AddWide(layout, sessions, 3);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([refresh, attach, stop, delete, options]);
        AddWide(layout, buttons, 4);
        projects.AccessibleName = "プロジェクト";
        layout.Controls.Add(projects, 0, 5);
        var projectButtons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        projectButtons.Controls.AddRange([openProject, newProject]);
        layout.Controls.Add(projectButtons, 1, 5);
        AddWide(layout, status, 6);
        Controls.Add(layout);

        SyncTabs();
        UpdateButtons();
        Shown += async (_, _) =>
        {
            if (settings is null)
                await EditProfile(add: false);
            else
                await RefreshLists();
        };
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (!syncingTabs && tabs.SelectedIndex >= 0)
                await SelectProfile(tabs.SelectedIndex);
        };
        addTab.Click += async (_, _) => await EditProfile(add: true);
        options.Click += async (_, _) => await EditProfile(add: false);
        editHost.TextChanged += (_, _) => editStatus.Clear();
        editRoot.TextChanged += (_, _) => editStatus.Clear();
        testEdit.Click += async (_, _) => await TestEditor();
        saveEdit.Click += async (_, _) => await SaveEditor();
        cancelEdit.Click += (_, _) => CancelEditor();
        refresh.Click += async (_, _) => await RefreshLists();
        sessions.SelectedIndexChanged += (_, _) => UpdateButtons();
        projects.SelectedIndexChanged += (_, _) => UpdateButtons();
        attach.Click += (_, _) => AttachSelected();
        sessions.DoubleClick += (_, _) => AttachSelected();
        stop.Click += async (_, _) => await StopSelected();
        delete.Click += async (_, _) => await DeleteSelected();
        openProject.Click += async (_, _) => await OpenSelected();
        newProject.Click += async (_, _) => await CreateNewProject();
        FormClosed += (_, _) => closing.Cancel();
    }

    private static void AddWide(TableLayoutPanel panel, Control control, int row)
    {
        panel.Controls.Add(control, 0, row);
        panel.SetColumnSpan(control, 2);
    }

    private TableLayoutPanel ConnectionEditor()
    {
        var editor = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 4, Margin = new Padding(0, 0, 0, 6)
        };
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        var row = 0;
        foreach (var field in new[] { editHost, editRoot })
        {
            editor.Controls.Add(new Label { Text = field.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            editor.Controls.Add(field, 1, row++);
        }
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        buttons.Controls.AddRange([testEdit, saveEdit, cancelEdit]);
        editor.Controls.Add(buttons, 0, row);
        editor.SetColumnSpan(buttons, 2);
        editor.Controls.Add(editStatus, 0, row + 1);
        editor.SetColumnSpan(editStatus, 2);
        return editor;
    }

    private void LoadEditor()
    {
        editHost.Text = store.Active?.Host ?? "";
        editRoot.Text = store.Active?.Root ?? "";
        editStatus.Clear();
    }

    private Profile? ReadEditor()
    {
        if (store.Active is not { } active)
            return null;
        var candidate = active with { Host = editHost.Text.Trim(), Root = editRoot.Text };
        if (candidate.ValidationError is not { } problem)
            return candidate;
        editStatus.Text = problem;
        return null;
    }

    private async Task TestEditor()
    {
        if (!testEdit.Enabled || ReadEditor() is not { } candidate)
            return;

        // The tab and the draft stay fixed until the test ends. Nothing is saved.
        editorTesting = true;
        UpdateButtons();
        editStatus.Text = "接続をテスト中…";
        var message = await lists.Test(candidate.Connection, closing.Token);
        if (closing.IsCancellationRequested)
            return;
        editorTesting = false;
        editStatus.Text = message;
        UpdateButtons();
    }

    private async Task SaveEditor()
    {
        if (!saveEdit.Enabled || ReadEditor() is not { } candidate)
            return;

        // Only the selected tab changes. The other tabs are written back as loaded.
        var updated = store.Put(store.SelectedIndex, candidate);
        try
        {
            updated.Save(settingsFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            editStatus.Text = $"設定を保存できません。\r\n{error.Message}";
            return;
        }

        InterruptRefresh();
        busy = false;
        store = updated;
        SyncTabs();
        var saved = $"「{candidate.Name}」の接続設定を保存しました。";
        var activation = ActivateProfile(reloadSessions: true, saved);
        editStatus.Text = saved;
        await activation;
    }

    private void CancelEditor()
    {
        if (!cancelEdit.Enabled)
            return;
        LoadEditor();
        editStatus.Text = "保存済みの設定に戻しました。";
    }

    private void ApplyActiveProfile()
    {
        var active = store.Active;
        settings = active?.ValidationError is null ? active?.Connection : null;
        LoadEditor();
        Text = active is not null && settings is { } current
            ? $"herdr SSHランチャー — {active.Name}: {current.Host} · {current.Root}"
            : "herdr SSHランチャー — 接続先未設定";
    }

    private void SyncTabs()
    {
        syncingTabs = true;
        try
        {
            while (tabs.TabPages.Count > store.Profiles.Length)
                tabs.TabPages.RemoveAt(tabs.TabPages.Count - 1);
            while (tabs.TabPages.Count < store.Profiles.Length)
                tabs.TabPages.Add(new TabPage());
            for (var index = 0; index < store.Profiles.Length; index++)
            {
                var profile = store.Profiles[index];
                tabs.TabPages[index].Text = profile.Name;
                tabs.TabPages[index].ToolTipText = $"{profile.Host} · {profile.Root}";
            }
            if (store.SelectedIndex >= 0)
                tabs.SelectedIndex = store.SelectedIndex;
        }
        finally
        {
            syncingTabs = false;
        }
    }

    private void UpdateButtons()
    {
        var ready = !busy && settings is not null;
        // Tabs stay switchable while lists load, but not while a stop, delete or connection test is in progress.
        var switchable = !editorTesting && (!busy || activeRefresh is not null);
        options.Enabled = tabs.Enabled = addTab.Enabled = switchable;
        editHost.Enabled = editRoot.Enabled = testEdit.Enabled = saveEdit.Enabled = cancelEdit.Enabled =
            switchable && store.Profiles.Length > 0;
        refresh.Enabled = ready;
        attach.Enabled = ready && canAttach && sessions.SelectedItem is Session { Running: true };
        stop.Enabled = ready && canStop && sessions.SelectedItem is Session { Running: true };
        delete.Enabled = ready && canDelete && sessions.SelectedItem is Session { CanDelete: true };
        openProject.Enabled = ready && projects.SelectedItem is string && PendingNames.Length == 0;
        newProject.Enabled = ready && PendingNames.Length == 0;
    }

    private CancellationTokenSource? InterruptRefresh()
    {
        var interrupted = activeRefresh;
        activeRefresh = null;
        interrupted?.Cancel();
        return interrupted;
    }

    private async Task EditProfile(bool add)
    {
        if (!(add ? addTab : options).Enabled)
            return;

        var interrupted = InterruptRefresh();
        busy = true;
        UpdateButtons();

        var creating = add || store.Profiles.Length == 0;
        var index = creating ? store.Profiles.Length : store.SelectedIndex;
        var before = store;
        Profile? saved;
        using (var dialog = new OptionsForm(creating ? null : store.Active, add ? "接続タブを追加" : "接続オプション",
                   candidate => before.Put(index, candidate).Save(settingsFile), lists))
            saved = dialog.ShowDialog(this) == DialogResult.OK ? dialog.Saved : null;

        busy = false;
        if (saved is not null)
        {
            store = before.Put(index, saved);
            SyncTabs();
            // Editing a tab reloads both lists. A new tab on the listed host keeps the shared session list.
            await ActivateProfile(reloadSessions: !creating);
            return;
        }

        if (settings is null)
            status.Text = store.Profiles.Length == 0
                ? "オプションから接続先と検索ルートを設定してください。"
                : "このタブの接続先と検索ルートをオプションで設定してください。";
        UpdateButtons();
        if (interrupted is not null)
            await RefreshLists();
    }

    private async Task SelectProfile(int index)
    {
        if (index == store.SelectedIndex || index >= store.Profiles.Length)
            return;

        // A late response for the previous tab is discarded by the refresh identity check.
        InterruptRefresh();
        busy = false;
        store = store.Select(index);
        string? problem = null;
        try
        {
            store.Save(settingsFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            problem = $"選択中のタブを保存できません。\n{error.Message}";
        }
        await ActivateProfile(reloadSessions: false, problem);
    }

    private async Task ActivateProfile(bool reloadSessions, string? message = null)
    {
        ApplyActiveProfile();
        var shared = !reloadSessions && settings is { } current && sessionsHost is { } listed
            && string.Equals(listed, current.Host, StringComparison.OrdinalIgnoreCase);
        if (!shared)
        {
            sessions.Items.Clear();
            sessionsHost = null;
            canAttach = canStop = canDelete = false;
        }
        projects.Items.Clear();
        UpdateButtons();
        if (settings is null)
        {
            status.Text = (message is null ? "" : message + "\n") + "このタブの接続先と検索ルートをオプションで設定してください。";
            return;
        }
        await RefreshLists(message, includeSessions: !shared);
    }

    private async Task RefreshLists(string? operationMessage = null, bool includeSessions = true)
    {
        if (busy || settings is not { } current)
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        activeRefresh = request;
        busy = true;
        UpdateButtons();
        var selectedSession = (sessions.SelectedItem as Session)?.Name;
        var selectedProject = projects.SelectedItem as string;
        if (includeSessions)
        {
            sessions.Items.Clear();
            sessionsHost = null;
        }
        projects.Items.Clear();
        status.Text = operationMessage is null ? "一覧を取得中…" : $"{operationMessage}\n一覧を取得中…";
        var sessionQuery = includeSessions
            ? Read(() => lists.Sessions(current, request.Token))
            : Task.FromResult<(Snapshot? Data, string? Error)>((null, null));
        var projectQuery = Read(() => lists.Projects(current, request.Token));
        var (snapshot, sessionError) = await sessionQuery;
        var (projectNames, projectError) = await projectQuery;
        if (closing.IsCancellationRequested || !ReferenceEquals(activeRefresh, request))
            return;

        activeRefresh = null;
        UpdateButtons();

        var messages = new List<string>();
        if (operationMessage is not null)
            messages.Add(operationMessage);
        if (!includeSessions)
            // Same host: the session list stays; only the project candidates follow the tab.
            messages.Add($"同じ接続先のセッション一覧を表示しています。プロジェクト候補: {current.Root}");
        else if (snapshot is not null)
        {
            canStop = snapshot.CanStop;
            canDelete = snapshot.CanDelete;
            canAttach = snapshot.CanAttach;
            sessionsHost = current.Host;
            sessions.Items.AddRange(snapshot.Sessions);
            sessions.SelectedItem = snapshot.Sessions.FirstOrDefault(row => row.Name == selectedSession);
            messages.Add(snapshot.Sessions.Any(row => row.Running) ? snapshot.Version : "稼働中のセッションはありません。");
            if (!canAttach)
                messages.Add($"再接続の対象版を確認してください ({snapshot.Version})。");

            if (!canStop)
                messages.Add($"セッション停止の対象版を確認してください ({snapshot.Version})。");

            var pendingNames = PendingNames;
            if (pendingNames.Length > 0)
            {
                var found = snapshot.Sessions.FirstOrDefault(row => pendingNames.Contains(row.Name) && row.Running);
                if (found is not null)
                {
                    messages.Add($"稼働を確認しました: {found.Name}");
                    pendingByHost.Remove(current.Host);
                }
                else
                {
                    messages.Add("作成結果不明。対話端末で結果を確認してください。");
                    if (MessageBox.Show(this, "前回の端末で作成が失敗したことを確認しましたか？\n「はい」で既存プロジェクトを開く操作を再開します。",
                            "作成結果の確認", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                        pendingByHost.Remove(current.Host);
                }
            }
        }
        else
        {
            canStop = canDelete = canAttach = false;
            messages.Add($"セッション一覧の取得失敗\n{sessionError}");
        }

        if (projectNames is not null)
        {
            projects.Items.AddRange(projectNames);
            projects.SelectedItem = selectedProject;
            if (projectNames.Length == 0)
                messages.Add($"検索ルート「{current.Root}」の直下に開けるフォルダがありません。この操作ではフォルダを作成しません。");
        }
        else
            messages.Add($"プロジェクト一覧の取得失敗\n{projectError}");

        status.Lines = [.. messages];
        busy = false;
        UpdateButtons();
    }

    private static async Task<(T? Data, string? Error)> Read<T>(Func<Task<T>> query) where T : class
    {
        try { return (await query(), null); }
        catch (Exception error) when (Remote.IsQueryError(error))
        {
            return (null, error.Message);
        }
    }

    private async Task StopSelected()
    {
        if (!stop.Enabled || settings is not { } current || sessions.SelectedItem is not Session { Running: true } target)
            return;

        busy = true;
        UpdateButtons();
        if (MessageBox.Show(this,
                $"接続先「{current.Host}」のセッション「{target.Name}」を停止しますか？\n"
                + "セッション内のペインと実行中のプロセスが終了します。保存データは残ります。",
                "セッションを閉じる", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            busy = false;
            UpdateButtons();
            return;
        }

        status.Text = $"「{target.Name}」を停止中…";
        // The CLI can spend up to 15 seconds waiting for the server to stop.
        var (result, error) = await Read(() => Remote.Query<SessionOperationResult>(current,
            new { action = "stop", name = target.Name }, closing.Token, timeoutSeconds: 30));
        if (closing.IsCancellationRequested)
            return;

        var message = result?.Outcome switch
        {
            "stopped" => $"「{target.Name}」を停止しました。",
            "gone" => $"「{target.Name}」はすでに停止したか、一覧から消失しました。",
            "busy" => $"「{target.Name}」は別の停止操作の処理中です。時間をおいて更新してください。",
            _ => $"「{target.Name}」の停止結果は不明です。再操作の前に一覧を確認してください。\n{error}"
        };
        busy = false;
        await RefreshLists(message);
    }

    private bool ConfirmDelete(Settings current, Session target) =>
        MessageBox.Show(this,
            $"接続先「{current.Host}」のセッション「{target.Name}」を削除しますか？\n"
            + "herdr の保存状態を削除します。プロジェクトのファイルは残ります。",
            "セッションを削除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private async Task DeleteSelected()
    {
        if (!delete.Enabled || settings is not { } current || sessions.SelectedItem is not Session { CanDelete: true } target)
            return;

        busy = true;
        UpdateButtons();
        if (!confirmDelete(current, target))
        {
            busy = false;
            UpdateButtons();
            return;
        }

        status.Text = $"「{target.Name}」を削除中…";
        var (result, error) = await Read(() => deleteSession(current, target.Name, closing.Token));
        if (closing.IsCancellationRequested)
            return;

        var message = result?.Outcome switch
        {
            "deleted" => $"「{target.Name}」を削除しました。",
            "gone" => $"「{target.Name}」はすでに一覧から消失しています。",
            "running" => $"「{target.Name}」は稼働中になったため削除しませんでした。",
            "unknown" => $"「{target.Name}」の状態を確認できないため削除しませんでした。",
            "busy" => $"「{target.Name}」は別の操作の処理中です。",
            _ => $"「{target.Name}」の削除結果は不明です。再操作の前に一覧を確認してください。\n{error}"
        };
        busy = false;
        await RefreshLists(message);
    }

    private void AttachSelected()
    {
        if (attach.Enabled && settings is { } current && sessions.SelectedItem is Session session)
            Launch(current, new { action = "attach", name = session.Name });
    }

    private async Task OpenSelected()
    {
        if (!openProject.Enabled || settings is not { } current || projects.SelectedItem is not string project)
            return;

        // Confirm the folder still exists before opening a terminal. This never creates it.
        busy = true;
        UpdateButtons();
        status.Text = $"「{project}」を確認中…";
        var check = lists.CheckProject ?? Remote.CheckProject;
        var (result, error) = await Read(() => check(current, project, closing.Token));
        if (closing.IsCancellationRequested)
            return;
        busy = false;
        if (result?.Outcome == "missing")
        {
            await RefreshLists($"「{project}」は検索ルート「{current.Root}」に見つかりません。フォルダは作成していません。"
                + "候補を取得し直しました。", includeSessions: false);
            return;
        }
        if (result?.Outcome != "ok")
        {
            status.Text = $"「{project}」を開けません。\r\n{error ?? result?.Outcome}";
            UpdateButtons();
            return;
        }

        var names = SessionNames(project);
        if (Launch(current, new { action = "create", root = current.Root, project, names }))
        {
            pendingByHost[current.Host] = names;
            status.Text += "\r\n作成後に更新して稼働を確認してください。";
        }
        UpdateButtons();
    }

    private static string[] SessionNames(string project)
    {
        var prefix = Regex.Replace(project, "[^a-zA-Z0-9_-]", "-").Trim('-');
        if (prefix.Length == 0)
            prefix = "project";
        // Herdr puts the name in the Unix socket path. Leave room for the remote home directory.
        prefix = prefix[..Math.Min(prefix.Length, 12)];
        return Enumerable.Range(0, 3)
            .Select(_ => $"{prefix}-{Guid.NewGuid().ToString("N")[..20]}")
            .ToArray();
    }

    private async Task CreateNewProject()
    {
        if (!newProject.Enabled || settings is not { } current)
            return;

        // The host and root are fixed here; the tabs stay locked until the operation ends.
        busy = true;
        UpdateButtons();
        if (askProjectName(current) is not { } folder)
        {
            busy = false;
            status.Text = "新規プロジェクトの作成を取り消しました。フォルダは作成していません。";
            UpdateButtons();
            return;
        }

        var expected = NewProjectForm.ProjectPath(current.Root, folder);
        status.Text = $"「{expected}」を作成中…";
        var (result, error) = await Read(() => createProject(current, folder, closing.Token));
        if (closing.IsCancellationRequested)
            return;
        busy = false;

        var path = result?.Path ?? expected;
        var reopen = $"候補から「{folder}」を選び、「既存プロジェクトを開く」で開き直せます。";
        switch (result?.Outcome)
        {
            case "created":
                var names = SessionNames(folder);
                var launchError = StartTerminal(current, new { action = "create", root = current.Root, project = folder, names });
                var message = launchError is null
                    ? $"「{path}」を作成し、herdr の起動を要求しました。端末で結果を確認し、作成後に更新して稼働を確認してください。\r\n"
                        + $"セッションが始まらなかった場合は、{reopen}"
                    : $"「{path}」を作成しましたが、セッションを開始できませんでした。\r\n{launchError}\r\n{reopen}";
                await RefreshLists(message);
                SelectProject(folder);
                if (launchError is null)
                    pendingByHost[current.Host] = names;
                break;
            case "exists":
                await RefreshLists($"同名の「{path}」が既にあるため、作成しませんでした。上書き・流用はしません。"
                    + "開く場合は候補から選んで「既存プロジェクトを開く」を使ってください。", includeSessions: false);
                break;
            case "invalid" or "failed":
                status.Text = $"「{expected}」を作成できませんでした。\r\n{result?.Message}";
                break;
            default:
                // The request may or may not have reached the host. Never resend it automatically.
                await RefreshLists($"「{expected}」の作成結果は不明です。自動では再送しません。"
                    + $"候補を取得し直しました。候補に「{folder}」があれば作成済みです。{reopen}"
                    + $"無ければ、もう一度「新規プロジェクト」で作成できます。\r\n{error}", includeSessions: false);
                break;
        }
        UpdateButtons();
    }

    private void SelectProject(string folder)
    {
        if (projects.Items.Contains(folder))
            projects.SelectedItem = folder;
    }

    private bool Launch(Settings current, object request)
    {
        var problem = StartTerminal(current, request);
        status.Text = problem ?? "Windows Terminal に起動を要求しました。端末で接続結果を確認してください。";
        return problem is null;
    }

    /// <summary>Opens the interactive terminal. Returns why it could not start, or null.</summary>
    private string? StartTerminal(Settings current, object request)
    {
        try
        {
            openTerminal(current, request);
            return null;
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            return "Windows Terminal を起動できません。インストールと実行エイリアスを確認してください。\r\n" + error.Message;
        }
    }
}
