namespace HerdrLauncher;

internal sealed class OptionsForm : Form
{
    private readonly TextBox name = new() { Dock = DockStyle.Fill, MaxLength = Profile.MaxNameLength };
    private readonly TextBox host = new() { Dock = DockStyle.Fill };
    private readonly TextBox root = new() { Dock = DockStyle.Fill };
    private readonly Button test = new() { Text = "接続テスト", AutoSize = true };
    private readonly Button save = new() { Text = "保存", AutoSize = true };
    private readonly TextBox status = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical
    };
    private readonly CancellationTokenSource closing = new();

    internal Profile? Saved { get; private set; }

    /// <param name="persist">Stores the accepted profile. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when the settings file cannot be written.</param>
    internal OptionsForm(Profile? current, string title, Action<Profile> persist, ConnectionLists lists)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 245);

        name.Text = current?.Name ?? "";
        host.Text = current?.Host ?? "";
        root.Text = current?.Root ?? "";
        name.AccessibleName = "タブの表示名";
        host.AccessibleName = "SSH の Host 別名";
        root.AccessibleName = "WSL の検索ルート";
        name.PlaceholderText = "空欄なら Host 別名";
        var cancel = new Button { Text = "キャンセル", AutoSize = true, DialogResult = DialogResult.Cancel };
        CancelButton = cancel;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var row = 0;
        foreach (var field in new[] { name, host, root })
        {
            layout.Controls.Add(new Label { Text = field.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            layout.Controls.Add(field, 1, row++);
        }
        layout.Controls.Add(status, 0, row);
        layout.SetColumnSpan(status, 2);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([test, save, cancel]);
        layout.Controls.Add(buttons, 0, row + 1);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);

        name.TextChanged += (_, _) => status.Clear();
        host.TextChanged += (_, _) => status.Clear();
        root.TextChanged += (_, _) => status.Clear();
        test.Click += async (_, _) => await TestConnection(lists);
        save.Click += (_, _) => SaveProfile(persist);
        FormClosed += (_, _) => closing.Cancel();
    }

    private Profile? ReadInput()
    {
        var alias = host.Text.Trim();
        var label = name.Text.Trim();
        var candidate = new Profile(label.Length == 0 ? alias : label, alias, root.Text);
        if (candidate.ValidationError is not { } problem)
            return candidate;
        status.Text = problem;
        return null;
    }

    private async Task TestConnection(ConnectionLists lists)
    {
        if (!test.Enabled || ReadInput()?.Connection is not { } candidate)
            return;

        name.Enabled = host.Enabled = root.Enabled = test.Enabled = save.Enabled = false;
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
                name.Enabled = host.Enabled = root.Enabled = test.Enabled = save.Enabled = true;
        }
    }

    private void SaveProfile(Action<Profile> persist)
    {
        if (!save.Enabled || ReadInput() is not { } candidate)
            return;

        try
        {
            persist(candidate);
            Saved = candidate;
            DialogResult = DialogResult.OK;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = $"設定を保存できません。\r\n{error.Message}";
        }
    }
}
