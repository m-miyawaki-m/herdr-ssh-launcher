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

internal sealed record ConnectionLists(
    Func<Settings, CancellationToken, Task<Snapshot>> Sessions,
    Func<Settings, CancellationToken, Task<string[]>> Projects)
{
    internal static readonly ConnectionLists Ssh = new(Remote.Sessions, Remote.Projects);
}

internal sealed class LauncherForm : Form
{
    private readonly string settingsFile;
    private readonly ConnectionLists lists;
    private Settings? settings;
    private readonly Settings? initialDraft;
    private readonly Func<Settings, Session, bool> confirmDelete;
    private readonly Func<Settings, string, CancellationToken, Task<SessionOperationResult>> deleteSession;
    private CancellationTokenSource? activeRefresh;
    private readonly CancellationTokenSource closing = new();
    private readonly ListBox sessions = new() { Dock = DockStyle.Fill };
    private readonly ComboBox projects = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button options = new() { Text = "オプション", AutoSize = true };
    private readonly Button refresh = new() { Text = "更新", AutoSize = true };
    private readonly Button attach = new() { Text = "再接続", AutoSize = true, Enabled = false };
    private readonly Button stop = new() { Text = "セッションを閉じる", AutoSize = true, Enabled = false };
    private readonly Button delete = new() { Text = "セッションを削除", AutoSize = true, Enabled = false };
    private readonly Button create = new() { Text = "新規作成", AutoSize = true, Enabled = false };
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
        Func<Settings, string, CancellationToken, Task<SessionOperationResult>>? deleteSession = null)
    {
        this.settingsFile = settingsFile;
        this.lists = lists;
        this.confirmDelete = confirmDelete ?? ConfirmDelete;
        this.deleteSession = deleteSession ?? ((current, name, token) =>
            Remote.Query<SessionOperationResult>(current, new { action = "delete", name }, token));
        var saved = Settings.Load(settingsFile);
        initialDraft = saved;
        settings = saved?.ValidationError is null ? saved : null;
        UpdateTitle();
        ClientSize = new Size(620, 450);
        MinimumSize = new Size(460, 340);
        AutoScaleMode = AutoScaleMode.Dpi;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 105));
        AddWide(layout, new Label { Text = "セッション", AutoSize = true }, 0);
        AddWide(layout, sessions, 1);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([refresh, attach, stop, delete, options]);
        AddWide(layout, buttons, 2);
        projects.AccessibleName = "プロジェクト";
        layout.Controls.Add(projects, 0, 3);
        layout.Controls.Add(create, 1, 3);
        AddWide(layout, status, 4);
        Controls.Add(layout);

        UpdateButtons();
        Shown += async (_, _) =>
        {
            if (settings is null)
                await EditSettings();
            else
                await RefreshLists();
        };
        options.Click += async (_, _) => await EditSettings();
        refresh.Click += async (_, _) => await RefreshLists();
        sessions.SelectedIndexChanged += (_, _) => UpdateButtons();
        projects.SelectedIndexChanged += (_, _) => UpdateButtons();
        attach.Click += (_, _) => AttachSelected();
        sessions.DoubleClick += (_, _) => AttachSelected();
        stop.Click += async (_, _) => await StopSelected();
        delete.Click += async (_, _) => await DeleteSelected();
        create.Click += (_, _) => CreateSelected();
        FormClosed += (_, _) => closing.Cancel();
    }

    private static void AddWide(TableLayoutPanel panel, Control control, int row)
    {
        panel.Controls.Add(control, 0, row);
        panel.SetColumnSpan(control, 2);
    }

    private void UpdateTitle()
    {
        Text = settings is { } current
            ? $"herdr SSHランチャー — {current.Host} · {current.Root}"
            : "herdr SSHランチャー — 接続先未設定";
    }

    private void UpdateButtons()
    {
        var ready = !busy && settings is not null;
        options.Enabled = !busy || activeRefresh is not null;
        refresh.Enabled = ready;
        attach.Enabled = ready && canAttach && sessions.SelectedItem is Session { Running: true };
        stop.Enabled = ready && canStop && sessions.SelectedItem is Session { Running: true };
        delete.Enabled = ready && canDelete && sessions.SelectedItem is Session { CanDelete: true };
        create.Enabled = ready && projects.SelectedItem is string && PendingNames.Length == 0;
    }

    private async Task EditSettings()
    {
        if (!options.Enabled)
            return;

        var interrupted = activeRefresh;
        activeRefresh = null;
        interrupted?.Cancel();
        busy = true;
        UpdateButtons();

        using var dialog = new OptionsForm(settings ?? initialDraft, settingsFile, lists);
        var saved = dialog.ShowDialog(this) == DialogResult.OK ? dialog.Saved : null;
        if (saved is not null)
        {
            settings = saved;
            canAttach = canStop = canDelete = false;
            sessions.Items.Clear();
            projects.Items.Clear();
            UpdateTitle();
        }

        busy = false;
        if (settings is null)
            status.Text = "オプションから接続先と検索ルートを設定してください。";
        UpdateButtons();
        if (saved is not null || interrupted is not null)
            await RefreshLists();
    }

    private async Task RefreshLists(string? operationMessage = null)
    {
        if (busy || settings is not { } current)
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        activeRefresh = request;
        busy = true;
        UpdateButtons();
        var selectedSession = (sessions.SelectedItem as Session)?.Name;
        var selectedProject = projects.SelectedItem as string;
        sessions.Items.Clear();
        projects.Items.Clear();
        status.Text = operationMessage is null ? "一覧を取得中…" : $"{operationMessage}\n一覧を取得中…";
        var sessionQuery = Read(() => lists.Sessions(current, request.Token));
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
        canStop = snapshot?.CanStop == true;
        canDelete = snapshot?.CanDelete == true;
        canAttach = snapshot?.CanAttach == true;
        if (snapshot is not null)
        {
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
                    if (MessageBox.Show(this, "前回の端末で作成が失敗したことを確認しましたか？\n「はい」で新規作成を再開します。",
                            "作成結果の確認", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                        pendingByHost.Remove(current.Host);
                }
            }
        }
        else
            messages.Add($"セッション一覧の取得失敗\n{sessionError}");

        if (projectNames is not null)
        {
            projects.Items.AddRange(projectNames);
            projects.SelectedItem = selectedProject;
            if (projectNames.Length == 0)
                messages.Add("検索ルート直下にプロジェクトがありません。");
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
                $"「{target.Name}」を停止しますか？\nセッション内のペインと実行中のプロセスが終了します。保存データは残ります。",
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

    private void CreateSelected()
    {
        if (!create.Enabled || settings is not { } current || projects.SelectedItem is not string project)
            return;

        var prefix = Regex.Replace(project, "[^a-zA-Z0-9_-]", "-").Trim('-');
        if (prefix.Length == 0)
            prefix = "project";
        // Herdr puts the name in the Unix socket path. Leave room for the remote home directory.
        prefix = prefix[..Math.Min(prefix.Length, 12)];
        var names = Enumerable.Range(0, 3)
            .Select(_ => $"{prefix}-{Guid.NewGuid().ToString("N")[..20]}")
            .ToArray();
        if (Launch(current, new { action = "create", root = current.Root, project, names }))
        {
            pendingByHost[current.Host] = names;
            status.Text += "\r\n作成後に更新して稼働を確認してください。";
            UpdateButtons();
        }
    }

    private bool Launch(Settings current, object request)
    {
        try
        {
            Remote.OpenTerminal(current, request);
            status.Text = "Windows Terminal に起動を要求しました。端末で接続結果を確認してください。";
            return true;
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            status.Text = "Windows Terminal を起動できません。インストールと実行エイリアスを確認してください。\r\n" + error.Message;
            return false;
        }
    }
}
