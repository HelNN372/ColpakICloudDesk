using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ColpakICloudDesk;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Classic);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        using var mutex = new Mutex(true, "Local\\ColpakICloudDesk", out bool first);
        if (!first) { MessageBox.Show("Программа уже запущена."); return; }
        Desk? desk = null;
        Application.ThreadException += (_, e) => { if (desk != null) desk.HandleError("ui.unhandled", e.Exception); else Diagnostics.Write("startup.ui", e.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { Diagnostics.Write("process.unhandled", e.ExceptionObject as Exception); desk?.EmergencySave(); };
        TaskScheduler.UnobservedTaskException += (_, e) => { Diagnostics.Write("task.unobserved", e.Exception); e.SetObserved(); };
        try { Diagnostics.Write("application.start"); desk = new Desk(); Application.Run(desk); }
        catch (Exception ex) { Diagnostics.Write("application.fatal", ex); desk?.EmergencySave(); MessageBox.Show("Не удалось запустить приложение. Причина записана в %LOCALAPPDATA%\\ColpakICloudDesk\\diagnostics.log", "Колпак · iCloud"); }
    }
}

sealed class Session(Account account)
{
    public Account Account = account;
    public WebView2? Web;
    public TabPage? Tab;
    public Label? Info;
    public Label? Card;
    public bool Paused;
    public bool Busy;
    public bool Ready;
    public bool Closed;
    public int Epoch;
    public bool IgnoreResponses;
    public bool CookieBusy;
    public bool Failed;
    public bool Recovering;
    public bool Restarting;
    public int RecoveryCount;
    public CoreWebView2Environment? Environment;
    public DateTimeOffset LastCookieSave;
    public DateTimeOffset LastLoad;
    public DateTimeOffset LastReply;
    public DateTimeOffset LastAttempt;
    public string State = "Не открыт";
}

