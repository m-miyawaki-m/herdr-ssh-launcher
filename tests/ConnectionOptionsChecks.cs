namespace HerdrLauncher;

internal static class ConnectionOptionsChecks
{
    [STAThread]
    private static int Main()
    {
        ApplicationConfiguration.Initialize();
        var directory = Directory.CreateTempSubdirectory();
        var file = Path.Combine(directory.FullName, "settings.json");
        var requests = new List<Settings>();
        var lateSessions = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateProjects = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = false;
        Session[]? deletionRows = null;
        var confirmations = 0;
        var deletionRequests = 0;
        var acceptDeletion = false;
        var disconnect = false;
        var original = new Settings("example-wsl-a", "~/example-a");
        var next = new Settings("example-wsl-b", "/home/example-user/example-b");
        CancellationToken abandoned = default;
        var lists = new ConnectionLists(
            (settings, token) =>
            {
                requests.Add(settings);
                if (settings.Host == "invalid-example")
                    return Task.FromException<Snapshot>(new IOException("test failure"));
                if (delay && settings == original)
                {
                    abandoned = token;
                    return lateSessions.Task;
                }
                return Task.FromResult(deletionRows is not null && settings == next
                    ? new Snapshot(deletionRows, true, true, "herdr 0.9.5", CanDelete: true)
                    : SnapshotFor(settings.Host));
            },
            (settings, _) =>
            {
                requests.Add(settings);
                return delay && settings == original
                    ? lateProjects.Task : Task.FromResult(new[] { settings.Root });
            });

        using var launcher = new LauncherForm(file, lists,
            (current, target) =>
            {
                Check(current == next && target.Name == "finished", "Confirmation used the wrong target.");
                confirmations++;
                return acceptDeletion;
            },
            (current, name, _) =>
            {
                Check(current == next && name == "finished", "Deletion used the wrong target.");
                deletionRequests++;
                if (disconnect)
                    return Task.FromException<SessionOperationResult>(new IOException("simulated disconnect"));
                deletionRows = deletionRows!.Where(row => row.Name != name).ToArray();
                return Task.FromResult(new SessionOperationResult("deleted"));
            });
        using var driver = new System.Windows.Forms.Timer { Interval = 20 };
        Exception? failure = null;
        driver.Tick += async (_, _) =>
        {
            driver.Stop();
            try
            {
                await Verify();
                Console.WriteLine("Connection options checks passed.");
            }
            catch (Exception error)
            {
                failure = error;
                Console.Error.WriteLine(error);
            }
            finally
            {
                Application.OpenForms.OfType<OptionsForm>().FirstOrDefault()?.Close();
                launcher.Close();
            }
        };

        try
        {
            driver.Start();
            Application.Run(launcher);
            return failure is null ? 0 : 1;
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task Verify()
        {
            var dialog = await FindOptions();
            Check(Field(dialog, "SSH の Host 別名").Text == "" && Field(dialog, "WSL の検索ルート").Text == "",
                "First launch did not show empty fields.");
            Check(requests.Count == 0 && Settings.Load(file) is null, "First launch contacted a host or saved settings.");
            Input(dialog, new Settings("invalid-example", original.Root));
            Button(dialog, "接続テスト").PerformClick();
            await Until(() => Fields(dialog).Any(field => field.Text.Contains("接続テストに失敗")));
            Check(requests.Count == 2 && requests.All(item => item.Host == "invalid-example"),
                "Connection test did not use the draft.");
            Input(dialog, original);
            Button(dialog, "接続テスト").PerformClick();
            await Until(() => Fields(dialog).Any(field => field.Text.Contains("接続に成功")));
            Check(Settings.Load(file) is null, "Connection test saved its draft.");
            Button(dialog, "キャンセル").PerformClick();
            await Until(() => !dialog.Visible && Button(launcher, "オプション").Enabled);
            Check(requests.Count == 4 && Settings.Load(file) is null, "Cancel started a query or saved its draft.");
            Check(!Button(launcher, "更新").Enabled, "Unconfigured launcher allowed a refresh.");
            await OpenOptions(original, "保存");
            await Until(() => Rows(launcher).Items.Count == 1);
            Check(Settings.Load(file) == original && launcher.Text.Contains(original.Host), "Save did not apply both fields.");

            using (var reopened = new LauncherForm(file, lists))
                Check(reopened.Text.Contains(original.Host) && reopened.Text.Contains(original.Root),
                    "Restart did not load the saved settings.");

            var prior = requests.Count;
            dialog = await OpenOptions(new Settings("-invalid", "relative"), "保存");
            Check(dialog.Visible && Settings.Load(file) == original, "Invalid input replaced settings.");
            Input(dialog, next);
            Button(dialog, "キャンセル").PerformClick();
            await Until(() => !dialog.Visible);
            Check(Settings.Load(file) == original && requests.Count == prior, "Cancel changed the active connection.");

            Rows(launcher).SelectedIndex = 0;
            Descendants(launcher).OfType<ComboBox>().Single().SelectedIndex = 0;
            Check(Button(launcher, "再接続").Enabled && Button(launcher, "新規作成").Enabled
                && Button(launcher, "セッションを閉じる").Enabled, "Old rows were not actionable before the switch.");
            delay = true;
            Button(launcher, "更新").PerformClick();
            await OpenOptions(next, "保存");
            await Until(() => Rows(launcher).Items.Count == 1 && launcher.Text.Contains(next.Host));
            Check(abandoned.IsCancellationRequested, "Switch did not cancel the abandoned request.");
            lateSessions.SetResult(SnapshotFor(original.Host));
            lateProjects.SetResult([original.Root]);
            await Task.Delay(100);
            Check(((Session)Rows(launcher).Items[0]).Name == next.Host
                && Descendants(launcher).OfType<ComboBox>().Single().Items.Cast<string>().SequenceEqual([next.Root]),
                "An abandoned response replaced the new lists.");
            Check(!Button(launcher, "再接続").Enabled && !Button(launcher, "新規作成").Enabled
                && !Button(launcher, "セッションを閉じる").Enabled, "Old selections remained actionable.");
            Check(Settings.Load(file) == next, "Switch did not persist the replacement.");

            deletionRows = [new("default", false, null), new("running", true, null),
                new("unknown", false, "socket error"), new("finished", false, null)];
            Button(launcher, "更新").PerformClick();
            await Until(() => Rows(launcher).Items.Count == 4 && Button(launcher, "更新").Enabled);
            var delete = Button(launcher, "セッションを削除");
            for (var index = 0; index < 3; index++)
            {
                Rows(launcher).SelectedIndex = index;
                Check(!delete.Enabled, "An ineligible session could be deleted.");
            }
            Rows(launcher).SelectedIndex = 3;
            Check(delete.Enabled, "Stopped named session could not be deleted.");
            delete.PerformClick();
            Check(confirmations == 1 && deletionRequests == 0, "Cancel issued a delete.");

            acceptDeletion = disconnect = true;
            delete.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled
                && Fields(launcher).Any(field => field.Text.Contains("削除結果は不明")));
            Check(deletionRequests == 1 && Rows(launcher).Items.Count == 4,
                "A disconnect retried deletion or removed an unverified row.");

            disconnect = false;
            delete.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Rows(launcher).Items.Count == 3);
            Check(deletionRequests == 2 && !delete.Enabled
                && Rows(launcher).Items.Cast<Session>().All(row => row.Name != "finished"),
                "Successful deletion did not refresh the list.");
        }

