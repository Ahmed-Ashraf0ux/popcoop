using System.IO;
using System.Windows;
using System.Windows.Threading;
using PopCoop.Launcher.Steam;

namespace PopCoop.Launcher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless relay check: no Steam account needed (loopback transport + fake games).
        if (e.Args.Contains("--relay-selftest"))
        {
            Shutdown(RelaySelfTest.RunAndWrite());
            return;
        }

        // One-account Steam messaging check: send to self and see whether Steam delivers it.
        if (e.Args.Contains("--steam-relay-test"))
        {
            Shutdown(SteamSelfTest.RunAndWrite());
            return;
        }

        // Lobby join-by-id check (one account, two transports).
        if (e.Args.Contains("--steam-join-test"))
        {
            Shutdown(SteamJoinTest.RunAndWrite());
            return;
        }

        // Headless Steam check: init Spacewar and create a lobby; needs Steam running.
        if (e.Args.Contains("--steam-test"))
        {
            var init = SteamLobbyTransport.InitSteam();
            var detail = init.Detail;
            var code = init.Ok ? 0 : 2;
            if (init.Ok)
            {
                var transport = new SteamLobbyTransport(host: true);
                try
                {
                    transport.CreateLobby();
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < deadline && transport.LobbyId.m_SteamID == 0)
                    {
                        transport.Pump();
                        Thread.Sleep(50);
                    }
                    if (transport.LobbyId.m_SteamID != 0)
                        detail = "Steam lobby created: " + transport.LobbyId.m_SteamID;
                    else
                    {
                        detail = "Steam lobby not created: " + transport.Status;
                        code = 3;
                    }
                }
                finally
                {
                    transport.Dispose();
                    SteamLobbyTransport.ShutdownSteam();
                }
            }
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "popcoop-steam-test.txt"), detail); }
            catch (Exception) { }
            Shutdown(code);
            return;
        }

        // Headless setup for QA/automation: PopCoop.Launcher.exe --setup <game folder>
        // Writes the result to %TEMP%\popcoop-setup-result.txt and exits with 0 on success.
        var index = Array.IndexOf(e.Args, "--setup");
        if (index >= 0 && index + 1 < e.Args.Length)
        {
            var (ok, detail) = SetupService.InstallAsync(e.Args[index + 1]).GetAwaiter().GetResult();
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "popcoop-setup-result.txt"),
                    (ok ? "OK " : "FAIL ") + detail);
            }
            catch (Exception) { }
            Shutdown(ok ? 0 : 1);
            return;
        }

        new MainWindow().Show();
    }

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception);
            MessageBox.Show("PopCoop Launcher error:\n\n" + e.Exception.Message,
                "PopCoop Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);
    }

    private static void Log(Exception? exception)
    {
        if (exception is null) return;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PopCoop");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "launcher-error.log"),
                DateTime.Now.ToString("s") + "  " + exception + Environment.NewLine);
        }
        catch (Exception)
        {
            // Never fail the error handler.
        }
    }
}
