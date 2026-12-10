namespace HerdrLauncher;

internal sealed class OptionsForm : Form
{
    private readonly TextBox host = new() { Dock = DockStyle.Fill };
    private readonly TextBox root = new() { Dock = DockStyle.Fill };
    private readonly Button test = new() { Text = "接続テスト", AutoSize = true };
    private readonly Button save = new() { Text = "保存", AutoSize = true };
    private readonly TextBox status = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical
    };
    private readonly CancellationTokenSource closing = new();

    internal Settings? Saved { get; private set; }

    internal OptionsForm(Settings? current, string settingsFile, ConnectionLists lists)
    {
        Text = "接続オプション";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 215);

        host.Text = current?.Host ?? "";
        root.Text = current?.Root ?? "";
        host.AccessibleName = "SSH の Host 別名";
        root.AccessibleName = "WSL の検索ルート";
        var cancel = new Button { Text = "キャンセル", AutoSize = true, DialogResult = DialogResult.Cancel };
        CancelButton = cancel;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = host.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(host, 1, 0);
        layout.Controls.Add(new Label { Text = root.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        layout.Controls.Add(root, 1, 1);
        layout.Controls.Add(status, 0, 2);
        layout.SetColumnSpan(status, 2);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([test, save, cancel]);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);

        host.TextChanged += (_, _) => status.Clear();
        root.TextChanged += (_, _) => status.Clear();
        test.Click += async (_, _) => await TestConnection(lists);
        save.Click += (_, _) => SaveSettings(settingsFile);
        FormClosed += (_, _) => closing.Cancel();
    }

    private Settings? ReadInput()
    {
        var candidate = new Settings(host.Text.Trim(), root.Text);
        if (candidate.ValidationError is not { } problem)
            return candidate;
        status.Text = problem;
        return null;
    }

    private async Task TestConnection(ConnectionLists lists)
    {
        if (!test.Enabled || ReadInput() is not { } candidate)
            return;

        host.Enabled = root.Enabled = test.Enabled = save.Enabled = false;
        status.Text = "接続をテスト中…";
        try
        {
            var sessions = lists.Sessions(candidate, closing.Token);
            var projects = lists.Projects(candidate, closing.Token);
            await Task.WhenAll(sessions, projects);
            if (!closing.IsCancellationRequested)
                status.Text = "接続に成功し、セッション一覧と検索ルートを確認しました。";
        }
        catch (Exception error) when (Remote.IsQueryError(error))
        {
            if (!closing.IsCancellationRequested)
                status.Text = $"接続テストに失敗しました。\r\n{error.Message}";
        }
        finally
        {
            if (!closing.IsCancellationRequested)
                host.Enabled = root.Enabled = test.Enabled = save.Enabled = true;
        }
    }

    private void SaveSettings(string settingsFile)
    {
        if (!save.Enabled || ReadInput() is not { } candidate)
            return;

        try
        {
            candidate.Save(settingsFile);
            Saved = candidate;
            DialogResult = DialogResult.OK;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = $"設定を保存できません。\r\n{error.Message}";
        }
    }
}
