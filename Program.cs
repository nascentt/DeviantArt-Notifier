using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;
using System.Windows.Forms;

namespace DeviantArtNotifier;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var notifyCurrentItems = args.Contains("--notify-current", StringComparer.OrdinalIgnoreCase);
        Application.Run(new MainForm(notifyCurrentItems));
    }
}

internal sealed class MainForm : Form
{
    private readonly NumericUpDown _interval = new() { Minimum = 2, Maximum = 120, Value = 15, Width = 65 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(560, 0), Text = "Not connected" };
    private readonly Label _lastCheck = new() { AutoSize = true, Text = "Never checked" };
    private readonly DataGridView _grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
    private readonly Button _connect = new() { Text = "Connect to DeviantArt", AutoSize = true, Padding = new Padding(14, 8, 14, 8) };
    private readonly Button _check = new() { Text = "Refresh", AutoSize = true };
    private readonly CheckBox _monitorNotifications = new() { Text = "Monitor notifications", AutoSize = true, Checked = true };
    private readonly CheckBox _launchAtStartup = new() { Text = "Launch when I sign in to Windows", AutoSize = true, Checked = true };
    private readonly Button _settingsButton = new() { Text = "Settings", AutoSize = true };
    private readonly ComboBox _jsonPicker = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly TextBox _jsonView = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font(FontFamily.GenericMonospace, 9) };
    private readonly FlowLayoutPanel _notificationTypeOptions = new() { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
    private readonly Button _disconnect = new() { Text = "Disconnect from DeviantArt", AutoSize = true };
    private readonly Button _reconnect = new() { Text = "Reconnect to DeviantArt", AutoSize = true };
    private readonly Button _backFromSettings = new() { Text = "Back", AutoSize = true };
    private readonly Panel _connectView = new() { Dock = DockStyle.Fill };
    private readonly Panel _mainView = new() { Dock = DockStyle.Fill };
    private readonly Panel _settingsView = new() { Dock = DockStyle.Fill };
    private readonly Label _connectStatus = new() { AutoSize = true, Text = "Connect once to start checking your DeviantArt activity." };
    private readonly NotifyIcon _tray = new() { Text = "DeviantArt Notifier", Visible = true };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 * 60 * 1000 };
    private readonly HttpClient _http;
    private readonly SettingsStore _store = new();
    private readonly Queue<(NotificationItem Item, bool Force)> _windowsNotificationQueue = new();
    private readonly HashSet<string> _queuedWindowsNotificationIds = new(StringComparer.Ordinal);
    private readonly bool _notifyCurrentItemsOnStartup;
    private NotificationItem? _activeWindowsNotification;
    private bool _reconnectRequired;
    private bool _unauthorizedRefreshAttemptedThisCheck;
    private AppSettings _settings;
    private bool _showingWindowsNotifications;
    private bool _firstSuccessfulCheck;
    private bool _checking;
    private bool _allowClose;

    private const string DefaultClientId = "88889";
    private const string DefaultRedirectUri = "http://127.0.0.1:43821/callback/";
    private const string RequiredScope = "message";
    private static readonly string[] DocumentedNotificationTypes = ["feedback.comment", "feedback.reply", "feedback.activity", "mention"];
    private const string NotificationsEndpoint = "https://www.deviantart.com/api/v1/oauth2/messages/feed?stack=false";

    public MainForm(bool notifyCurrentItemsOnStartup = false)
    {
        _notifyCurrentItemsOnStartup = notifyCurrentItemsOnStartup;
        Text = "DeviantArt Notifier";
        MinimumSize = new Size(850, 520);
        Size = new Size(1120, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = LoadNotifierIcon();
        _tray.Icon = (Icon)Icon.Clone();

        _settings = _store.Load();
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DeviantArtNotifier/0.1 (personal Windows notification checker)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        BuildLayout();
        LoadSettingsIntoControls();
        WireEvents();
    }

    private static Icon LoadNotifierIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "DeviantArtMark.ico");
        return new Icon(path);
    }

    private void BuildLayout()
    {
        BuildConnectView();
        BuildMainView();
        BuildSettingsView();
        Controls.Add(_settingsView);
        Controls.Add(_mainView);
        Controls.Add(_connectView);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open DeviantArt notifications", null, (_, _) => Process.Start(new ProcessStartInfo("https://www.deviantart.com/notifications") { UseShellExecute = true }));
        menu.Items.Add("Settings", null, (_, _) => { if (!string.IsNullOrWhiteSpace(_settings.AccessToken)) ShowSettingsView(); });
        menu.Items.Add("Show window", null, (_, _) => RestoreWindow());
        menu.Items.Add("Exit", null, (_, _) => { _allowClose = true; Close(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => RestoreWindow();
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_reconnectRequired)
            {
                RestoreWindow();
                ShowSettingsView();
                return;
            }
            OpenActiveNotificationLink();
        };
    }

    private void BuildConnectView()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(24) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var card = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Anchor = AnchorStyles.None, Padding = new Padding(24) };
        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "DeviantArtMark.png");
        if (File.Exists(logoPath)) card.Controls.Add(new PictureBox { Image = Image.FromFile(logoPath), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(72, 72), Margin = new Padding(0, 0, 0, 14) });
        card.Controls.Add(new Label { Text = "DeviantArt Notifier", AutoSize = true, Font = new Font(Font.FontFamily, 22, FontStyle.Bold), Margin = new Padding(0, 0, 0, 10) });
        card.Controls.Add(new Label { Text = "Get Windows alerts for replies and mentions without browser notifications.", AutoSize = true, MaximumSize = new Size(470, 0), TextAlign = ContentAlignment.MiddleCenter, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 18) });
        _connect.Margin = new Padding(0, 0, 0, 12);
        card.Controls.Add(_connect);
        card.Controls.Add(_connectStatus);
        layout.Controls.Add(card, 0, 1);
        _connectView.Controls.Add(layout);
    }

    private void BuildMainView()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Padding = new Padding(0, 0, 0, 10) };
        header.Controls.Add(new Label { Text = "DeviantArt Notifier", AutoSize = true, Font = new Font(Font.FontFamily, 18, FontStyle.Bold), Margin = new Padding(0, 4, 16, 4) });
        header.Controls.Add(new Label { Text = "Connected", AutoSize = true, ForeColor = Color.SeaGreen, Margin = new Padding(0, 11, 0, 0) });
        layout.Controls.Add(header, 0, 0);

        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 6, RowCount = 1, Padding = new Padding(0, 0, 0, 8) };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _check.Anchor = AnchorStyles.Left;
        _settingsButton.Anchor = AnchorStyles.Left;
        _status.Anchor = AnchorStyles.Left;
        _lastCheck.Anchor = AnchorStyles.Left;
        actions.Controls.Add(_check, 0, 0);
        actions.Controls.Add(_settingsButton, 1, 0);
        actions.Controls.Add(new Label { Text = "Status:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(14, 0, 4, 0) }, 2, 0);
        actions.Controls.Add(_status, 3, 0);
        actions.Controls.Add(new Label { Text = "Last check:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(14, 0, 4, 0) }, 4, 0);
        actions.Controls.Add(_lastCheck, 5, 0);
        layout.Controls.Add(actions, 0, 1);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Received", HeaderText = "Received", FillWeight = 20 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Type", HeaderText = "Type", FillWeight = 16 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "From", HeaderText = "From", FillWeight = 20 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Details", HeaderText = "Notification", FillWeight = 44 });
        layout.Controls.Add(_grid, 0, 2);
        _mainView.Controls.Add(layout);
    }

    private void BuildSettingsView()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Settings", AutoSize = true, Font = new Font(Font.FontFamily, 20, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12) }, 0, 0);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var general = new TabPage("General");
        var generalBody = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16) };
        generalBody.Controls.Add(_monitorNotifications);
        generalBody.Controls.Add(_launchAtStartup);
        var pollRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 12) };
        pollRow.Controls.Add(new Label { Text = "Check for new messages every", AutoSize = true, Margin = new Padding(0, 8, 8, 3) });
        pollRow.Controls.Add(_interval);
        pollRow.Controls.Add(new Label { Text = "minutes", AutoSize = true, Margin = new Padding(8, 8, 0, 3) });
        generalBody.Controls.Add(pollRow);
        generalBody.Controls.Add(new Label { Text = "Authorization stays on this PC and is protected with Windows DPAPI.", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 20) });
        generalBody.Controls.Add(_reconnect);
        generalBody.Controls.Add(_disconnect);
        general.Controls.Add(generalBody);

        var alertTypesPage = new TabPage("Alert types");
        var alertTypesLayout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 2 };
        alertTypesLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        alertTypesLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        alertTypesLayout.Controls.Add(new Label { Text = "Choose which documented feedback and mention categories can trigger Windows alerts. New/unrecognized API types are added enabled by default; feed items remain visible in the dashboard.", AutoSize = true, MaximumSize = new Size(760, 0), Margin = new Padding(0, 0, 0, 10) }, 0, 0);
        var typeOptionsScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        typeOptionsScroll.Controls.Add(_notificationTypeOptions);
        alertTypesLayout.Controls.Add(typeOptionsScroll, 0, 1);
        alertTypesPage.Controls.Add(alertTypesLayout);

        var jsonPage = new TabPage("Message JSON");
        var jsonLayout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 3 };
        jsonLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        jsonLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        jsonLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        jsonLayout.Controls.Add(new Label { Text = "Inspect a selected message's raw API record. Message content is personal; this view stays local.", AutoSize = true, Margin = new Padding(0, 0, 0, 8) }, 0, 0);
        jsonLayout.Controls.Add(_jsonPicker, 0, 1);
        jsonLayout.Controls.Add(_jsonView, 0, 2);
        jsonPage.Controls.Add(jsonLayout);
        tabs.TabPages.Add(general);
        tabs.TabPages.Add(alertTypesPage);
        tabs.TabPages.Add(jsonPage);
        tabs.SelectedIndexChanged += (_, _) => { if (tabs.SelectedTab == jsonPage) RefreshJsonChoices(_grid.CurrentRow?.Tag as NotificationItem); };
        layout.Controls.Add(tabs, 0, 1);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(_backFromSettings);
        layout.Controls.Add(footer, 0, 2);
        _settingsView.Controls.Add(layout);
    }

    private void LoadSettingsIntoControls()
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId)) _settings.ClientId = DefaultClientId;
        if (string.IsNullOrWhiteSpace(_settings.RedirectUri)) _settings.RedirectUri = DefaultRedirectUri;
        _settings.Scopes = RequiredScope;
        _firstSuccessfulCheck = _settings.HasBaseline;
        _interval.Value = Math.Clamp(_settings.PollMinutes, 2, 120);
        _monitorNotifications.Checked = _settings.MonitorNotifications;
        _launchAtStartup.Checked = _settings.LaunchAtStartup;
        try { ApplyStartupShortcut(_settings.LaunchAtStartup); }
        catch (Exception ex)
        {
            _settings.LaunchAtStartup = false;
            _launchAtStartup.Checked = false;
            MessageBox.Show(this, "Could not update the Windows Startup shortcut: " + FriendlyError(ex), "Startup option", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        _settings.CachedNotifications = _settings.CachedNotifications.Select(NotificationParser.UpgradeCached).ToList();
        foreach (var n in _settings.CachedNotifications)
            AddRow(n);
        RefreshNotificationTypeOptions(_settings.CachedNotifications.Select(n => n.Kind));
        _store.Save(_settings);
        RefreshJsonChoices();
        if (!string.IsNullOrWhiteSpace(_settings.AccessToken))
        {
            ShowMainView();
            SetStatus("Connected. Checking for new activity…");
        }
        else ShowConnectView();
    }

    private void RefreshNotificationTypeOptions(IEnumerable<string>? observedTypes = null)
    {
        var types = new HashSet<string>(_settings.DiscoveredNotificationTypes.Select(NotificationTypeFilter.PreferenceKey), StringComparer.OrdinalIgnoreCase);
        types.UnionWith(DocumentedNotificationTypes);
        foreach (var type in _settings.CachedNotifications.Select(n => n.Kind).Concat(observedTypes ?? []))
            if (!string.IsNullOrWhiteSpace(type)) types.Add(NotificationTypeFilter.PreferenceKey(type));
        _settings.DiscoveredNotificationTypes = types.OrderBy(type => type, StringComparer.OrdinalIgnoreCase).ToList();

        _notificationTypeOptions.SuspendLayout();
        _notificationTypeOptions.Controls.Clear();
        if (types.Count == 0)
        {
            _notificationTypeOptions.Controls.Add(new Label { Text = "No API notification types received yet. Refresh after connecting to discover them.", AutoSize = true, ForeColor = SystemColors.GrayText });
        }
        else
        {
            foreach (var type in _settings.DiscoveredNotificationTypes)
            {
                var option = new CheckBox
                {
                    AutoSize = true,
                    Text = NotificationTypeFilter.DisplayName(type),
                    Tag = type,
                    Checked = NotificationTypeFilter.IsEnabled(type, _settings.DisabledNotificationTypes),
                    Margin = new Padding(3, 4, 3, 4)
                };
                option.CheckedChanged += (_, _) =>
                {
                    var disabled = new HashSet<string>(_settings.DisabledNotificationTypes, StringComparer.OrdinalIgnoreCase);
                    if (option.Checked) disabled.Remove(type);
                    else disabled.Add(type);
                    _settings.DisabledNotificationTypes = disabled.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
                    _store.Save(_settings);
                };
                _notificationTypeOptions.Controls.Add(option);
            }
        }
        _notificationTypeOptions.ResumeLayout();
    }

    private void WireEvents()
    {
        _connect.Click += async (_, _) => await ConnectAsync();
        _check.Click += async (_, _) => await CheckNowAsync();
        _settingsButton.Click += (_, _) => ShowSettingsView();
        _monitorNotifications.CheckedChanged += (_, _) => SetMonitoring(_monitorNotifications.Checked);
        _launchAtStartup.CheckedChanged += LaunchAtStartupChanged;
        _backFromSettings.Click += (_, _) => ShowMainView();
        _reconnect.Click += async (_, _) => { ShowConnectView(); await ConnectAsync(); };
        _disconnect.Click += (_, _) => Disconnect();
        _timer.Tick += async (_, _) => await CheckNowAsync();
        _interval.ValueChanged += (_, _) => { if (_timer.Enabled) _timer.Interval = (int)_interval.Value * 60 * 1000; SaveSettingsFromControls(); };
        _jsonPicker.SelectedIndexChanged += JsonPickerSelectedIndexChanged;
        Shown += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_settings.AccessToken)) return;
            SetMonitoring(_settings.MonitorNotifications, checkImmediately: false);
            await CheckNowAsync();
            if (_notifyCurrentItemsOnStartup)
            {
                var currentItems = _settings.CachedNotifications.ToList();
                QueueWindowsNotifications(currentItems, force: true);
                SetStatus($"Queued a Windows notification for each of {currentItems.Count} current item(s).");
            }
        };
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is NotificationItem item && Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http"))
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        };
        FormClosing += (_, e) =>
        {
            if (!_allowClose && _timer.Enabled && _tray.Visible)
            {
                e.Cancel = true;
                Hide();
                _tray.ShowBalloonTip(1800, "DeviantArt Notifier", "Still monitoring in the notification area.", ToolTipIcon.Info);
            }
        };
    }

    private void SaveSettingsFromControls()
    {
        _settings.Scopes = RequiredScope;
        _settings.PollMinutes = (int)_interval.Value;
        _settings.MonitorNotifications = _monitorNotifications.Checked;
        _settings.LaunchAtStartup = _launchAtStartup.Checked;
        _store.Save(_settings);
    }

    private void ShowConnectView(string? status = null)
    {
        _mainView.Visible = false;
        _settingsView.Visible = false;
        _connectView.Visible = true;
        _connectView.BringToFront();
        _connectStatus.Text = status ?? "Connect once to start checking your DeviantArt activity.";
    }

    private void ShowMainView()
    {
        _connectView.Visible = false;
        _settingsView.Visible = false;
        _mainView.Visible = true;
        _mainView.BringToFront();
    }

    private void ShowSettingsView()
    {
        if (string.IsNullOrWhiteSpace(_settings.AccessToken)) { ShowConnectView(); return; }
        RefreshJsonChoices(_grid.CurrentRow?.Tag as NotificationItem);
        _connectView.Visible = false;
        _mainView.Visible = false;
        _settingsView.Visible = true;
        _settingsView.BringToFront();
    }

    private void RefreshJsonChoices(NotificationItem? preferred = null)
    {
        var items = _grid.Rows.Cast<DataGridViewRow>()
            .Select(row => row.Tag as NotificationItem)
            .Where(item => item is not null)
            .Cast<NotificationItem>()
            .DistinctBy(item => item.Key)
            .ToList();
        _jsonPicker.SelectedIndexChanged -= JsonPickerSelectedIndexChanged;
        _jsonPicker.DataSource = null;
        _jsonPicker.DisplayMember = nameof(NotificationItem.JsonLabel);
        _jsonPicker.DataSource = items;
        _jsonPicker.SelectedIndexChanged += JsonPickerSelectedIndexChanged;
        if (preferred is not null)
            _jsonPicker.SelectedItem = items.FirstOrDefault(item => item.Key == preferred.Key);
        UpdateJsonView();
    }

    private void JsonPickerSelectedIndexChanged(object? sender, EventArgs e) => UpdateJsonView();

    private void UpdateJsonView()
    {
        if (_jsonPicker.SelectedItem is not NotificationItem item)
        {
            _jsonView.Text = "No messages are loaded yet. Connect and check for activity first.";
            return;
        }
        var raw = item.RawJson;
        if (string.IsNullOrWhiteSpace(raw) && item.Summary.TrimStart().StartsWith('{')) raw = item.Summary;
        if (string.IsNullOrWhiteSpace(raw))
        {
            _jsonView.Text = "Raw API data is not available for this cached message. Click Refresh to reload it.";
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(raw);
            _jsonView.Text = JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException) { _jsonView.Text = raw; }
    }

    private void Disconnect()
    {
        var answer = MessageBox.Show(this, "Disconnect this app from DeviantArt? This removes the locally saved authorization; you can connect again later.", "Disconnect from DeviantArt", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        _timer.Stop();
        _settings.AccessToken = "";
        _settings.RefreshToken = "";
        _settings.AccessTokenExpiresUtc = DateTimeOffset.MinValue;
        _settings.HasBaseline = false;
        _firstSuccessfulCheck = false;
        SaveSettingsFromControls();
        ShowConnectView("Disconnected. Connect again whenever you want to resume checking.");
    }

    private async Task ConnectAsync()
    {
        SaveSettingsFromControls();
        SetBusy(true);
        _connectStatus.Text = "Waiting for DeviantArt authorization in your browser…";
        try
        {
            var tokens = await OAuthFlow.AuthorizeAsync(_http, _settings, CancellationToken.None);
            _settings.AccessToken = tokens.AccessToken;
            _settings.RefreshToken = tokens.RefreshToken;
            _reconnectRequired = false;
            _unauthorizedRefreshAttemptedThisCheck = false;
            _settings.AccessTokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(tokens.ExpiresIn, 60));
            _store.Save(_settings);
            ShowMainView();
            SetMonitoring(_settings.MonitorNotifications, checkImmediately: false);
            SetStatus("Connected. Loading your DeviantArt activity…");
            await CheckNowCoreAsync();
        }
        catch (Exception ex)
        {
            var message = FriendlyError(ex);
            if (!string.IsNullOrWhiteSpace(_settings.AccessToken))
            {
                ShowMainView();
                SetStatus("Connected, but the initial check failed: " + message);
            }
            else ShowConnectView("Connection failed: " + message);
            MessageBox.Show(this, message, "DeviantArt connection failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { SetBusy(false); }
    }

    private async Task CheckNowAsync()
    {
        if (_checking) return;
        SaveSettingsFromControls();
        if (string.IsNullOrWhiteSpace(_settings.AccessToken))
        {
            SetStatus("Not authorized yet. Click Connect to DeviantArt first.");
            return;
        }
        SetBusy(true);
        try { await CheckNowCoreAsync(); }
        catch (ReauthorizationRequiredException ex)
        {
            NotifyReconnectRequired(ex.Message);
            _lastCheck.Text = DateTime.Now.ToString("g");
        }
        catch (Exception ex)
        {
            SetStatus("Check failed: " + FriendlyError(ex));
            _lastCheck.Text = DateTime.Now.ToString("g");
        }
        finally { SetBusy(false); }
    }

    private async Task CheckNowCoreAsync()
    {
        if (_checking) return;
        _checking = true;
        _unauthorizedRefreshAttemptedThisCheck = false;
        try
        {
            await EnsureFreshTokenAsync();
            var allItems = new List<NotificationItem>();
            allItems.AddRange(await FetchCursorPagesAsync(NotificationsEndpoint));
            foreach (var (feedbackType, fallbackKind) in new[] { ("comments", "feedback.comment"), ("replies", "feedback.reply"), ("activity", "feedback.activity") })
            {
                var endpoint = $"https://www.deviantart.com/api/v1/oauth2/messages/feedback?type={feedbackType}&stack=false&limit=50&offset=0";
                allItems.AddRange(await FetchOffsetPagesAsync(endpoint, fallbackKind));
            }
            allItems.AddRange(await FetchOffsetPagesAsync("https://www.deviantart.com/api/v1/oauth2/messages/mentions?stack=false&limit=50&offset=0", "mention"));
            var items = allItems
                .GroupBy(item => item.Key, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(item => item.IsNew).First())
                .ToList();
            RefreshNotificationTypeOptions(items.Select(item => item.Kind));
            var ids = new HashSet<string>(_settings.SeenIds, StringComparer.Ordinal);
            var pendingWindowsAlerts = new List<NotificationItem>();
            foreach (var item in items)
            {
                AddRow(item);
                ids.Add(item.Key);
                if (_settings.MonitorNotifications && item.IsUnseen && NotificationTypeFilter.IsEnabled(item.Kind, _settings.DisabledNotificationTypes) && !_queuedWindowsNotificationIds.Contains(item.Key))
                    pendingWindowsAlerts.Add(item);
            }
            RefreshJsonChoices();

            var establishingBaseline = !_firstSuccessfulCheck;
            _firstSuccessfulCheck = true;
            _settings.HasBaseline = true;
            _settings.SeenIds = ids.TakeLast(500).ToList();
            if (pendingWindowsAlerts.Count > 0)
                QueueWindowsNotifications(pendingWindowsAlerts);
            _settings.CachedNotifications = items.Take(60).ToList();
            _store.Save(_settings);

            if (pendingWindowsAlerts.Count > 0)
                SetStatus($"Found {pendingWindowsAlerts.Count} unseen notification(s); queued a Windows alert for each.");
            else if (establishingBaseline)
                SetStatus(_settings.MonitorNotifications
                    ? $"Loaded {items.Count} item(s); none are currently unseen."
                    : $"Loaded {items.Count} existing item(s); automatic alerts are off.");
            else if (!_settings.MonitorNotifications)
                SetStatus($"Checked {items.Count} item(s). Automatic alerts are off.");
            else SetStatus($"Checked successfully. {items.Count} item(s); none are currently unseen.");
            _lastCheck.Text = DateTime.Now.ToString("g");
        }
        finally { _checking = false; }
    }

    private async Task<List<NotificationItem>> FetchCursorPagesAsync(string endpoint)
    {
        const int maximumPages = 1000;
        var items = new List<NotificationItem>();
        var usedCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < maximumPages; page++)
        {
            var pageUrl = cursor is null ? endpoint : $"{endpoint}&cursor={Uri.EscapeDataString(cursor)}";
            var (pageItems, pageInfo) = await FetchNotificationPageAsync(pageUrl);
            items.AddRange(pageItems);
            if (!pageInfo.HasMore) return items;
            if (string.IsNullOrWhiteSpace(pageInfo.Cursor) || !usedCursors.Add(pageInfo.Cursor))
                throw new InvalidOperationException("Messages Feed said more pages are available but did not provide a progressing cursor.");
            cursor = pageInfo.Cursor;
        }
        throw new InvalidOperationException("Messages Feed pagination exceeded the 1,000-page safety limit; results may be incomplete.");
    }

    private async Task<List<NotificationItem>> FetchOffsetPagesAsync(string endpoint, string fallbackKind)
    {
        const int maximumOffset = 50000;
        var items = new List<NotificationItem>();
        var offset = 0;
        while (true)
        {
            var separator = endpoint.Contains('?') ? '&' : '?';
            var pageUrl = $"{endpoint.TrimEnd('&')}";
            if (pageUrl.Contains("offset=", StringComparison.OrdinalIgnoreCase))
                pageUrl = Regex.Replace(pageUrl, "([?&]offset=)\\d+", match => $"{match.Groups[1].Value}{offset}", RegexOptions.IgnoreCase);
            else pageUrl += $"{separator}offset={offset}";
            var (pageItems, pageInfo) = await FetchNotificationPageAsync(pageUrl, fallbackKind);
            items.AddRange(pageItems);
            if (!pageInfo.HasMore) return items;

            var nextOffset = pageInfo.NextOffset ?? checked(offset + pageItems.Count);
            if (pageItems.Count == 0 || nextOffset <= offset || nextOffset > maximumOffset)
                throw new InvalidOperationException("The API reported more offset pages but did not provide a valid next offset.");
            offset = nextOffset;
        }
    }

    private async Task<(List<NotificationItem> Items, NotificationPageInfo PageInfo)> FetchNotificationPageAsync(string endpoint, string? fallbackKind = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.AccessToken);
        request.Headers.TryAddWithoutValidation("dA-minor-version", "20240701");
        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (!_unauthorizedRefreshAttemptedThisCheck)
                {
                    _unauthorizedRefreshAttemptedThisCheck = true;
                    await RefreshAccessTokenAsync();
                    return await FetchNotificationPageAsync(endpoint, fallbackKind);
                }
                throw new ReauthorizationRequiredException("DeviantArt rejected the renewed access token. Click this Windows alert to open Settings and reconnect.");
            }
            if (body.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The saved authorization does not include the documented '{RequiredScope}' permission. Open Settings, choose Reconnect to DeviantArt, and approve access again. Response: {Truncate(body, 1200)}");
            throw new InvalidOperationException($"Notification API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) for {new Uri(endpoint).AbsolutePath}. Response: {Truncate(body, 1200)}");
        }
        var items = NotificationParser.Parse(body);
        if (fallbackKind is not null)
            foreach (var item in items.Where(item => item.Kind.Equals("Other", StringComparison.OrdinalIgnoreCase)))
                item.Kind = fallbackKind;
        return (items, NotificationParser.ParsePageInfo(body));
    }

    private void QueueWindowsNotifications(IEnumerable<NotificationItem> notifications, bool force = false)
    {
        foreach (var item in notifications)
        {
            if (!_queuedWindowsNotificationIds.Add(item.Key)) continue;
            _windowsNotificationQueue.Enqueue((item, force));
        }
        if (_showingWindowsNotifications || _windowsNotificationQueue.Count == 0) return;
        _showingWindowsNotifications = true;
        _ = ProcessWindowsNotificationQueueAsync();
    }

    private async Task ProcessWindowsNotificationQueueAsync()
    {
        try
        {
            while (_windowsNotificationQueue.Count > 0 && !_allowClose)
            {
                var queued = _windowsNotificationQueue.Dequeue();
                var item = queued.Item;
                if ((!_settings.MonitorNotifications || !NotificationTypeFilter.IsEnabled(item.Kind, _settings.DisabledNotificationTypes)) && !queued.Force)
                {
                    _queuedWindowsNotificationIds.Remove(item.Key);
                    continue;
                }
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler closedHandler = (_, _) => closed.TrySetResult(true);
                _tray.BalloonTipClosed += closedHandler;
                try
                {
                    _activeWindowsNotification = item;
                    _tray.ShowBalloonTip(
                        5000,
                        Truncate($"DeviantArt — {item.Kind}", 63),
                        Truncate(string.IsNullOrWhiteSpace(item.Author) ? item.Summary : $"{item.Author}: {item.Summary}", 220),
                        ToolTipIcon.Info);
                    // Serialize notifications so Windows doesn't replace earlier messages with later ones.
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (TimeoutException) { }
                catch (Exception ex) { SetStatus("Could not show a Windows notification: " + FriendlyError(ex)); }
                finally
                {
                    _tray.BalloonTipClosed -= closedHandler;
                    if (ReferenceEquals(_activeWindowsNotification, item)) _activeWindowsNotification = null;
                    _queuedWindowsNotificationIds.Remove(item.Key);
                }
            }
        }
        finally
        {
            _showingWindowsNotifications = false;
            if (_windowsNotificationQueue.Count > 0 && !_allowClose)
            {
                _showingWindowsNotifications = true;
                _ = ProcessWindowsNotificationQueueAsync();
            }
        }
    }

    private void OpenActiveNotificationLink()
    {
        var item = _activeWindowsNotification;
        if (item is not null && IsAllowedNotificationUrl(item.Url) && Uri.TryCreate(item.Url, UriKind.Absolute, out var uri))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
                return;
            }
            catch (Exception ex) { SetStatus("Could not open the DeviantArt link: " + FriendlyError(ex)); }
        }
        RestoreWindow();
    }

    internal static bool IsAllowedNotificationUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("deviantart.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".deviantart.com", StringComparison.OrdinalIgnoreCase));

    private async Task EnsureFreshTokenAsync()
    {
        if (_settings.AccessTokenExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2)) return;
        await RefreshAccessTokenAsync();
    }

    private async Task RefreshAccessTokenAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.RefreshToken))
            throw new ReauthorizationRequiredException("DeviantArt access expired and no refresh token is available.");
        var values = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _settings.ClientId,
            ["refresh_token"] = _settings.RefreshToken
        };
        using var response = await _http.PostAsync("https://www.deviantart.com/oauth2/token", new FormUrlEncodedContent(values));
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (IsRejectedRefreshCredential(response.StatusCode, json))
                throw new ReauthorizationRequiredException("DeviantArt could not renew the saved authorization; reconnect is required.");
            throw new InvalidOperationException($"Token refresh returned HTTP {(int)response.StatusCode}: {Truncate(json, 1000)}");
        }
        var token = JsonSerializer.Deserialize<TokenResponse>(json) ?? throw new InvalidOperationException("Empty token refresh response.");
        if (string.IsNullOrWhiteSpace(token.AccessToken))
            throw new ReauthorizationRequiredException("DeviantArt returned no usable access token; reconnect is required.");
        _settings.AccessToken = token.AccessToken;
        if (!string.IsNullOrWhiteSpace(token.RefreshToken)) _settings.RefreshToken = token.RefreshToken;
        _settings.AccessTokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(token.ExpiresIn, 60));
        _store.Save(_settings);
    }

    internal static bool IsRejectedRefreshCredential(HttpStatusCode statusCode, string body) =>
        statusCode == HttpStatusCode.Unauthorized
        || body.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
        || body.Contains("invalid_token", StringComparison.OrdinalIgnoreCase)
        || body.Contains("token expired", StringComparison.OrdinalIgnoreCase)
        || body.Contains("token revoked", StringComparison.OrdinalIgnoreCase);

    private void NotifyReconnectRequired(string detail)
    {
        _reconnectRequired = true;
        SetStatus("DeviantArt needs you to reconnect. Checks will continue; click a Windows alert to open Settings.");
        _activeWindowsNotification = null;
        _tray.ShowBalloonTip(10000, "Reconnect to DeviantArt", "Click to open Settings and reconnect. " + Truncate(detail, 140), ToolTipIcon.Warning);
    }

    private void SetMonitoring(bool enabled, bool checkImmediately = true)
    {
        _settings.MonitorNotifications = enabled;
        if (enabled && !string.IsNullOrWhiteSpace(_settings.AccessToken))
        {
            _timer.Interval = (int)_interval.Value * 60 * 1000;
            _timer.Start();
            SetStatus($"Monitoring every {(int)_interval.Value} minutes.");
            if (checkImmediately) _ = CheckNowAsync();
        }
        else
        {
            _timer.Stop();
            if (!string.IsNullOrWhiteSpace(_settings.AccessToken))
                SetStatus("Automatic monitoring is off. Use Refresh whenever you want.");
        }
        SaveSettingsFromControls();
    }

    private bool _updatingLaunchAtStartup;

    private void LaunchAtStartupChanged(object? sender, EventArgs e)
    {
        if (_updatingLaunchAtStartup) return;
        var enabled = _launchAtStartup.Checked;
        try
        {
            ApplyStartupShortcut(enabled);
            _settings.LaunchAtStartup = enabled;
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            _updatingLaunchAtStartup = true;
            _launchAtStartup.Checked = !enabled;
            _updatingLaunchAtStartup = false;
            MessageBox.Show(this, "Could not update the Windows Startup shortcut: " + FriendlyError(ex), "Startup option", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void ApplyStartupShortcut(bool enabled)
    {
        var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var shortcutPath = Path.Combine(startupFolder, "DeviantArtNotifier.lnk");
        if (!enabled)
        {
            if (File.Exists(shortcutPath)) File.Delete(shortcutPath);
            return;
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host shortcut support is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("Could not create the Windows Script Host object.");
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = Application.ExecutablePath;
        shortcut.WorkingDirectory = AppContext.BaseDirectory;
        shortcut.Description = "Start DeviantArt Notifier when you sign in to Windows";
        shortcut.IconLocation = Application.ExecutablePath + ",0";
        shortcut.Save();
        if (Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
        if (Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
    }

    private void AddRow(NotificationItem item)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => AddRow(item)); return; }
        var existing = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is NotificationItem old && old.Key == item.Key);
        if (existing is not null)
        {
            existing.Cells[0].Value = item.PostedLocal?.ToString("g") ?? "";
            existing.Cells[1].Value = item.Kind;
            existing.Cells[2].Value = item.Author;
            existing.Cells[3].Value = item.Summary;
            existing.Cells[3].ToolTipText = item.Summary;
            existing.Tag = item;
            return;
        }
        var index = _grid.Rows.Add(item.PostedLocal?.ToString("g") ?? "", item.Kind, item.Author, item.Summary);
        _grid.Rows[index].Cells[3].ToolTipText = item.Summary;
        _grid.Rows[index].Tag = item;
        while (_grid.Rows.Count > 100) _grid.Rows.RemoveAt(_grid.Rows.Count - 1);
    }

    private void SetStatus(string text)
    {
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text)); return; }
        _status.Text = text;
    }

    private void SetBusy(bool busy)
    {
        _connect.Enabled = !busy;
        _check.Enabled = !busy;
        _settingsButton.Enabled = !busy;
        _reconnect.Enabled = !busy;
        _disconnect.Enabled = !busy;
        UseWaitCursor = busy;
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private static string FriendlyError(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket && socket.SocketErrorCode == SocketError.AccessDenied)
                return "Windows/security software blocked this app's connection to DeviantArt (socket access denied). The API did not return this error; it is not an OAuth-scope issue. Allow this executable outbound HTTPS (TCP 443), then retry. No reconnect needed.";
        }
        return ex.Message;
    }

    internal static string Truncate(string value, int max) => value.Length <= max ? value : value[..Math.Max(0, max - 1)] + "…";
}

