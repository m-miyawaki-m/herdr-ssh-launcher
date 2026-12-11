using System.Text;

namespace HerdrLauncher;

/// <summary>Asks for the name of a new project folder directly under the selected tab's search root.</summary>
internal sealed class NewProjectForm : Form
{
    private readonly TextBox name = new() { Dock = DockStyle.Fill, AccessibleName = "フォルダ名" };
    private readonly TextBox status = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical
    };

    internal string? FolderName { get; private set; }

    internal NewProjectForm(Settings target)
    {
        Text = "新規プロジェクト";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 200);

        var create = new Button { Text = "作成", AutoSize = true };
        var cancel = new Button { Text = "キャンセル", AutoSize = true, DialogResult = DialogResult.Cancel };
        AcceptButton = create;
        CancelButton = cancel;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var where = new Label
        {
            Text = $"接続先「{target.Host}」の検索ルート「{target.Root}」の直下に作成します。",
            AutoSize = true, Anchor = AnchorStyles.Left
        };
        layout.Controls.Add(where, 0, 0);
        layout.SetColumnSpan(where, 2);
        layout.Controls.Add(new Label { Text = name.AccessibleName, AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        layout.Controls.Add(name, 1, 1);
        layout.Controls.Add(status, 0, 2);
        layout.SetColumnSpan(status, 2);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([create, cancel]);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);

        name.TextChanged += (_, _) => status.Clear();
        create.Click += (_, _) =>
        {
            if (Problem(name.Text) is { } problem)
            {
                status.Text = problem;
                return;
            }
            FolderName = name.Text;
            DialogResult = DialogResult.OK;
        };
    }

    /// <summary>Same rules as the remote side: one directory name, never a path.</summary>
    internal static string? Problem(string value)
    {
        if (value.Length == 0)
            return "フォルダ名を入力してください。";
        if (value is "." or "..")
            return "「.」と「..」はフォルダ名に使えません。";
        if (value.Contains('/') || value.Contains('\\'))
            return "フォルダ名にパス区切り（/ や \\）は使えません。";
        if (value.Any(c => c < ' ' || c == '\u007f'))
            return "フォルダ名に制御文字は使えません。";
        if (value != value.Trim())
            return "フォルダ名の先頭と末尾に空白は使えません。";
        if (Encoding.UTF8.GetByteCount(value) > 255)
            return "フォルダ名が長すぎます。";
        return null;
    }

    /// <summary>Shows the dialog and a final confirmation. Returns null when either is cancelled.</summary>
    internal static string? Ask(IWin32Window owner, Settings target)
    {
        using var dialog = new NewProjectForm(target);
        if (dialog.ShowDialog(owner) != DialogResult.OK || dialog.FolderName is not { } folder)
            return null;
        return MessageBox.Show(owner,
                $"接続先「{target.Host}」に次のフォルダを作成し、herdr セッションを開始しますか？\n"
                + $"{ProjectPath(target.Root, folder)}",
                "新規プロジェクト", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes ? folder : null;
    }

    internal static string ProjectPath(string root, string folder) =>
        root.EndsWith('/') ? root + folder : $"{root}/{folder}";
}
