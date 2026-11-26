using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PopCoop.Launcher.Steam;

namespace PopCoop.Launcher;

public partial class MainWindow : Window
{
    private static readonly Color Green = Color.FromRgb(0x5B, 0xD6, 0x8A);
    private static readonly Color Gold = Color.FromRgb(0xE8, 0xB4, 0x5C);
    private static readonly Color Teal = Color.FromRgb(0x5A, 0xD1, 0xC8);
    private static readonly Color Red = Color.FromRgb(0xE0, 0x6C, 0x75);
    private static readonly Color Idle = Color.FromRgb(0x5A, 0x6A, 0x7A);

    private readonly Settings _settings;
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _steamPump;
    private BridgeClient? _bridge;
    private SteamLobbyTransport? _steam;
    private RelayCore? _relay;
    private bool _polling;

    public MainWindow()
    {
        InitializeComponent();

        _settings = Settings.Load();
        GamePathBox.Text = _settings.GameDir ?? "";
        PortBox.Text = _settings.Port.ToString();
        AddressBox.Text = _settings.LastHost ?? "";
        HostMode.IsChecked = _settings.Mode != "join";
        JoinMode.IsChecked = _settings.Mode == "join";
        SteamMode.IsChecked = _settings.SteamMode;

        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _poll.Tick += async (_, _) => await PollAsync();

        // Steam callbacks (lobby, invite, session request) are dispatched here, on the UI thread,
        // even before a session starts, so an accepted invite can open the launcher and join.
        _steamPump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _steamPump.Tick += (_, _) => SteamLobbyTransport.PumpSteam();
        SteamLobbyTransport.InviteReceived += OnSteamInvite;
        SteamLobbyTransport.LogSink = AppendLog;

        Loaded += Window_Loaded;
        Closing += Window_Closing;
        FooterText.Text = "PopCoop 0.1.0  ·  bridge v1";
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateMode();
        _steamPump.Start();
        if (SteamMode.IsChecked == true)
        {
            var steamInit = SteamLobbyTransport.InitSteam();
            SteamStatusText.Text = steamInit.Detail;
            AppendLog(steamInit.Detail);
        }
        if (string.IsNullOrWhiteSpace(GamePathBox.Text))
        {
            var found = GameLocator.Detect(_settings.GameDir);
            if (found != null)
            {
                GamePathBox.Text = found;
                AppendLog("Detected game: " + found);
            }
        }
        GameStatusText.Text = DescribeGame(GamePathBox.Text.Trim());
        if (SetupService.IsModInstalled(GamePathBox.Text.Trim())) HideSetup(); else ShowSetup();
        if (!string.IsNullOrWhiteSpace(_settings.ArtworkPath))
            ApplyArtwork(_settings.ArtworkPath!);
        await RefreshNetworkAsync();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _poll.Stop();
        _steamPump.Stop();
        SteamLobbyTransport.InviteReceived -= OnSteamInvite;
        SteamLobbyTransport.LogSink = null;
        _relay?.Dispose();
        _steam?.Dispose();
        SteamLobbyTransport.ShutdownSteam();
        _bridge?.Dispose();
        SaveSettings();
    }