        async Task<OptionsForm> OpenOptions(Settings draft, string action)
        {
            launcher.BeginInvoke(() => Button(launcher, "オプション").PerformClick());
            var dialog = await FindOptions();
            Input(dialog, draft);
            Button(dialog, action).PerformClick();
            return dialog;
        }
    }

    private static async Task<OptionsForm> FindOptions()
    {
        await Until(() => Application.OpenForms.OfType<OptionsForm>().Any(form => form.Visible));
        return Application.OpenForms.OfType<OptionsForm>().Single(form => form.Visible);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(20);
        Check(condition(), "Expected UI state was not reached.");
    }

    private static Snapshot SnapshotFor(string name) => new([new Session(name, true, null)], true, true, "test");
    private static ListBox Rows(Form form) => Descendants(form).OfType<ListBox>().Single();
    private static Button Button(Form form, string text) => Descendants(form).OfType<Button>().Single(button => button.Text == text);
    private static IEnumerable<TextBox> Fields(Form form) => Descendants(form).OfType<TextBox>();
    private static TextBox Field(Form form, string name) => Fields(form).Single(field => field.AccessibleName == name);

    private static void Input(Form form, Settings settings)
    {
        Field(form, "SSH の Host 別名").Text = settings.Host;
        Field(form, "WSL の検索ルート").Text = settings.Root;
    }

    private static IEnumerable<Control> Descendants(Control control)
    {
        foreach (Control child in control.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