internal sealed class ReauthorizationRequiredException : InvalidOperationException
{
    public ReauthorizationRequiredException(string message) : base(message) { }
}

internal sealed class AppSettings
{
    public string ClientId { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset AccessTokenExpiresUtc { get; set; }
    public string RedirectUri { get; set; } = "";
    public string Scopes { get; set; } = "";
    public int PollMinutes { get; set; } = 15;
    public bool MonitorNotifications { get; set; } = true;
    public bool LaunchAtStartup { get; set; } = true;
    public bool HasBaseline { get; set; }
    public List<string> SeenIds { get; set; } = [];
    public List<string> NotifiedIds { get; set; } = [];
    public List<string> DiscoveredNotificationTypes { get; set; } = [];
    public List<string> DisabledNotificationTypes { get; set; } = [];
    public List<NotificationItem> CachedNotifications { get; set; } = [];
}

internal sealed class SettingsStore
{
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviantArtNotifier", "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppSettings();
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(_path)) ?? new StoredSettings();
            return new AppSettings
            {
                ClientId = stored.ClientId ?? "",
                AccessToken = Unprotect(stored.AccessTokenProtected ?? ""),
                RefreshToken = Unprotect(stored.RefreshTokenProtected ?? ""),
                AccessTokenExpiresUtc = stored.AccessTokenExpiresUtc,
                RedirectUri = stored.RedirectUri ?? "",
                Scopes = stored.Scopes ?? "",
                PollMinutes = stored.PollMinutes is 0 or 10 ? 15 : stored.PollMinutes,
                MonitorNotifications = stored.MonitorNotifications ?? true,
                LaunchAtStartup = stored.LaunchAtStartup ?? true,
                HasBaseline = stored.HasBaseline || (stored.SeenIds?.Count > 0),
                SeenIds = stored.SeenIds ?? [],
                NotifiedIds = stored.NotifiedIds ?? [],
                DiscoveredNotificationTypes = stored.DiscoveredNotificationTypes ?? [],
                DisabledNotificationTypes = stored.DisabledNotificationTypes ?? [],
                CachedNotifications = stored.CachedNotifications ?? []
            };
        }
        catch { return new AppSettings(); }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var stored = new StoredSettings
        {
            ClientId = settings.ClientId,
            AccessTokenProtected = Protect(settings.AccessToken),
            RefreshTokenProtected = Protect(settings.RefreshToken),
            AccessTokenExpiresUtc = settings.AccessTokenExpiresUtc,
            RedirectUri = settings.RedirectUri,
            Scopes = settings.Scopes,
            PollMinutes = settings.PollMinutes,
            MonitorNotifications = settings.MonitorNotifications,
            LaunchAtStartup = settings.LaunchAtStartup,
            HasBaseline = settings.HasBaseline,
            SeenIds = settings.SeenIds.TakeLast(500).ToList(),
            NotifiedIds = settings.NotifiedIds.TakeLast(500).ToList(),
            DiscoveredNotificationTypes = settings.DiscoveredNotificationTypes,
            DisabledNotificationTypes = settings.DisabledNotificationTypes,
            CachedNotifications = settings.CachedNotifications.Take(60).ToList()
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Protect(string value) => string.IsNullOrEmpty(value) ? "" : Dpapi.Protect(value);
    private static string Unprotect(string value) => string.IsNullOrEmpty(value) ? "" : Dpapi.Unprotect(value);

    private sealed class StoredSettings
    {
        public string? ClientId { get; set; }
        public string? AccessTokenProtected { get; set; }
        public string? RefreshTokenProtected { get; set; }
        public DateTimeOffset AccessTokenExpiresUtc { get; set; }
        public string? RedirectUri { get; set; }
        public string? Scopes { get; set; }
        public int PollMinutes { get; set; }
        public bool? MonitorNotifications { get; set; }
        public bool? LaunchAtStartup { get; set; }
        public bool HasBaseline { get; set; }
        public List<string>? SeenIds { get; set; }
        public List<string>? NotifiedIds { get; set; }
        public List<string>? DiscoveredNotificationTypes { get; set; }
        public List<string>? DisabledNotificationTypes { get; set; }
        public List<NotificationItem>? CachedNotifications { get; set; }
    }
}