    // ----- session mode -------------------------------------------------

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateMode();
    }

    private void UpdateMode()
    {
        if (AddressPanel is null || ConnectButton is null) return;
        var host = HostMode.IsChecked == true;
        var steam = SteamMode.IsChecked == true;

        AddressPanel.Visibility = !steam && !host ? Visibility.Visible : Visibility.Collapsed;
        PortPanel.Visibility = steam ? Visibility.Collapsed : Visibility.Visible;
        SteamPanel.Visibility = steam ? Visibility.Visible : Visibility.Collapsed;
        InviteButton.Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        LobbyIdBox.IsReadOnly = host;
        ConnectButton.Content = "Play";

        AddressInfoGrid.Visibility = steam ? Visibility.Collapsed : Visibility.Visible;
        AddressButtonsPanel.Visibility = steam ? Visibility.Collapsed : Visibility.Visible;
        ShareLabel.Text = steam ? "S T E A M" : "S H A R E   T H I S";

        if (steam)
        {
            ModeHint.Text = host
                ? "Steam creates a friends-only Spacewar lobby. Press Play, then invite your friend or send the lobby id."
                : "Accept the Steam invite, or paste the host's lobby id (leave it blank to find their lobby), then press Play.";
            ShareHintText.Text = host ? "Lobby id appears after Play" : "Invite or lobby id";
            SteamStatusText.Text = SteamLobbyTransport.SteamReady
                ? "Steam ready."
                : "Steam must be running and signed in.";
        }
        else
        {
            ModeHint.Text = host
                ? "You host. Press Play; the game starts and hosts. Share the address on the right."
                : "Join a friend. Enter their Tailscale, ZeroTier or public address, then press Play.";
            ShareHintText.Text = host
                ? $"Friend joins {BestAddress()}:{Port()}"
                : $"You join {AddressBox.Text.Trim()}:{Port()}";
        }
    }

    private void SteamMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateMode();
    }

    // ----- game ---------------------------------------------------------

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select TheLostCrown.exe",
            Filter = "The Lost Crown (TheLostCrown.exe)|TheLostCrown.exe|Executables (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            GamePathBox.Text = Path.GetDirectoryName(dialog.FileName) ?? "";
            GameStatusText.Text = DescribeGame(GamePathBox.Text.Trim());
            if (SetupService.IsModInstalled(GamePathBox.Text.Trim())) HideSetup(); else ShowSetup();
            SaveSettings();
        }
    }

    private async Task<bool> LaunchGameAsync()
    {
        var dir = GamePathBox.Text.Trim();
        var exe = Path.Combine(dir, "TheLostCrown.exe");
        if (!File.Exists(exe))
        {
            GameStatusText.Text = "TheLostCrown.exe not found.";
            AppendLog("Launch failed: " + exe + " does not exist.");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = true });
            AppendLog("Launched " + exe);
            GameStatusText.Text = "Starting the game…";
            SetPill("Starting", Gold);

            for (var i = 0; i < 120 && _bridge is null; i++)
            {
                await Task.Delay(500);
                var endpoint = GameLocator.ReadBridgeEndpoint(dir);
                if (endpoint is null) continue;
                try
                {
                    _bridge = await BridgeClient.ConnectAsync(endpoint);
                    OnBridgeConnected(endpoint);
                    return true;
                }
                catch (Exception)
                {
                    // The bridge file can appear a moment before the listener accepts.
                }
            }

            if (_bridge is null)
            {
                GameStatusText.Text = "The game did not expose its bridge. Check BepInEx\\LogOutput.log.";
                AppendLog("Bridge did not appear within 60 s.");
            }
            return _bridge is not null;
        }
        catch (Exception ex)
        {
            GameStatusText.Text = "Launch failed: " + ex.Message;
            AppendLog("Launch failed: " + ex.Message);
            return false;
        }
    }

    private async Task AttachAsync()
    {
        var dir = GamePathBox.Text.Trim();
        var endpoint = GameLocator.ReadBridgeEndpoint(dir);
        if (endpoint is null)
        {
            GameStatusText.Text = "No bridge file. Launch the game with PopCoop first.";
            AppendLog("Attach failed: no bridge.json in " + dir);
            return;
        }

        try
        {
            _bridge?.Dispose();
            _bridge = await BridgeClient.ConnectAsync(endpoint);
            OnBridgeConnected(endpoint);
        }
        catch (Exception ex)
        {
            GameStatusText.Text = "Attach failed: " + ex.Message;
            AppendLog("Attach failed: " + ex.Message);
        }
    }

    private void OnBridgeConnected(string endpoint)
    {
        GameStatusText.Text = DescribeGame(GamePathBox.Text.Trim());
        BridgeText.Text = endpoint;
        BridgeText.Foreground = (Brush)FindResource("TextBrush");
        SetPill("Bridge ready", Teal);
        AppendLog("Bridge connected: " + endpoint);
        _poll.Start();
    }

    private string DescribeGame(string dir)
    {
        if (!GameLocator.IsGame(dir)) return "No game selected.";
        return SetupService.IsModInstalled(dir)
            ? "PopCoop is installed. Ready to host or join."
            : "Game found, but PopCoop is not installed here. Click Reinstall mod.";
    }

    // ----- connect ------------------------------------------------------

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (SteamMode.IsChecked == true) await StartSteamSessionAsync();
        else await StartSessionAsync();
    }

    /// <summary>
    /// Spacewar path: create/join a Steam lobby, start the UDP relay, then launch the game and
    /// point it at the relay (127.0.0.1:27016 on the client; the host keeps 27015).
    /// </summary>
    private async Task StartSteamSessionAsync()
    {
        var host = HostMode.IsChecked == true;
        var init = SteamLobbyTransport.InitSteam();
        AppendLog(init.Detail);
        if (!init.Ok)
        {
            SteamStatusText.Text = init.Detail;
            SetPill("Steam not running", Red);
            return;
        }

        _relay?.Dispose();
        _relay = null;
        _steam?.Dispose();
        _steam = new SteamLobbyTransport(host);

        ConnectButton.IsEnabled = false;
        try
        {
            if (host)
            {
                _steam.CreateLobby();
                SteamStatusText.Text = "Creating lobby…";
                if (!await _steam.WaitForLobbyAsync(10000))
                {
                    SteamStatusText.Text = _steam.Status;
                    SetPill("Steam lobby failed", Red);
                    AppendLog("Steam lobby failed: " + _steam.Status);
                    return;
                }

                LobbyIdBox.Text = _steam.LobbyId.m_SteamID.ToString();
                SteamStatusText.Text = "Lobby ready. Invite your friend or send the id.";
                _relay = RelayCore.Host(_steam, 27015);
            }
            else
            {
                var idText = LobbyIdBox.Text.Trim().Trim('"', '\'');
                var hasId = ulong.TryParse(idText, out var lobbyId);
                if (hasId)
                {
                    _steam.JoinLobby(lobbyId);
                    SteamStatusText.Text = "Joining lobby " + lobbyId + "…";
                }
                else
                {
                    _steam.FindLobby();
                    SteamStatusText.Text = "Finding a friend's lobby…";
                }

                if (!await _steam.WaitForLobbyAsync(15000))
                {
                    // A pasted id can be stale (a previous lobby) or from another session. Fall
                    // back to searching for the host's current PopCoop lobby before giving up.
                    if (hasId)
                    {
                        AppendLog("Steam: lobby " + lobbyId + " did not open; searching instead.");
                        _steam.Dispose();
                        _steam = new SteamLobbyTransport(host: false);
                        _steam.FindLobby();
                        SteamStatusText.Text = "Lobby id failed; searching for the host's lobby…";
                    }

                    if (!await _steam.WaitForLobbyAsync(15000))
                    {
                        SteamStatusText.Text = _steam.Status;
                        SetPill("Steam lobby failed", Red);
                        AppendLog("Steam join failed: " + _steam.Status);
                        return;
                    }
                }

                if (!await _steam.WaitForPeerAsync(15000))
                {
                    SteamStatusText.Text = _steam.Status + " (no host yet)";
                }

                _relay = RelayCore.Client(_steam, 27016);
            }

            if (Process.GetProcessesByName("TheLostCrown").Length == 0)
            {
                if (!await LaunchGameAsync()) return;
            }
            else if (_bridge is null)
            {
                await AttachAsync();
            }

            if (!await EnsureBridgeAsync()) return;

            var command = host ? "net host 27015" : "net join 127.0.0.1 27016";
            AppendLog("> " + command);
            var reply = await _bridge!.ExecAsync(command);
            AppendLog((reply.Ok ? "< " : "! ") + (reply.Error ?? reply.Output));
            ConnectStatusText.Text = reply.Error ?? reply.Output;

            if (reply.Ok)
            {
                await EnablePlayerTwoAsync();
                _settings.SteamMode = true;
                _settings.Mode = host ? "host" : "join";
                _settings.Port = host ? 27015 : 27016;
                _settings.GameDir = GamePathBox.Text.Trim();
                _settings.Save();
                SetPill(host ? "Hosting (Steam)" : "Connected (Steam)", host ? Gold : Green);
                _poll.Start();
                await PollAsync();
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    private void Invite_Click(object sender, RoutedEventArgs e)
    {
        if (_steam is null || _steam.LobbyId.m_SteamID == 0)
        {
            SteamStatusText.Text = "Press Play first to create the lobby.";
            return;
        }

        _steam.Invite();
        SteamStatusText.Text = "Steam invite dialog requested. If it did not appear, use Copy.";
    }

    /// <summary>
    /// A Steam invite was accepted while the launcher was open. Switch to Join + Steam, fill the
    /// lobby id and start the same join flow as pressing Play.
    /// </summary>
    private void OnSteamInvite(ulong lobbyId)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (_relay is not null)
            {
                AppendLog("Steam invite ignored: a session is already running.");
                return;
            }

            if (!SteamLobbyTransport.SteamReady)
            {
                var init = SteamLobbyTransport.InitSteam();
                if (!init.Ok)
                {
                    AppendLog("Steam invite could not start: " + init.Detail);
                    return;
                }
            }

            SteamMode.IsChecked = true;
            JoinMode.IsChecked = true;
            LobbyIdBox.Text = lobbyId.ToString();
            UpdateMode();
            SteamStatusText.Text = "Steam invite accepted — joining…";
            AppendLog("Steam invite accepted: lobby " + lobbyId);

            try { await StartSteamSessionAsync(); }
            catch (Exception ex) { AppendLog("Steam invite join failed: " + ex.Message); }
        });
    }

    private void CopyLobby_Click(object sender, RoutedEventArgs e)
    {
        var id = LobbyIdBox.Text.Trim();
        if (id.Length == 0)
        {
            SteamStatusText.Text = "No lobby id yet — press Play first.";
            return;
        }
        try { Clipboard.SetText(id); SteamStatusText.Text = "Copied lobby id " + id; }
        catch (Exception ex) { SteamStatusText.Text = "Clipboard failed: " + ex.Message; }
    }

    private async Task StartSessionAsync()
    {
        var dir = GamePathBox.Text.Trim();
        if (!SetupService.IsModInstalled(dir))
        {
            ShowSetup();
            return;
        }

        if (Process.GetProcessesByName("TheLostCrown").Length == 0)
        {
            if (!await LaunchGameAsync()) return;
        }
        else if (_bridge is null)
        {
            await AttachAsync();
        }

        if (!await EnsureBridgeAsync()) return;

        var port = Port();
        var host = HostMode.IsChecked == true;
        var command = host
            ? $"net host {port}"
            : $"net join {AddressBox.Text.Trim()} {port}";

        ConnectButton.IsEnabled = false;
        try
        {
            AppendLog("> " + command);
            var reply = await _bridge!.ExecAsync(command);
            var text = reply.Error ?? reply.Output;
            AppendLog((reply.Ok ? "< " : "! ") + text);
            ConnectStatusText.Text = text;
            if (reply.Ok)
            {
                await EnablePlayerTwoAsync();
                _settings.Mode = host ? "host" : "join";
                _settings.LastHost = host ? _settings.LastHost : AddressBox.Text.Trim();
                _settings.Port = port;
                _settings.GameDir = GamePathBox.Text.Trim();
                _settings.Save();
                SetPill(host ? "Hosting" : "Connected", host ? Gold : Green);
                _poll.Start();
                await PollAsync();
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Spawns Player 2. `net host`/`net join` only connects the transport; the clone body is
    /// created by `auto on` (the same command the QA harness runs on both peers). Without it the
    /// session reports connected but each player sees only their own body.
    /// </summary>
    private async Task EnablePlayerTwoAsync()
    {
        if (_bridge is null) return;
        var reply = await _bridge.ExecAsync("auto on");
        var text = reply.Error ?? reply.Output;
        AppendLog("auto on -> " + text);
        ConnectStatusText.Text = (ConnectStatusText.Text + " | " + text).Trim(' ', '|');
    }

    private async Task<bool> EnsureBridgeAsync()
    {
        if (_bridge is not null) return true;
        await AttachAsync();
        return _bridge is not null;
    }

    // ----- status -------------------------------------------------------

    private async Task PollAsync()
    {
        if (_bridge is null || _polling) return;
        _polling = true;
        try
        {
            var status = await _bridge.ExecAsync("net status");
            if (status.Error is not null)
            {
                BridgeText.Text = "error";
                SetPill("Bridge error", Red);
                return;
            }

            StateText.Text = Compact(status.Output, 120);
            var scene = await _bridge.ExecAsync("scene");
            SceneText.Text = Compact(scene.Output, 80);
            var players = await _bridge.ExecAsync("findplayer");
            PlayersText.Text = Compact(players.Output, 80);
            BridgeText.Text = "connected";
            if (_steam is not null) SteamStatusText.Text = _steam.Status;
            RelayText.Text = _relay?.Status ?? "—";

            var text = status.Output ?? "";
            if (text.Contains("connected", StringComparison.OrdinalIgnoreCase))
                SetPill("Connected", Green);
            else if (text.Contains("hosting", StringComparison.OrdinalIgnoreCase))
                SetPill("Hosting", Gold);
            else
                SetPill("Ready", Teal);
        }
        catch (Exception ex)
        {
            AppendLog("Status poll failed: " + ex.Message);
            _bridge?.Dispose();
            _bridge = null;
            BridgeText.Text = "disconnected";
            SetPill("Bridge lost", Red);
            _poll.Stop();
        }
        finally
        {
            _polling = false;
        }
    }

    // ----- network info -------------------------------------------------

    private async Task RefreshNetworkAsync()
    {
        var local = NetworkInfo.LocalIPv4();
        LocalIpText.Text = local ?? "—";
        var tailscale = NetworkInfo.TailscaleIPv4();
        TailscaleIpText.Text = tailscale ?? "not detected";
        var zeroTier = NetworkInfo.ZeroTierIPv4();
        ZeroTierIpText.Text = zeroTier ?? "not detected";
        UpdateMode();
        await Task.CompletedTask;
    }

    private async void RefreshPublic_Click(object sender, RoutedEventArgs e)
    {
        PublicIpText.Text = "checking…";
        var ip = await NetworkInfo.PublicIpAsync();
        PublicIpText.Text = ip ?? "unavailable";
        AppendLog(ip is null ? "Public IP lookup failed." : "Public IP: " + ip);
    }

    private void Artwork_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a game screenshot for the hero",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) ApplyArtwork(dialog.FileName);
    }

    private void ClearArtwork_Click(object sender, RoutedEventArgs e)
    {
        HeroArtBrush.ImageSource = null;
        HeroArt.Visibility = Visibility.Collapsed;
        HeroShade.Visibility = Visibility.Collapsed;
        HeroPattern.Opacity = 0.9;
        _settings.ArtworkPath = null;
        _settings.Save();
        AppendLog("Hero artwork cleared.");
    }

    private void ApplyArtwork(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();

            HeroArtBrush.ImageSource = image;
            HeroArt.Visibility = Visibility.Visible;
            HeroShade.Visibility = Visibility.Visible;
            HeroPattern.Opacity = 0.25;

            _settings.ArtworkPath = path;
            _settings.Save();
            AppendLog("Hero artwork: " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            AppendLog("Artwork failed: " + ex.Message);
        }
    }

    private void CopyInfo_Click(object sender, RoutedEventArgs e)
    {
        var address = BestAddress();
        var text = $"{address}:{Port()}";
        try
        {
            Clipboard.SetText(text);
            AppendLog("Copied " + text);
            ShareHintText.Text = "Copied " + text;
        }
        catch (Exception ex)
        {
            AppendLog("Clipboard failed: " + ex.Message);
        }
    }

    private string BestAddress()
    {
        if (TailscaleIpText.Text is { Length: > 0 } ts && ts != "not detected") return ts;
        if (ZeroTierIpText.Text is { Length: > 0 } zt && zt != "not detected") return zt;
        if (LocalIpText.Text is { Length: > 0 } local && local != "—") return local;
        if (PublicIpText.Text is { Length: > 0 } pub && pub != "—" && pub != "checking…") return pub;
        return "127.0.0.1";
    }

    // ----- save ---------------------------------------------------------

    private async void SaveBackup_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        var reply = await _bridge!.ExecAsync("save backup");
        SaveStatusText.Text = reply.Error ?? reply.Output;
        AppendLog("save backup -> " + (reply.Error ?? reply.Output));
    }

    private async void SavePull_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        var address = AddressBox.Text.Trim();
        if (HostMode.IsChecked == true || string.IsNullOrWhiteSpace(address))
        {
            SaveStatusText.Text = "Switch to Join and enter the host address to pull their save.";
            return;
        }

        SaveStatusText.Text = "Pulling…";
        var reply = await _bridge!.ExecAsync($"save pull {address} {Port() + 1}");
        SaveStatusText.Text = reply.Error ?? reply.Output;
        AppendLog("save pull -> " + (reply.Error ?? reply.Output));
    }

    // ----- first-run setup ----------------------------------------------

    private void ShowSetup()
    {
        SetupPathBox.Text = GamePathBox.Text.Trim();
        SetupStatusText.Text = "";
        SetupPanel.Visibility = Visibility.Visible;
        MainScroll.Visibility = Visibility.Collapsed;
    }

    private void HideSetup()
    {
        SetupPanel.Visibility = Visibility.Collapsed;
        MainScroll.Visibility = Visibility.Visible;
    }

    private void Reinstall_Click(object sender, RoutedEventArgs e) => ShowSetup();

    private void SetupBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select TheLostCrown.exe",
            Filter = "The Lost Crown (TheLostCrown.exe)|TheLostCrown.exe|Executables (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            SetupPathBox.Text = Path.GetDirectoryName(dialog.FileName) ?? "";
    }

    private async void Setup_Click(object sender, RoutedEventArgs e)
    {
        var dir = SetupPathBox.Text.Trim();
        if (!GameLocator.IsGame(dir))
        {
            SetupStatusText.Text = "Pick the folder that contains TheLostCrown.exe.";
            return;
        }

        SetupButton.IsEnabled = false;
        SetupStatusText.Text = "Installing…";
        try
        {
            var progress = new Progress<string>(message => SetupStatusText.Text = message);
            var (ok, detail) = await SetupService.InstallAsync(dir, progress);
            SetupStatusText.Text = detail;
            AppendLog((ok ? "Setup: " : "Setup failed: ") + detail);

            if (ok)
            {
                GamePathBox.Text = dir;
                GameStatusText.Text = DescribeGame(dir);
                SaveSettings();
                await Task.Delay(400);
                HideSetup();
            }
        }
        finally
        {
            SetupButton.IsEnabled = true;
        }
    }

    // ----- chrome -------------------------------------------------------

    private void HelpToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = HelpPanel.Visibility != Visibility.Visible;
        HelpPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HelpToggle.Content = show ? "Hide steps" : "Show steps";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ----- helpers ------------------------------------------------------

    private int Port() => int.TryParse(PortBox.Text.Trim(), out var port) ? port : 27015;

    private void SetPill(string text, Color color)
    {
        StatusText.Text = text;
        StatusDot.Fill = new SolidColorBrush(color);
    }

    private static readonly object LogGate = new();
    private static string LauncherLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PopCoop", "launcher.log");

    private void AppendLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AppendLog(message));
            return;
        }
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LauncherLogPath)!);
            lock (LogGate) File.AppendAllText(LauncherLogPath, line + Environment.NewLine);
        }
        catch (Exception) { }
    }

    /// <summary>Copy/save everything needed to diagnose a failed session (both sides).</summary>
    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("PopCoop launcher diagnostics " + DateTime.Now.ToString("s"));
        sb.AppendLine("mode=" + (HostMode.IsChecked == true ? "host" : "join") +
                      " steam=" + (SteamMode.IsChecked == true));
        sb.AppendLine("game=" + GamePathBox.Text.Trim());
        sb.AppendLine("steamDetail=" + SteamLobbyTransport.SteamDetail);
        sb.AppendLine("lobby=" + LobbyIdBox.Text.Trim());
        sb.AppendLine("steamStatus=" + SteamStatusText.Text);
        sb.AppendLine("bridge=" + BridgeText.Text);
        sb.AppendLine("relay=" + RelayText.Text);
        sb.AppendLine("state=" + StateText.Text);
        sb.AppendLine("scene=" + SceneText.Text);
        sb.AppendLine("players=" + PlayersText.Text.Replace('\r', ' ').Replace('\n', ' '));

        if (_bridge is not null)
        {
            foreach (var command in new[] { "fingerprint", "net status", "scene", "flow", "findplayer", "net animstate" })
            {
                var reply = await _bridge.ExecAsync(command);
                sb.AppendLine(command + " => " + (reply.Error ?? reply.Output).Replace('\n', ' '));
            }
        }

        var pluginLog = Path.Combine(GamePathBox.Text.Trim(), "BepInEx", "config", "popcoop", "plugin.log");
        if (File.Exists(pluginLog))
        {
            sb.AppendLine("--- plugin.log tail ---");
            foreach (var line in File.ReadLines(pluginLog).TakeLast(50)) sb.AppendLine(line);
        }

        sb.AppendLine("--- activity ---");
        sb.Append(LogBox.Text);
        var text = sb.ToString();

        try { Clipboard.SetText(text); } catch (Exception) { }
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PopCoop", "last-diagnostics.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        catch (Exception) { }

        AppendLog("Diagnostics copied and saved to " + path);
    }

    private static string Compact(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        var text = value.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= max ? text : text.Substring(0, max) + "…";
    }

    private void SaveSettings()
    {
        _settings.GameDir = GamePathBox.Text.Trim();
        _settings.Port = Port();
        if (JoinMode.IsChecked == true) _settings.LastHost = AddressBox.Text.Trim();
        _settings.Mode = HostMode.IsChecked == true ? "host" : "join";
        _settings.SteamMode = SteamMode.IsChecked == true;
        _settings.Save();
    }
}