sealed class Desk : Form
{
    readonly string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColpakICloudDesk");
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly FlowLayoutPanel accounts = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
    readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White, BorderStyle = BorderStyle.None };
    readonly NumericUpDown interval = new() { Minimum = 15, Maximum = 3600, Value = 60, Width = 70 };
    readonly TextBox search = new() { Width = 230, PlaceholderText = "Поиск устройства или аккаунта" };
    readonly ComboBox filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    readonly Label footer = new() { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(12, 4, 8, 0) };
    readonly List<Session> sessions = [];
    readonly SettingsStore store;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly NotifyIcon tray = new() { Icon = SystemIcons.Information, Text = "Colpak · iCloud", Visible = true };
    Settings settings = new();
    bool closing;
    bool drawing;
    bool ticking;
    bool errorHandling;
    bool closeRequested;
    bool allowClose;
    bool saveFailed;

    public Desk()
    {
        Text = "Колпак · iCloud 0.2 — все устройства";
        Width = 1400; Height = 880; MinimumSize = new Size(1080, 680);
        Font = new Font("Segoe UI", 10); StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(245, 247, 250); ForeColor = Color.FromArgb(25, 30, 40);
        Directory.CreateDirectory(folder);
        store = new SettingsStore(folder);
        LoadSettings();
        interval.Value = Math.Clamp(settings.Interval, 15, 3600);
        var right = new Panel { Dock = DockStyle.Right, Width = 280, Padding = new Padding(8) };
        var title = new Label { Text = "АККАУНТЫ", Dock = DockStyle.Top, Height = 40, Font = new Font(Font, FontStyle.Bold) };
        var add = new Button { Text = "+ Добавить аккаунт", Dock = DockStyle.Bottom, Height = 44 };
        add.Click += async (_, _) => await Guard("account.add", AddAccount);
        right.Controls.Add(accounts); right.Controls.Add(title); right.Controls.Add(add);
        accounts.SizeChanged += (_, _) => { foreach (Control card in accounts.Controls) card.Width = Math.Max(150, accounts.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4); };
        Controls.Add(tabs); Controls.Add(right); Controls.Add(footer);
        var overview = new TabPage("Все устройства");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6), WrapContents = true };
        filter.Items.AddRange(["Все устройства", "Новые", "Режим пропажи", "В последнем ответе"]); filter.SelectedIndex = 0;
        bar.Controls.AddRange([search, filter, new Label { Text = "Проверка, сек:", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, interval]);
        var refresh = new Button { Text = "Проверить", AutoSize = true };
        refresh.Click += async (_, _) => await Guard("refresh.manual", async () => { foreach (var s in sessions.ToList()) await Refresh(s, true); });
        var read = new Button { Text = "Убрать отметки «Новое»", AutoSize = true };
        read.Click += (_, _) => { foreach (var s in sessions) foreach (var d in s.Account.Devices) d.New = false; Save(); DrawGrid(); };
        bar.Controls.Add(refresh); bar.Controls.Add(read);
        var logs = new Button { Text = "Журнал ошибок", AutoSize = true };
        logs.Click += (_, _) => ShowLog(); bar.Controls.Add(logs);
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(231, 236, 244);
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(25, 30, 40);
        grid.DefaultCellStyle.BackColor = Color.White; grid.DefaultCellStyle.ForeColor = Color.FromArgb(25, 30, 40);
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(203, 224, 255); grid.DefaultCellStyle.SelectionForeColor = Color.Black;
        grid.GridColor = Color.FromArgb(224, 229, 236);
        grid.Columns.Add("mark", "Отметка"); grid.Columns.Add("name", "Устройство"); grid.Columns.Add("model", "Модель");
        grid.Columns.Add("account", "Аккаунт"); grid.Columns.Add("status", "Доступность"); grid.Columns.Add("lost", "Режим пропажи");
        grid.Columns.Add("battery", "Заряд"); grid.Columns.Add("location", "Место: дата данных"); grid.Columns.Add("seen", "Ответ получен");
        grid.Columns.Add("fresh", "Данные");
        grid.Columns.Add(new DataGridViewButtonColumn { Name = "open", HeaderText = "", Text = "Открыть", UseColumnTextForButtonValue = true });
        grid.Columns.Add(new DataGridViewButtonColumn { Name = "unlink", HeaderText = "", Text = "Отвязать…", UseColumnTextForButtonValue = true });
        grid.RowTemplate.Height = 34;
        foreach (DataGridViewColumn column in grid.Columns) column.MinimumWidth = column.Name == "battery" ? 55 : 78;
        grid.Columns["name"]!.FillWeight = 150; grid.Columns["account"]!.FillWeight = 135;
        grid.Columns["location"]!.FillWeight = 125; grid.Columns["seen"]!.FillWeight = 125;
        var savedMenu = new ContextMenuStrip();
        savedMenu.Items.Add("Убрать сохранённую запись из программы", null, (_, _) => {
            if (grid.SelectedRows.Count == 0 || grid.SelectedRows[0].Tag is not ValueTuple<Session, Device> row) return;
            if (row.Item2.InLastResponse && row.Item1.Ready) { MessageBox.Show("Устройство есть в последнем ответе Apple. Для отвязки используйте кнопку «Отвязать…»."); return; }
            if (MessageBox.Show($"Убрать только сохранённую запись «{row.Item2.Name}»?\nЭто не изменяет аккаунт iCloud и не отвязывает телефон.", "Сохранённая запись", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            row.Item1.Account.Devices.Remove(row.Item2); Save(); UpdateCard(row.Item1); DrawGrid();
        });
        grid.ContextMenuStrip = savedMenu;
        grid.CellMouseDown += (_, e) => { if (e.Button == MouseButtons.Right && e.RowIndex >= 0) { grid.ClearSelection(); grid.Rows[e.RowIndex].Selected = true; grid.CurrentCell = grid.Rows[e.RowIndex].Cells[0]; } };
        grid.CellContentClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Rows[e.RowIndex].Tag is ValueTuple<Session, Device> row)
            { if (grid.Columns[e.ColumnIndex].Name == "open") ShowDevice(row.Item1, row.Item2, false);
              if (grid.Columns[e.ColumnIndex].Name == "unlink") ShowDevice(row.Item1, row.Item2, true); } };
        overview.Controls.Add(grid); overview.Controls.Add(bar); tabs.TabPages.Add(overview);
        search.TextChanged += (_, _) => DrawGrid(); filter.SelectedIndexChanged += (_, _) => DrawGrid();
        interval.ValueChanged += (_, _) => { settings.Interval = (int)interval.Value; Save(); };
        timer.Tick += async (_, _) => {
            if (ticking || closing) return;
            ticking = true;
            try { await Guard("timer.tick", async () => {
            foreach (var s in sessions.ToList()) {
                if (closing) break;
                await SaveSession(s);
                if (s.LastLoad != default && !s.Ready && !s.Failed && (DateTimeOffset.UtcNow - s.LastLoad).TotalSeconds > 45) {
                    s.State = "Долго нет списка · откройте аккаунт";
                    if (s.Info != null) s.Info.Text = "Apple пока не передал список устройств. Проверьте вход. Кнопка «Перезагрузить» повторит загрузку; «Перезапустить окно» восстановит встроенный компонент.";
                    UpdateCard(s);
                }
                if (!s.Closed && s.Ready && !s.Paused && !s.Busy && !(Visible && tabs.SelectedTab == s.Tab)
                    && (DateTimeOffset.UtcNow - s.LastAttempt).TotalSeconds >= (double)interval.Value)
                    await Refresh(s, false);
            }
            if (DateTime.Now.Second % 10 == 0) DrawGrid();
            }); } finally { ticking = false; }
        };
        FormClosing += async (_, e) => {
            if (allowClose) return;
            e.Cancel = true;
            if (closeRequested) return;
            closeRequested = true; timer.Stop(); Save(); Enabled = false;
            try {
                var cookies = Task.WhenAll(sessions.Select(s => SaveSession(s, true)));
                await Task.WhenAny(cookies, Task.Delay(3000));
            } catch (Exception ex) { Diagnostics.Write("session.close.failed", ex); }
            closing = true; Save(); tray.Visible = false;
            foreach (var s in sessions) { s.Closed = true; s.Epoch++; try { s.Web?.Dispose(); } catch (Exception ex) { Diagnostics.Write("web.dispose", ex); } }
            tray.Dispose(); allowClose = true; BeginInvoke(new Action(Close));
        };
        // Build every session before any asynchronous browser initialization can save state.
        foreach (var a in settings.Accounts) { var s = new Session(a); sessions.Add(s); AddCard(s); }
        DrawGrid(); Save();
        Shown += async (_, _) => await Guard("application.restore", async () => {
            timer.Start();
            if (!string.IsNullOrWhiteSpace(store.Notice)) MessageBox.Show(this, store.Notice, "Восстановление данных");
            foreach (var s in sessions.ToList()) { if (closing) return; await Initialize(s); }
            if (!closing) { tabs.SelectedIndex = 0; DrawGrid(); }
        });
        var trayMenu = new ContextMenuStrip(); trayMenu.Items.Add("Показать", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        trayMenu.Items.Add("Выход", null, (_, _) => Close()); tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };
    }

    void LoadSettings()
    {
        settings = store.Load();
    }

    void Save()
    {
        try {
            store.Save(settings);
            saveFailed = false;
        } catch (Exception ex) { saveFailed = true; Diagnostics.Write("settings.save.failed", ex); footer.Text = "Не удалось сохранить данные. Проверьте свободное место и права на папку приложения."; }
    }

    public void EmergencySave() { try { store.EmergencySave(); } catch (Exception ex) { Diagnostics.Write("settings.emergency.failed", ex); } }

    public void HandleError(string operation, Exception error)
    {
        Diagnostics.Write(operation, error);
        if (errorHandling || closing || IsDisposed) return;
        errorHandling = true;
        try { Save(); footer.Text = "Ошибка обработана. Откройте «Журнал ошибок». Данные сохранены, если запись на диск доступна."; }
        finally { errorHandling = false; }
    }

    async Task Guard(string operation, Func<Task> work)
    {
        if (closing || closeRequested) return;
        try { await work(); } catch (Exception ex) { HandleError(operation, ex); }
    }

    void ShowLog()
    {
        using var form = new Form { Text = "Журнал ошибок · Колпак iCloud 0.2", Width = 920, Height = 600, StartPosition = FormStartPosition.CenterParent };
        string path = Path.Combine(folder, "diagnostics.log");
        var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 10) };
        try { text.Text = File.Exists(path) ? File.ReadAllText(path) : "Ошибки не записаны."; } catch { text.Text = "Не удалось прочитать журнал."; }
        var copy = new Button { Text = "Скопировать журнал", Dock = DockStyle.Bottom, Height = 40 };
        copy.Click += (_, _) => { try { Clipboard.SetText(text.Text); } catch { MessageBox.Show("Не удалось скопировать. Можно выделить текст вручную."); } };
        form.Controls.Add(text); form.Controls.Add(copy); form.ShowDialog(this);
    }

    static string? Prompt(string title, string initial)
    {
        using var form = new Form { Text = title, Width = 440, Height = 170, StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var text = new TextBox { Left = 18, Top = 18, Width = 385, Text = initial, MaxLength = 100 };
        var ok = new Button { Text = "Сохранить", Left = 190, Top = 65, Width = 105, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Отмена", Left = 305, Top = 65, Width = 100, DialogResult = DialogResult.Cancel };
        form.Controls.AddRange([text, ok, cancel]); form.AcceptButton = ok; form.CancelButton = cancel;
        return form.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(text.Text) ? text.Text.Trim() : null;
    }

    async Task AddAccount()
    {
        string? label = Prompt("Название аккаунта / email для подписи", "");
        if (label == null) return;
        var s = new Session(new Account { Label = label }); settings.Accounts.Add(s.Account); Save();
        sessions.Add(s); AddCard(s);
        await Initialize(s); if (!closing && s.Tab != null) tabs.SelectedTab = s.Tab;
    }

    void AddCard(Session s)
    {
        var panel = new TableLayoutPanel { Width = 245, Height = Font.Height * 5 + 20, ColumnCount = 2, RowCount = 1,
            Padding = new Padding(8), Margin = new Padding(0, 0, 0, 8), BackColor = Color.FromArgb(231, 236, 244), ForeColor = Color.FromArgb(25, 30, 40), Tag = s };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
        var label = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, Cursor = Cursors.Hand,
            BackColor = panel.BackColor, ForeColor = Color.FromArgb(25, 30, 40), UseMnemonic = false };
        s.Card = label; label.Click += (_, _) => { if (s.Tab != null) tabs.SelectedTab = s.Tab; };
        var menu = new Button { Text = "⋮", Width = 36, Height = 36, FlatStyle = FlatStyle.Flat,
            BackColor = Color.White, ForeColor = Color.FromArgb(25, 30, 40), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        menu.Click += (_, _) => {
            var cm = new ContextMenuStrip();
            cm.Items.Add("Открыть / войти", null, async (_, _) => await Guard("account.open", async () => { await Initialize(s); if (!closing && s.Tab != null) tabs.SelectedTab = s.Tab; }));
            cm.Items.Add("Перезапустить окно iCloud", null, async (_, _) => await Guard("web.restart.menu", () => Restart(s)));
            cm.Items.Add(s.Paused ? "Продолжить проверки" : "Пауза", null, (_, _) => { s.Paused = !s.Paused; UpdateCard(s); });
            cm.Items.Add("Переименовать", null, (_, _) => { var name = Prompt("Подпись аккаунта", s.Account.Label); if (name != null) { s.Account.Label = name; if (s.Tab != null) s.Tab.Text = name; Save(); UpdateCard(s); DrawGrid(); } });
            cm.Items.Add("Выйти из аккаунта на этом ПК", null, async (_, _) => await Guard("account.logout", () => Logout(s, false)));
            cm.Items.Add("Удалить аккаунт из программы", null, async (_, _) => await Guard("account.remove", () => Logout(s, true)));
            // Dispose after the menu click has been dispatched, not from its Closed event.
            cm.Closed += (_, _) => { if (!closing && IsHandleCreated) BeginInvoke(new Action(() => cm.Dispose())); };
            cm.Show(menu, new Point(0, menu.Height));
        };
        panel.Controls.Add(label, 0, 0); panel.Controls.Add(menu, 1, 0); accounts.Controls.Add(panel);
        panel.Width = Math.Max(150, accounts.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
        UpdateCard(s);
    }

    void UpdateCard(Session s)
    {
        if (closing || s.Closed) return;
        if (s.Card is { IsDisposed: false }) s.Card.Text = $"{s.Account.Label}\n{s.Account.Devices.Count} устройств · {s.Account.Devices.Count(d => d.New)} новых\n{(s.Paused ? "Пауза · " : "")}{s.State}";
    }

    bool Live(Session s, WebView2 web, int epoch) => !closing && !s.Closed && !s.IgnoreResponses
        && !web.IsDisposed && ReferenceEquals(s.Web, web) && s.Epoch == epoch;

    async Task Initialize(Session s)
    {
        if (s.Closed || s.Busy || closing) return;
        if (!s.Failed && s.Web is { IsDisposed: false } && s.Web.CoreWebView2 != null) return;
        s.Busy = true;
        int epoch = ++s.Epoch;
        s.Ready = false; s.Failed = false;
        try {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
            s.Tab ??= new TabPage(s.Account.Label) { BackColor = Color.White, ForeColor = Color.Black };
            if (!tabs.TabPages.Contains(s.Tab)) tabs.TabPages.Add(s.Tab);
            s.Web?.Dispose(); s.Web = null;
            foreach (Control child in s.Tab.Controls.Cast<Control>().ToArray()) child.Dispose();
            s.Tab.Controls.Clear();
            var info = new Label { Dock = DockStyle.Top, Height = Font.Height * 3 + 16, Padding = new Padding(8),
                BackColor = Color.FromArgb(237, 243, 251), ForeColor = Color.Black,
                Text = "Войдите на странице Apple. После входа список появится во вкладке «Все устройства». Открытая вкладка не перезагружается автоматически." };
            s.Info = info;
            var commands = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4), BackColor = Color.White };
            var reload = new Button { Text = "Перезагрузить страницу", AutoSize = true };
            reload.Click += async (_, _) => await Guard("web.reload.button", async () => {
                if (s.Web?.CoreWebView2 == null || s.Failed) { await Restart(s); return; }
                s.LastLoad = DateTimeOffset.UtcNow; s.Web.CoreWebView2.Reload();
            });
            var restart = new Button { Text = "Перезапустить окно iCloud", AutoSize = true };
            restart.Click += async (_, _) => await Guard("web.restart.button", () => Restart(s));
            var journal = new Button { Text = "Журнал", AutoSize = true }; journal.Click += (_, _) => ShowLog();
            commands.Controls.AddRange([reload, restart, journal]);
            var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.White }; s.Web = web;
            s.Tab.Controls.Add(web); s.Tab.Controls.Add(info); s.Tab.Controls.Add(commands);
            if (s.Environment == null) {
                // Compatibility mode for machines with unstable WebView2 GPU rendering.
                var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--disable-gpu" };
                s.Environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(folder, "Profiles", s.Account.Id), options);
                s.Environment.BrowserProcessExited += (_, e) => {
                    Diagnostics.Write("web.browser.exited." + e.BrowserProcessExitKind);
                    if (e.BrowserProcessExitKind != CoreWebView2BrowserProcessExitKind.Normal && !closing && !s.Closed && s.Failed) ScheduleRecovery(s);
                };
            }
            if (closing || s.Closed || s.Epoch != epoch) return;
            await web.EnsureCoreWebView2Async(s.Environment);
            if (!Live(s, web, epoch)) return;
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false; core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => {
                e.Handled = true;
                if (Live(s, web, epoch)) footer.Text = "Дополнительное окно заблокировано. Выполните действие на основной встроенной странице Apple.";
            };
            core.ProcessFailed += (_, e) => {
                if (!Live(s, web, epoch)) return;
                Diagnostics.Write("web.process.failed." + e.ProcessFailedKind);
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive) {
                    s.Failed = true; s.Ready = false; s.State = "Сбой окна iCloud · можно перезапустить";
                    info.Text = "Встроенное окно iCloud перестало отвечать. Список аккаунтов сохранён. Нажмите «Перезапустить окно iCloud».";
                    Save(); UpdateCard(s); DrawGrid();
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) ScheduleRecovery(s);
                }
            };
            core.WebResourceResponseReceived += async (_, e) => {
                // Access COM response objects only inside the protected handler: they may
                // become unavailable after a renderer crash or tab disposal.
                try {
                    if (!Live(s, web, epoch) || !DeviceReader.IsDeviceResponse(e.Request.Uri)) return;
                    int http = e.Response.StatusCode;
                    Diagnostics.Write("devices.http." + http);
                    if (http != 200) {
                        s.State = $"Ответ Apple: HTTP {http}";
                        if (http is 401 or 403) { s.Ready = false; s.Paused = true; s.State += " · проверьте вход"; }
                        UpdateCard(s); return;
                    }
                    using var stream = await e.Response.GetContentAsync();
                    if (stream == null || !Live(s, web, epoch)) return;
                    using var reader = new StreamReader(stream);
                    string json = await reader.ReadToEndAsync();
                    if (!Live(s, web, epoch)) return;
                    var devices = DeviceReader.Parse(json, DateTimeOffset.UtcNow);
                    if (devices == null) { s.State = "Не удалось распознать список Apple"; Diagnostics.Write("devices.format.unrecognized"); UpdateCard(s); return; }
                    var added = DeviceReader.Merge(s.Account, devices);
                    // Commit before drawing, notification APIs or further awaits can fail.
                    Save();
                    s.Ready = true; s.Failed = false; s.LastReply = DateTimeOffset.UtcNow;
                    s.State = $"Обновлено {DateTime.Now:HH:mm:ss}";
                    Diagnostics.Write("devices.received.count." + devices.Count);
                    UpdateCard(s); DrawGrid();
                    if (added.Count > 0) {
                        try {
                            System.Media.SystemSounds.Asterisk.Play();
                            tray.ShowBalloonTip(7000, ("Новые устройства · " + s.Account.Label).Truncate(60),
                                string.Join(", ", added.Select(d => d.Name)).Truncate(240), ToolTipIcon.Info);
                        } catch (Exception ex) { Diagnostics.Write("notification.failed", ex); }
                    }
                    await SaveSession(s, true);
                } catch (Exception ex) {
                    Diagnostics.Write("devices.response.failed", ex);
                    if (Live(s, web, epoch)) { s.State = "Ответ не прочитан · данные сохранены"; UpdateCard(s); }
                }
            };
            core.NavigationCompleted += async (_, e) => await Guard("web.navigation.completed", async () => {
                if (!Live(s, web, epoch)) return;
                Diagnostics.Write(e.IsSuccess ? "web.navigation.ok" : "web.navigation.failed." + e.WebErrorStatus);
                if (!e.IsSuccess) { s.State = "Ошибка загрузки · " + e.WebErrorStatus; UpdateCard(s); }
                await SaveSession(s, true);
            });
            try { await CookieVault.Restore(core.CookieManager, VaultPath(s), s.Account.Id); }
            catch (Exception ex) { Diagnostics.Write("session.restore.failed", ex); }
            if (!Live(s, web, epoch)) return;
            s.LastLoad = s.LastAttempt = DateTimeOffset.UtcNow;
            s.State = "Ожидаю вход / список Apple"; UpdateCard(s);
            core.Navigate("https://www.icloud.com/find/");
        } catch (WebView2RuntimeNotFoundException ex) {
            Diagnostics.Write("web.runtime.missing", ex); s.Failed = true;
            s.State = "Нужен Microsoft WebView2"; UpdateCard(s);
            MessageBox.Show(this, "Установите Microsoft Edge WebView2 Runtime с сайта Microsoft, затем перезапустите программу.\nhttps://developer.microsoft.com/microsoft-edge/webview2/", "Нет WebView2");
        } catch (Exception ex) {
            Diagnostics.Write("web.initialize.failed", ex); s.Failed = true;
            s.State = "Окно iCloud не запущено · журнал"; UpdateCard(s);
        } finally { s.Busy = false; }
    }

    string VaultPath(Session s) => Path.Combine(folder, "Profiles", s.Account.Id, "session.dpapi");

    async Task SaveSession(Session s, bool force = false)
    {
        if (closing || s.Closed || s.IgnoreResponses || s.CookieBusy || s.Web is not { IsDisposed: false } web
            || web.CoreWebView2 == null || s.Failed || (!force && (DateTimeOffset.UtcNow - s.LastCookieSave).TotalSeconds < 30)) return;
        s.CookieBusy = true; s.LastCookieSave = DateTimeOffset.UtcNow; int epoch = s.Epoch;
        try {
            var cookies = await web.CoreWebView2.CookieManager.GetCookiesAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            if (!Live(s, web, epoch)) return;
            CookieVault.Save(VaultPath(s), s.Account.Id, cookies);
            s.LastCookieSave = DateTimeOffset.UtcNow;
        } catch (Exception ex) { Diagnostics.Write("session.save.failed", ex); }
        finally { s.CookieBusy = false; }
    }

    void ScheduleRecovery(Session s)
    {
        if (closing || closeRequested || s.Closed || s.Restarting || s.Busy || s.Recovering || s.RecoveryCount >= 2 || !IsHandleCreated) return;
        s.Recovering = true; s.RecoveryCount++;
        BeginInvoke(new Action(async () => {
            try { await Task.Delay(750); await Guard("web.recover", () => Restart(s, true)); }
            finally { s.Recovering = false; }
        }));
    }

    async Task Restart(Session s, bool automatic = false)
    {
        if (closing || s.Closed || s.Busy || s.Restarting) return;
        s.Restarting = true;
        try {
        if (!automatic) s.RecoveryCount = 0;
        await SaveSession(s, true); Save();
        s.Epoch++; s.Ready = false; s.Failed = true; s.Busy = true;
        var old = s.Web; s.Web = null;
        try { old?.Dispose(); } catch (Exception ex) { Diagnostics.Write("web.dispose.restart", ex); }
        await Task.Delay(500);
        if (closing || s.Closed) return;
        s.Busy = false;
        await Initialize(s);
        if (!automatic && !closing && s.Tab != null) tabs.SelectedTab = s.Tab;
        } finally { s.Restarting = false; s.Busy = false; }
    }

    async Task Refresh(Session s, bool manual)
    {
        if (s.Closed || s.Busy || s.Web?.CoreWebView2 == null || s.Paused) return;
        if (s.Failed) { if (manual) await Restart(s); return; }
        if (!s.Ready && !manual) { s.State = "Откройте аккаунт и войдите в Apple"; UpdateCard(s); return; }
        if (Visible && tabs.SelectedTab == s.Tab) { footer.Text = "Открытая вкладка не перезагружается, чтобы не прервать вход или действие. Вернитесь в «Все устройства»."; return; }
        if (!manual && (DateTimeOffset.UtcNow - s.LastReply).TotalSeconds > Math.Max(180, (int)interval.Value * 3)) {
            s.Paused = true; s.State = "Нет свежих данных · проверьте вход"; UpdateCard(s); DrawGrid(); return;
        }
        s.LastAttempt = DateTimeOffset.UtcNow;
        try { s.LastLoad = DateTimeOffset.UtcNow; s.Web.CoreWebView2.Reload(); s.State = "Запрашиваю список…"; UpdateCard(s); }
        catch (Exception ex) { Diagnostics.Write("web.refresh.failed", ex); s.State = "Ошибка обновления · журнал"; UpdateCard(s); }
        await Task.CompletedTask;
    }

    void DrawGrid()
    {
        if (closing || drawing || grid.IsDisposed) return;
        drawing = true;
        grid.SuspendLayout();
        try {
        string? selected = grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Tag is ValueTuple<Session, Device> old ? old.Item1.Account.Id + ":" + old.Item2.Id : null;
        int scroll = grid.FirstDisplayedScrollingRowIndex;
        grid.Rows.Clear(); int count = 0;
        foreach (var s in sessions) foreach (var d in s.Account.Devices.OrderByDescending(x => x.New).ThenBy(x => x.Name)) {
            if (filter.SelectedIndex == 1 && !d.New || filter.SelectedIndex == 2 && d.Lost != "Включён" && d.Lost != "Ожидает включения") continue;
            if (filter.SelectedIndex == 3 && !d.InLastResponse) continue;
            if (!(d.Name + " " + d.Model + " " + s.Account.Label).Contains(search.Text, StringComparison.OrdinalIgnoreCase)) continue;
            bool fresh = s.Ready && (DateTimeOffset.UtcNow - s.LastReply).TotalSeconds < Math.Max(120, (int)interval.Value * 2) && d.InLastResponse;
            int i = grid.Rows.Add(d.New ? "НОВОЕ" : "", d.Name, d.Model, s.Account.Label, d.Status, d.Lost, d.Battery,
                d.Location, d.Seen.ToLocalTime().ToString("dd.MM HH:mm:ss"), !d.InLastResponse && s.Ready ? "Нет в ответе Apple" : fresh ? "Получены" : "Сохранённые");
            var row = grid.Rows[i]; row.Tag = (s, d);
            if (d.New) row.DefaultCellStyle.BackColor = Color.FromArgb(226, 246, 235);
            else if (d.Lost == "Включён") row.DefaultCellStyle.BackColor = Color.FromArgb(255, 237, 214);
            if (!fresh) row.DefaultCellStyle.ForeColor = Color.DimGray;
            if (s.Account.Id + ":" + d.Id == selected) { row.Selected = true; grid.CurrentCell = row.Cells[0]; }
            count++;
        }
        if (scroll >= 0 && scroll < grid.Rows.Count) grid.FirstDisplayedScrollingRowIndex = scroll;
        footer.Text = $"Показано: {count} · Аккаунтов: {sessions.Count} · Сохранённые данные могут быть устаревшими. «Утерян» = режим пропажи Apple.\nУдаление и прочие действия выполняются на встроенной странице Apple во вкладке аккаунта.";
        if (saveFailed) footer.Text = "Не удалось записать данные на диск. Откройте «Журнал ошибок»; проверьте свободное место и права на папку приложения.";
        } catch (Exception ex) { Diagnostics.Write("grid.draw.failed", ex); }
        finally { grid.ResumeLayout(); drawing = false; }
    }

    void ShowDevice(Session s, Device d, bool unlink)
    {
        if (s.Tab == null || s.Web?.CoreWebView2 == null) { MessageBox.Show("Сначала откройте аккаунт через меню ⋮ справа."); return; }
        string details = $"Аккаунт: {s.Account.Label}\nУстройство: {d.Name}\nМодель: {d.Model}\nID Apple: {d.Id}\nРежим пропажи по последнему ответу: {d.Lost}";
        if (unlink && MessageBox.Show(details + "\n\nСейчас откроется встроенная страница Apple этого аккаунта. Выберите именно это устройство и нажмите «Удалить это устройство» / «Удалить из аккаунта», если Apple предлагает действие.\n\nУдаление может снять блокировку активации. Не выбирайте стирание, если не хотите удалить данные телефона.\n\nПерейти к действиям внутри программы?", "Отвязка устройства", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        s.Info!.Text = $"{s.Account.Label}  →  {d.Name} ({d.Model})\nВыберите устройство в списке Apple. Проверки этой вкладки приостановлены, пока она открыта.";
        tabs.SelectedTab = s.Tab;
    }

    async Task Logout(Session s, bool remove)
    {
        if (s.Busy || s.Closed) return;
        if (MessageBox.Show($"{s.Account.Label}\n\n{(remove ? "Удалить аккаунт из программы и очистить локальный вход?" : "Очистить вход Apple и список устройств на этом ПК?")}\nЭто не отвязывает телефоны и не удаляет сам Apple Account.", "Аккаунт", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        s.Paused = true; s.Ready = false; s.Epoch++;
        if (s.Web?.CoreWebView2 == null) await Initialize(s);
        if (s.Web?.CoreWebView2 == null) { MessageBox.Show("Не удалось открыть профиль для очистки. Вход не очищен, аккаунт оставлен в программе."); return; }
        s.Busy = true;
        s.IgnoreResponses = true;
        try {
            s.Web.CoreWebView2.Stop(); s.Web.CoreWebView2.Navigate("about:blank");
            await s.Web.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
            if (File.Exists(VaultPath(s))) File.Delete(VaultPath(s));
            if (File.Exists(VaultPath(s) + ".tmp")) File.Delete(VaultPath(s) + ".tmp");
            s.Account.Devices.Clear(); s.Account.Baseline = false;
            if (remove) {
                settings.Accounts.Remove(s.Account); settings.DetachedProfiles.Add(s.Account.Id); Save();
                s.Closed = true; s.Web.Dispose(); if (s.Tab != null) tabs.TabPages.Remove(s.Tab);
                var card = accounts.Controls.Cast<Control>().FirstOrDefault(c => ReferenceEquals(c.Tag, s));
                if (card != null) { accounts.Controls.Remove(card); card.Dispose(); } sessions.Remove(s);
            } else {
                s.State = "Вход очищен · откройте аккаунт";
                s.Busy = false; s.IgnoreResponses = false;
                // Attach fresh handlers with a new generation after clearing this login.
                await Restart(s); UpdateCard(s);
            }
            Save(); DrawGrid();
        } catch (Exception ex) { Diagnostics.Write("account.clear.failed", ex); MessageBox.Show("Не удалось полностью очистить вход. Проверьте «Журнал ошибок». Проверки приостановлены."); }
        finally { s.Busy = false; s.IgnoreResponses = false; }
    }
}

static class TextExtensions
{
    public static string Truncate(this string text, int length) => text.Length <= length ? text : text[..length] + "…";
}