internal static class Dpapi
{
    private const int CryptProtectUiForbidden = 0x1;
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string value) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), true));
    public static string Unprotect(string value) => Encoding.UTF8.GetString(Transform(Convert.FromBase64String(value), false));

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputPtr = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputPtr, input.Length);
        var inputBlob = new DataBlob { Size = input.Length, Data = inputPtr };
        DataBlob output;
        bool ok;
        try
        {
            ok = protect
                ? CryptProtectData(ref inputBlob, "DeviantArt Notifier", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
        }
        finally { Marshal.FreeHGlobal(inputPtr); }
        if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally { LocalFree(output.Data); }
    }
}

internal static class OAuthFlow
{
    public static async Task<TokenResponse> AuthorizeAsync(HttpClient http, AppSettings settings, CancellationToken cancellationToken)
    {
        var redirect = new Uri(settings.RedirectUri);
        var prefix = redirect.GetLeftPart(UriPartial.Authority) + "/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        var codeVerifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["response_type"] = "code";
        query["client_id"] = settings.ClientId;
        query["redirect_uri"] = settings.RedirectUri;
        query["scope"] = settings.Scopes;
        query["state"] = state;
        query["code_challenge"] = codeChallenge;
        query["code_challenge_method"] = "S256";
        query["duration"] = "permanent";
        var authUri = new Uri("https://www.deviantart.com/oauth2/authorize?" + query);
        Process.Start(new ProcessStartInfo(authUri.ToString()) { UseShellExecute = true });

        HttpListenerContext context;
        try { context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(5), cancellationToken); }
        catch (TimeoutException) { throw new TimeoutException("No authorization callback arrived within five minutes. Verify the redirect URI in your DeviantArt app and try again."); }
        var request = context.Request;
        if (!string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(request.Url?.AbsolutePath, redirect.AbsolutePath, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
            throw new InvalidOperationException("The OAuth callback path did not match the registered redirect URI.");
        }
        var returnedState = request.QueryString["state"];
        var code = request.QueryString["code"];
        var oauthError = request.QueryString["error"];
        var html = "<!doctype html><html><meta charset=utf-8><title>DeviantArt Notifier</title><body style='font:16px sans-serif;padding:2em'><h2>Authorization response received</h2><p>You may close this tab and return to DeviantArt Notifier.</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
        context.Response.Close();

        if (!string.IsNullOrWhiteSpace(oauthError)) throw new InvalidOperationException("DeviantArt denied authorization: " + oauthError);
        if (!string.Equals(returnedState, state, StringComparison.Ordinal)) throw new InvalidOperationException("OAuth state validation failed.");
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("No authorization code was returned. Check the redirect URI configured for this app.");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = settings.RedirectUri,
            ["code"] = code,
            ["code_verifier"] = codeVerifier
        };
        using var response = await http.PostAsync("https://www.deviantart.com/oauth2/token", new FormUrlEncodedContent(form), cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"OAuth token exchange returned HTTP {(int)response.StatusCode}: {MainForm.Truncate(json, 1200)}");
        return JsonSerializer.Deserialize<TokenResponse>(json) ?? throw new InvalidOperationException("DeviantArt returned an empty token response.");
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed class TokenResponse
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; } = 3600;
    [JsonPropertyName("scope")] public string Scope { get; set; } = "";
    [JsonPropertyName("token_type")] public string TokenType { get; set; } = "Bearer";
}

