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
        var sessionRequests = new List<Settings>();
        var projectRequests = new List<Settings>();
        Settings? held = null;
        var heldSessions = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldProjects = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken heldToken = default;
        var lockedDuringConfirmation = true;
        var lockedDuringDeletion = true;
        Form? shown = null;
        var missingProjects = new HashSet<string>();
        var emptyRoots = new HashSet<string>();
        var projectChecks = new List<string>();
        var launches = new List<(Settings Settings, System.Text.Json.JsonElement Request)>();
        var createdFolders = new List<string>();
        var createRequests = new List<(Settings Settings, string Name)>();
        string? nextFolderName = null;
        Settings? askedTarget = null;
        var lockedWhileAsking = true;
        var failLaunch = false;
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
                sessionRequests.Add(settings);
                if (settings == held)
                {
                    heldToken = token;
                    return heldSessions.Task;
                }
                if (settings.Host == "invalid-example")
                    return Task.FromException<Snapshot>(new IOException("test failure"));
                if (delay && settings == original)
                {
                    abandoned = token;
                    return lateSessions.Task;
                }
                return Task.FromResult(deletionRows is not null && settings.Host == next.Host
                    ? new Snapshot(deletionRows, true, true, "herdr 0.9.5", CanDelete: true)
                    : SnapshotFor(settings.Host));
            },
            (settings, _) =>
            {
                requests.Add(settings);
                projectRequests.Add(settings);
                if (settings == held)
                    return heldProjects.Task;
                if (emptyRoots.Contains(settings.Root))
                    return Task.FromResult(Array.Empty<string>());
                return delay && settings == original
                    ? lateProjects.Task : Task.FromResult(new[] { settings.Root }.Concat(createdFolders).ToArray());
            },
            (settings, project, _) =>
            {
                projectChecks.Add(project);
                return Task.FromResult(new ProjectCheck(missingProjects.Contains(project) ? "missing" : "ok"));
            });

        using var launcher = new LauncherForm(file, lists,
            (current, target) =>
            {
                Check(current == next && target.Name == "finished", "Confirmation used the wrong target.");
                lockedDuringConfirmation &= !Tabs(shown!).Enabled && !Button(shown!, "＋").Enabled;
                confirmations++;
                return acceptDeletion;
            },
            (current, name, _) =>
            {
                Check(current == next && name == "finished", "Deletion used the wrong target.");
                lockedDuringDeletion &= !Tabs(shown!).Enabled && !Button(shown!, "＋").Enabled;
                deletionRequests++;
                if (disconnect)
                    return Task.FromException<SessionOperationResult>(new IOException("simulated disconnect"));
                deletionRows = deletionRows!.Where(row => row.Name != name).ToArray();
                return Task.FromResult(new SessionOperationResult("deleted"));
            },
            (settings, request) =>
            {
                if (failLaunch)
                    throw new IOException("simulated terminal failure");
                launches.Add((settings, System.Text.Json.JsonSerializer.SerializeToElement(request)));
            },
            target =>
            {
                askedTarget = target;
                lockedWhileAsking &= !Tabs(shown!).Enabled && !Button(shown!, "＋").Enabled;
                return nextFolderName;
            },
            (settings, name, _) =>
            {
                createRequests.Add((settings, name));
                if (name == "lost-app")
                    return Task.FromException<ProjectCreation>(new IOException("simulated disconnect"));
                if (name == "remote-bad")
                    return Task.FromResult(new ProjectCreation("invalid", Message: "remote refused"));
                if (createdFolders.Contains(name))
                    return Task.FromResult(new ProjectCreation("exists", $"/home/example-user/example-projects/{name}"));
                createdFolders.Add(name);
                return Task.FromResult(new ProjectCreation("created", $"/home/example-user/example-projects/{name}"));
            });
        shown = launcher;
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
            Check(Field(dialog, "タブの表示名").Text == "" && Field(dialog, "SSH の Host 別名").Text == ""
                && Field(dialog, "WSL の検索ルート").Text == "",
                "First launch did not show empty fields.");
            Check(requests.Count == 0 && Saved() is null, "First launch contacted a host or saved settings.");
            Input(dialog, new Settings("invalid-example", original.Root));
            Button(dialog, "接続テスト").PerformClick();
            await Until(() => Fields(dialog).Any(field => field.Text.Contains("接続テストに失敗")));
            Check(requests.Count == 2 && requests.All(item => item.Host == "invalid-example"),
                "Connection test did not use the draft.");
            Input(dialog, original);
            Button(dialog, "接続テスト").PerformClick();
            await Until(() => Fields(dialog).Any(field => field.Text.Contains("接続に成功")));
            Check(Saved() is null, "Connection test saved its draft.");
            Button(dialog, "キャンセル").PerformClick();
            await Until(() => !dialog.Visible && Button(launcher, "オプション").Enabled);
            Check(requests.Count == 4 && Saved() is null, "Cancel started a query or saved its draft.");
            Check(!Button(launcher, "更新").Enabled, "Unconfigured launcher allowed a refresh.");
            await OpenOptions(original, "保存");
            await Until(() => Rows(launcher).Items.Count == 1);
            Check(Saved() == original && launcher.Text.Contains(original.Host), "Save did not apply both fields.");

            using (var reopened = new LauncherForm(file, lists))
                Check(reopened.Text.Contains(original.Host) && reopened.Text.Contains(original.Root),
                    "Restart did not load the saved settings.");

            var prior = requests.Count;
            dialog = await OpenOptions(new Settings("-invalid", "relative"), "保存");
            Check(dialog.Visible && Saved() == original, "Invalid input replaced settings.");
            Input(dialog, next);
            Button(dialog, "キャンセル").PerformClick();
            await Until(() => !dialog.Visible);
            Check(Saved() == original && requests.Count == prior, "Cancel changed the active connection.");

            Rows(launcher).SelectedIndex = 0;
            Descendants(launcher).OfType<ComboBox>().Single().SelectedIndex = 0;
            Check(Button(launcher, "再接続").Enabled && Button(launcher, "既存プロジェクトを開く").Enabled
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
            Check(!Button(launcher, "再接続").Enabled && !Button(launcher, "既存プロジェクトを開く").Enabled
                && !Button(launcher, "セッションを閉じる").Enabled, "Old selections remained actionable.");
            Check(Saved() == next, "Switch did not persist the replacement.");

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
            Check(lockedDuringConfirmation && lockedDuringDeletion, "Tabs could change during a deletion.");

            await VerifyTabs();
            await VerifyInlineEditor();
            await VerifyOpenProject();
            await VerifyNewProject();
            VerifyLegacyMigration();
        }

        async Task VerifyTabs()
        {
            var tabs = Tabs(launcher);
            Check(tabs.TabPages.Count == 1 && tabs.TabPages[0].Text == original.Host,
                "The single connection was not shown as the first tab.");

            // Same SSH host, different root: the session list is shared, the projects follow the tab.
            var windows = new Settings(next.Host, "/mnt/c/example-dev");
            var sessionsBefore = sessionRequests.Count;
            var dialog = await OpenAddTab("Windows", windows);
            Check(dialog.Text == "接続タブを追加", "The add button did not open the add dialog.");
            await Until(() => tabs.TabPages.Count == 2 && Button(launcher, "更新").Enabled
                && Projects(launcher).SequenceEqual([windows.Root]));
            Check(tabs.SelectedIndex == 1 && tabs.TabPages[1].Text == "Windows" && launcher.Text.Contains(windows.Root),
                "The added tab was not selected.");
            Check(sessionRequests.Count == sessionsBefore && Rows(launcher).Items.Count == 3
                && projectRequests[^1] == windows,
                "A tab on the same host reloaded or replaced the session list.");

            // Another SSH host: both lists follow the tab.
            var other = new Settings("example-wsl-c", "~/example-c");
            await OpenAddTab("", other);
            await Until(() => tabs.TabPages.Count == 3 && Button(launcher, "更新").Enabled
                && Projects(launcher).SequenceEqual([other.Root]));
            Check(tabs.TabPages[2].Text == other.Host && SessionNames().SequenceEqual([other.Host]),
                "A tab on another host kept the previous session list.");

            // A slow response for the tab left behind must not reach the current tab.
            held = other;
            Button(launcher, "更新").PerformClick();
            await Until(() => heldToken.CanBeCanceled && tabs.Enabled);
            tabs.SelectedIndex = 1;
            await Until(() => Button(launcher, "更新").Enabled && Rows(launcher).Items.Count == 3
                && Projects(launcher).SequenceEqual([windows.Root]));
            Check(heldToken.IsCancellationRequested, "Switching tabs did not cancel the abandoned request.");
            heldSessions.SetResult(SnapshotFor(other.Host));
            heldProjects.SetResult([other.Root]);
            await Task.Delay(100);
            Check(SessionNames().All(name => name != other.Host) && Projects(launcher).SequenceEqual([windows.Root]),
                "A late response for another tab replaced the current lists.");
            held = null;

            sessionsBefore = sessionRequests.Count;
            tabs.SelectedIndex = 0;
            await Until(() => Button(launcher, "更新").Enabled && Projects(launcher).SequenceEqual([next.Root]));
            Check(sessionRequests.Count == sessionsBefore && Rows(launcher).Items.Count == 3,
                "Switching between tabs on the same host reloaded the session list.");

            using (var reopened = new LauncherForm(file, lists))
            {
                var restored = Tabs(reopened);
                Check(restored.TabPages.Count == 3 && restored.SelectedIndex == 0
                    && restored.TabPages.Cast<TabPage>().Select(page => page.Text)
                        .SequenceEqual([original.Host, "Windows", other.Host])
                    && reopened.Text.Contains(next.Root),
                    "Restart did not restore the tabs and the selection.");
            }
            var stored = ProfileStore.Load(file);
            Check(stored.Profiles.Select(profile => profile.Connection).SequenceEqual([next, windows, other]),
                "Tabs were not saved with their connections.");
        }

        async Task VerifyInlineEditor()
        {
            var tabs = Tabs(launcher);
            Check(tabs.SelectedIndex == 0 && Field(launcher, "SSH の Host 別名").Text == next.Host
                && Field(launcher, "WSL の検索ルート").Text == next.Root,
                "The editor did not show the selected tab.");
            tabs.SelectedIndex = 1;
            await Until(() => Button(launcher, "更新").Enabled && Field(launcher, "WSL の検索ルート").Text == "/mnt/c/example-dev");
            var savedText = File.ReadAllText(file);

            Input(launcher, new Settings("invalid-example", "/mnt/c/example-dev"));
            Button(launcher, "接続テスト").PerformClick();
            await Until(() => EditorStatus().Contains("接続テストに失敗") && tabs.Enabled);
            Check(File.ReadAllText(file) == savedText && launcher.Text.Contains(next.Host),
                "A failed connection test changed the saved settings.");

            var draft = new Settings(next.Host, "~/example-draft");
            held = draft;
            heldSessions = new(TaskCreationOptions.RunContinuationsAsynchronously);
            heldProjects = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Input(launcher, draft);
            Button(launcher, "接続テスト").PerformClick();
            Check(!tabs.Enabled && !Button(launcher, "＋").Enabled && !Button(launcher, "保存").Enabled,
                "The tab could change during a connection test.");
            heldSessions.SetResult(SnapshotFor(next.Host));
            heldProjects.SetResult([draft.Root]);
            await Until(() => EditorStatus().Contains("接続に成功") && tabs.Enabled);
            held = null;
            Check(File.ReadAllText(file) == savedText && tabs.SelectedIndex == 1, "A connection test saved its draft.");

            Button(launcher, "キャンセル").PerformClick();
            Check(Field(launcher, "SSH の Host 別名").Text == next.Host
                && Field(launcher, "WSL の検索ルート").Text == "/mnt/c/example-dev" && File.ReadAllText(file) == savedText,
                "Cancel did not restore the saved settings.");

            Input(launcher, new Settings(next.Host, "relative"));
            Button(launcher, "保存").PerformClick();
            Check(EditorStatus().Contains("検索ルートは") && File.ReadAllText(file) == savedText,
                "Invalid input replaced the saved settings.");

            var before = ProfileStore.Load(file).Profiles;
            var windows = new Settings(next.Host, "/mnt/c/example-work");
            Input(launcher, windows);
            Button(launcher, "保存").PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Projects(launcher).SequenceEqual([windows.Root]));
            var after = ProfileStore.Load(file);
            Check(after.SelectedIndex == 1 && after.Profiles.Length == 3
                && after.Profiles[1] == (before[1] with { Root = windows.Root })
                && after.Profiles[0] == before[0] && after.Profiles[2] == before[2]
                && tabs.TabPages[1].Text == before[1].Name && launcher.Text.Contains(windows.Root),
                "Saving changed another tab or did not apply to the selected tab.");

            tabs.SelectedIndex = 0;
            await Until(() => Button(launcher, "更新").Enabled && Field(launcher, "WSL の検索ルート").Text == next.Root);
            var wsl = new Settings(next.Host, "~/example-projects");
            Input(launcher, wsl);
            Button(launcher, "保存").PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Projects(launcher).SequenceEqual([wsl.Root]));
            Check(ProfileStore.Load(file).Profiles.Select(profile => profile.Connection).Take(2).SequenceEqual([wsl, windows]),
                "A WSL path and a Windows path could not be saved as tabs of the same host.");
        }

        async Task VerifyOpenProject()
        {
            var open = Button(launcher, "既存プロジェクトを開く");
            var combo = Descendants(launcher).OfType<ComboBox>().Single();
            var current = Saved()!;
            combo.SelectedIndex = 0;
            var project = (string)combo.SelectedItem!;
            Check(open.Enabled && launches.Count == 0, "An existing project could not be selected.");

            // The folder disappeared after the list was shown.
            missingProjects.Add(project);
            emptyRoots.Add(current.Root);
            open.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Status().Contains("見つかりません"));
            Check(launches.Count == 0 && projectChecks.SequenceEqual([project]),
                "A vanished folder opened a terminal or was not checked.");
            Check(!Projects(launcher).Any() && !open.Enabled && Status().Contains("開けるフォルダがありません"),
                "The empty candidate list did not explain why nothing can be opened.");

            missingProjects.Clear();
            emptyRoots.Clear();
            Button(launcher, "更新").PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Projects(launcher).Any());
            combo.SelectedIndex = 0;
            open.PerformClick();
            await Until(() => launches.Count == 1);
            var (target, request) = launches[0];
            var names = request.GetProperty("names").EnumerateArray().Select(name => name.GetString()!).ToArray();
            Check(target == current && request.GetProperty("action").GetString() == "create"
                && request.GetProperty("root").GetString() == current.Root
                && request.GetProperty("project").GetString() == project
                && names.Length == 3 && names.All(name => System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,12}-[0-9a-f]{20}\z")),
                "The existing project was not opened with generated session names.");
            Check(projectChecks.Count == 2 && !open.Enabled, "Opening did not check the folder or allowed a duplicate request.");
        }

        async Task VerifyNewProject()
        {
            var create = Button(launcher, "新規プロジェクト");
            var current = Saved()!;
            await ConfirmLaunchedSession();
            Check(create.Enabled, "New project was not available.");

            foreach (var bad in new[] { "", ".", "..", "a/b", "a\\b", " lead", "x\ny" })
                Check(NewProjectForm.Problem(bad) is not null, $"A path-like folder name was accepted: {bad}");
            Check(NewProjectForm.Problem("空白 ' $(x)") is null, "A plain folder name was refused.");

            nextFolderName = null;
            create.PerformClick();
            Check(createRequests.Count == 0 && Status().Contains("取り消しました") && create.Enabled,
                "Cancel created a folder.");

            var sessionsBefore = sessionRequests.Count;
            var launchesBefore = launches.Count;
            nextFolderName = "new-app";
            create.PerformClick();
            await Until(() => launches.Count == launchesBefore + 1 && Button(launcher, "更新").Enabled);
            var (target, request) = launches[^1];
            Check(askedTarget == current && lockedWhileAsking && createRequests.Last() == (current, "new-app"),
                "The folder was created for another tab or the tabs were not locked.");
            Check(target == current && request.GetProperty("project").GetString() == "new-app"
                && request.GetProperty("root").GetString() == current.Root
                && request.GetProperty("action").GetString() == "create",
                "The created folder was not opened.");
            Check(sessionRequests.Count > sessionsBefore && Projects(launcher).Contains("new-app")
                && (string?)Descendants(launcher).OfType<ComboBox>().Single().SelectedItem == "new-app"
                && Status().Contains("/home/example-user/example-projects/new-app") && !create.Enabled,
                "Lists were not updated after creating the folder.");
            await ConfirmLaunchedSession();

            launchesBefore = launches.Count;
            create.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Status().Contains("作成しませんでした"));
            Check(launches.Count == launchesBefore && createdFolders.Count(name => name == "new-app") == 1,
                "An existing folder was reused or created twice.");

            nextFolderName = "remote-bad";
            create.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Status().Contains("remote refused"));
            Check(launches.Count == launchesBefore, "A refused name opened a terminal.");

            nextFolderName = "lost-app";
            create.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Status().Contains("作成結果は不明"));
            Check(createRequests.Count(item => item.Name == "lost-app") == 1 && launches.Count == launchesBefore
                && Status().Contains("自動では再送しません") && create.Enabled,
                "An unknown result was resent or could not be retried.");

            failLaunch = true;
            nextFolderName = "broken-start";
            create.PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Status().Contains("セッションを開始できませんでした"));
            failLaunch = false;
            var open = Button(launcher, "既存プロジェクトを開く");
            Check(Status().Contains("/home/example-user/example-projects/broken-start") && Status().Contains("既存プロジェクトを開く")
                && (string?)Descendants(launcher).OfType<ComboBox>().Single().SelectedItem == "broken-start" && open.Enabled,
                "A failed start did not show the created path or allow reopening.");
            open.PerformClick();
            await Until(() => launches.Count == launchesBefore + 1);
            Check(launches[^1].Request.GetProperty("project").GetString() == "broken-start",
                "The created folder could not be reopened as an existing project.");
        }

        async Task ConfirmLaunchedSession()
        {
            // The fake host reports the requested session as running so the pending check clears.
            var name = launches[^1].Request.GetProperty("names")[0].GetString()!;
            deletionRows = [.. deletionRows!, new Session(name, true, null)];
            Button(launcher, "更新").PerformClick();
            await Until(() => Button(launcher, "更新").Enabled && Button(launcher, "新規プロジェクト").Enabled);
        }

        string Status() => string.Join("\n", Fields(launcher).Where(field => field.AccessibleName is null).Select(field => field.Text));

        string EditorStatus() => Field(launcher, "接続設定の状態").Text;

        void VerifyLegacyMigration()
        {
            var legacyFile = Path.Combine(directory.FullName, "legacy.json");
            File.WriteAllText(legacyFile, "{\"host\":\"example-wsl-legacy\",\"root\":\"~/example-legacy\"}");
            var migrated = ProfileStore.Load(legacyFile);
            Check(migrated.Profiles.Length == 1
                && migrated.Active == new Profile("example-wsl-legacy", "example-wsl-legacy", "~/example-legacy"),
                "The single connection setting was not migrated to the first tab.");
            using var legacy = new LauncherForm(legacyFile, lists);
            Check(Tabs(legacy).TabPages.Count == 1 && legacy.Text.Contains("example-wsl-legacy")
                && legacy.Text.Contains("~/example-legacy"),
                "The migrated tab was not used at startup.");
        }

        async Task<OptionsForm> OpenAddTab(string name, Settings draft)
        {
            launcher.BeginInvoke(() => Button(launcher, "＋").PerformClick());
            var dialog = await FindOptions();
            Check(Fields(dialog).All(field => field.Text == ""), "The add dialog was not empty.");
            Field(dialog, "タブの表示名").Text = name;
            Input(dialog, draft);
            Button(dialog, "保存").PerformClick();
            return dialog;
        }

        Settings? Saved() => ProfileStore.Load(file).Active?.Connection;
        IEnumerable<string> SessionNames() => Rows(launcher).Items.Cast<Session>().Select(row => row.Name);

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
    private static TabControl Tabs(Form form) => Descendants(form).OfType<TabControl>().Single();
    private static IEnumerable<string> Projects(Form form) =>
        Descendants(form).OfType<ComboBox>().Single().Items.Cast<string>();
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