internal static class NotificationTypeFilter
{
    public static string PreferenceKey(string apiType)
    {
        var type = apiType.Trim();
        var normalized = type.ToLowerInvariant();
        if (normalized.Contains("mention", StringComparison.Ordinal)) return "mention";
        if (normalized.Contains("comment", StringComparison.Ordinal)) return "feedback.comment";
        if (normalized.Contains("reply", StringComparison.Ordinal)) return "feedback.reply";
        if (normalized.Contains("activity", StringComparison.Ordinal)) return "feedback.activity";
        return type;
    }

    public static string DisplayName(string preferenceKey) => preferenceKey.ToLowerInvariant() switch
    {
        "feedback.comment" => "Comments (feedback.comment)",
        "feedback.reply" => "Replies (feedback.reply)",
        "feedback.activity" => "Activity (feedback.activity)",
        "mention" => "Mentions (API mentions)",
        _ => preferenceKey
    };

    public static bool IsEnabled(string type, IEnumerable<string> disabledTypes) =>
        !disabledTypes.Contains(PreferenceKey(type), StringComparer.OrdinalIgnoreCase);
}

internal sealed class NotificationItem
{
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "Other";
    public string Author { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Url { get; set; } = "";
    [JsonIgnore] public string RawJson { get; set; } = "";
    public bool IsNew { get; set; }
    [JsonIgnore] public bool IsUnseen => IsNew;
    public DateTimeOffset? PostedLocal { get; set; }
    public string JsonLabel => $"{PostedLocal?.ToString("g") ?? "Unknown time"} | {Kind} | {Author}";
    public bool IsReplyOrMention => Kind.Contains("reply", StringComparison.OrdinalIgnoreCase) || Kind.Contains("mention", StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct NotificationPageInfo(bool HasMore, string? Cursor, int? NextOffset);

internal static class NotificationParser
{
    private static readonly string[] ArrayNames = ["results", "items", "notifications", "stacks", "data"];

    public static NotificationPageInfo ParsePageInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("has_more", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException("Paginated message response is missing the documented has_more boolean.");
        string? cursor = root.TryGetProperty("cursor", out var cursorValue) && cursorValue.ValueKind == JsonValueKind.String
            ? cursorValue.GetString()
            : null;
        int? nextOffset = root.TryGetProperty("next_offset", out var offsetValue) && offsetValue.ValueKind == JsonValueKind.Number && offsetValue.TryGetInt32(out var parsedOffset)
            ? parsedOffset
            : null;
        return new NotificationPageInfo(more.GetBoolean(), cursor, nextOffset);
    }

    public static NotificationItem UpgradeCached(NotificationItem item)
    {
        var raw = item.RawJson;
        if (string.IsNullOrWhiteSpace(raw) && item.Summary.TrimStart().StartsWith('{')) raw = item.Summary;
        if (string.IsNullOrWhiteSpace(raw)) return item;
        try
        {
            var upgraded = Parse("{\"results\":[" + raw + "]}").FirstOrDefault();
            if (upgraded is not null) return upgraded;
        }
        catch (JsonException) { }
        item.RawJson = raw;
        return item;
    }

    public static List<NotificationItem> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var array = FindArray(doc.RootElement);
        if (array is null) return [];
        var list = new List<NotificationItem>();
        foreach (var e in array.Value.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var kind = First(e, "type", "stack_type", "notification_type", "category", "name", "kind");
            var summary = First(e, "html", "title", "text", "body", "message", "description", "label", "content");
            var author = At(e, "originator", "username");
            if (string.IsNullOrWhiteSpace(author)) author = First(e, "username", "author", "user", "deviant", "sender", "from");
            var deviationTitle = FirstAt(e, ["subject", "deviation", "title"], ["deviation", "title"]);
            var commentText = FirstAt(e,
                ["comment", "body"], ["subject", "comment", "body"],
                ["comment", "text_content", "body", "markup"], ["subject", "comment", "text_content", "body", "markup"]);
            var statusText = FirstAt(e, ["status", "body"], ["subject", "status", "body"]);
            if (string.IsNullOrWhiteSpace(summary)) summary = !string.IsNullOrWhiteSpace(commentText) ? commentText : statusText;
            var url = FirstAt(e, ["subject", "deviation", "url"], ["deviation", "url"], ["subject", "status", "url"], ["status", "url"], ["subject", "profile", "url"]);
            if (string.IsNullOrWhiteSpace(url)) url = First(e, "url", "target_url", "deviation_url", "permalink", "link");
            if (string.IsNullOrWhiteSpace(url)) url = "https://www.deviantart.com/notifications";
            var id = First(e, "messageid", "notificationid", "notification_id", "stackid", "stack_id", "id", "uuid");
            var isNew = e.TryGetProperty("is_new", out var isNewValue) && isNewValue.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(kind)) kind = "Other";
            if (string.IsNullOrWhiteSpace(summary)) summary = BuildFallbackSummary(kind, author, deviationTitle);
            summary = CleanHtml(summary);
            if (!string.IsNullOrWhiteSpace(deviationTitle) && !summary.Contains(deviationTitle, StringComparison.OrdinalIgnoreCase))
                summary = $"{summary} — {deviationTitle}";
            if (summary.Length > 500) summary = summary[..497] + "…";
            var timestamp = First(e, "ts", "timestamp", "time", "posted", "created", "date", "updated");
            DateTimeOffset? parsedDate = null;
            if (long.TryParse(timestamp, out var epoch))
            {
                try { parsedDate = DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime(); } catch { }
            }
            else if (DateTimeOffset.TryParse(timestamp, out var dto)) parsedDate = dto.ToLocalTime();
            if (string.IsNullOrWhiteSpace(id)) id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(e.GetRawText())));
            list.Add(new NotificationItem { Key = id, Kind = kind, Author = author, Summary = summary, Url = url, RawJson = e.GetRawText(), IsNew = isNew, PostedLocal = parsedDate });
        }
        return list;
    }

    private static string FirstAt(JsonElement root, params string[][] paths)
    {
        foreach (var path in paths)
        {
            var value = At(root, path);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return "";
    }

    private static string BuildFallbackSummary(string kind, string author, string deviationTitle)
    {
        var action = kind.ToLowerInvariant() switch
        {
            "feedback.reply" => "replied to your comment",
            "feedback.comment" => "commented on your deviation",
            "feedback.activity" => "interacted with your activity",
            var value when value.Contains("mention", StringComparison.Ordinal) => "mentioned you",
            var value when value.Contains("reply", StringComparison.Ordinal) => "replied to your comment",
            var value when value.Contains("comment", StringComparison.Ordinal) => "commented on your deviation",
            _ => "sent you a DeviantArt notification"
        };
        var text = string.IsNullOrWhiteSpace(author) ? action : $"{author} {action}";
        return string.IsNullOrWhiteSpace(deviationTitle) ? text : $"{text} — {deviationTitle}";
    }

    private static string CleanHtml(string text)
    {
        var plain = System.Net.WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", " "));
        return Regex.Replace(plain, "\\s+", " ").Trim();
    }

    private static JsonElement? FindArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var wanted in ArrayNames)
            foreach (var prop in root.EnumerateObject())
                if (string.Equals(prop.Name, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array) return prop.Value;
                    var nested = FindArray(prop.Value);
                    if (nested.HasValue) return nested;
                }
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                var nested = FindArray(prop.Value);
                if (nested.HasValue) return nested;
            }
        }
        return null;
    }

    private static string At(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object) return "";
            var match = current.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (match.Equals(default(JsonProperty))) return "";
            current = match.Value;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() ?? "" : current.ValueKind == JsonValueKind.Number ? current.ToString() : "";
    }

    private static string First(JsonElement e, params string[] names)
    {
        foreach (var name in names)
            foreach (var property in e.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    var value = property.Value;
                    if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
                    if (value.ValueKind == JsonValueKind.Number) return value.ToString();
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        var nested = First(value, "username", "name", "label", "title", "url", "text");
                        if (!string.IsNullOrWhiteSpace(nested)) return nested;
                    }
                }
        return "";
    }
}
