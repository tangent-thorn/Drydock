using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Game.Gui.Dtr;
using Drydock.Core.Fleet;
using Drydock.Core.Plugins;
using Drydock.Windows;

namespace Drydock;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;

    private const string CommandName = "/drydock";
    private static readonly TimeSpan BackgroundRefresh = TimeSpan.FromMinutes(5);

    /// <summary>The plugin's own version, from the csproj; What's new compares the player's last seen one against it.</summary>
    internal static Version RunningVersion { get; } = typeof(Plugin).Assembly.GetName().Version ?? new Version(0, 0, 0);

    private IDtrBarEntry infoBar = null!;
    private readonly InfoBarState infoBarState = new();
    private readonly SetupAutoOpen setupAutoOpen = new();
    private bool disposed;
    private DateTime lastTick = DateTime.MinValue;
    private DateTime lastBackgroundRefresh = DateTime.UtcNow;

    internal Configuration Configuration { get; private set; } = null!;
    internal PluginStatusService Status { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("Drydock");
    private MainWindow mainWindow = null!;
    private SetupWindow setupWindow = null!;
    private ConfigWindow configWindow = null!;
    private bool setupOpenedByUs;
    private KitPurchaseHook? kitPurchaseHook;

    public Plugin()
    {
        try
        {
            UseSqlite();

            Configuration = LoadConfiguration();
            Status = new PluginStatusService(PluginInterface, Configuration);
            kitPurchaseHook = new KitPurchaseHook(MarketBoard, PlayerState, Status.KitPurchases, Status.Refresh);

            setupWindow = new SetupWindow(Status);
            mainWindow = new MainWindow(Status, Configuration, () => setupWindow.IsOpen = true, OpenConfig, UpdateInfoBar);
            configWindow = new ConfigWindow(Configuration, Status, UpdateInfoBar);
            windowSystem.AddWindow(setupWindow);
            windowSystem.AddWindow(mainWindow);
            windowSystem.AddWindow(configWindow);

            CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "Open Drydock. Subcommands: a tab's name (fleet, salvage, fc points, ...) opens it there, what's new (the changes in each update), setup (check the other plugins), refresh (read again), config (settings).",
            });

            BigFont.Init(PluginInterface.UiBuilder);
            PluginInterface.UiBuilder.Draw += windowSystem.Draw;
            PluginInterface.UiBuilder.OpenMainUi += OpenMain;
            PluginInterface.UiBuilder.OpenConfigUi += OpenConfig;

            infoBar = DtrBar.Get("Drydock");
            infoBar.Tooltip = FleetSummary.DefaultTooltip;
            infoBar.OnClick = _ => OpenMain();
            infoBar.Shown = false;

            // The setup window waits for the plugins to load after a login; a plugin installed mid-session starts the wait now.
            if (ClientState.IsLoggedIn) setupAutoOpen.NoteLogin(DateTime.UtcNow);
            ClientState.Login += OnLogin;
            ClientState.Logout += OnLogout;
            Framework.Update += OnFrameworkUpdate;

            Status.Refreshed += OnRefreshed;
            Status.Refresh();
        }
        catch
        {
            Teardown();
            throw;
        }
    }

    // winsqlite3 from System32: nothing native in the plugin folder to lock it against updates. Wine has no
    // winsqlite3 (XIVLauncher.Core on Linux and the Steam Deck), so there it uses the e_sqlite3 Dalamud ships
    // and has already loaded; still nothing native in the plugin folder.
    private static void UseSqlite()
    {
        // SetProvider calls into the library, so a missing winsqlite3 throws right there.
        try
        {
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        }
        catch (DllNotFoundException)
        {
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
            Log.Information("winsqlite3 not found, using Dalamud's e_sqlite3");
        }
    }

    // A config that cannot be read or holds out-of-range values falls back to defaults instead of stopping the plugin.
    // A fresh install (neither the configuration nor history.db was there before this load) saves ImportOfferPending with
    // its first configuration, so the import is offered until its step has run, on this load or a later one.
    private static Configuration LoadConfiguration()
    {
        Configuration config;
        try
        {
            // A fresh install has nothing new to show, and the mark is saved so the next update finds it. A config without
            // a mark is an older install, so the dot shows; so is no config beside Drydock's own history, which every
            // version since 1.0 creates on its first refresh, even when no setting was ever changed.
            var loaded = PluginInterface.GetPluginConfig() as Configuration;
            if (loaded is null && !File.Exists(Path.Combine(PluginInterface.GetPluginConfigDirectory(), "history.db")))
            {
                loaded = new Configuration { LastSeenChangelog = RunningVersion.ToString(3), ImportOfferPending = true };
                try
                {
                    loaded.Save();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Drydock could not save its first configuration");
                }
            }
            config = loaded ?? new Configuration();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Drydock could not read its configuration, using the defaults");
            config = new Configuration();
        }
        config.Sanitize();
        return config;
    }

    // info bar off the cached fleet; also the only thing that refreshes while every window is closed
    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now - lastTick < TimeSpan.FromSeconds(1)) return;
        lastTick = now;

        if (now - lastBackgroundRefresh >= BackgroundRefresh)
        {
            lastBackgroundRefresh = now;
            Status.Refresh();
        }
        UpdateInfoBar();
        CheckSetup();
    }

    private string? lastInfoBarError;

    // Runs on the game's framework tick: whatever goes wrong here is logged once and hides the entry, never thrown.
    private void UpdateInfoBar()
    {
        if (disposed) return;
        try
        {
            var snap = Status.Snapshot;
            var excluded = CharacterFilter.WithAutoRetainer(snap.ShownKeys(Configuration.ExcludedCharacters), snap.Reads.AutoRetainer?.Characters);
            var view = FleetSummary.InfoBar(Configuration.ShowInfoBar, Status.Results, snap.Reads.Fleet, excluded, DateTime.UtcNow);
            var change = infoBarState.Next(view);
            if (change.SetText) infoBar.Text = view.Text!;
            if (change.SetTooltip) infoBar.Tooltip = view.Tooltip;
            if (change.SetShown) infoBar.Shown = change.Shown;
        }
        catch (Exception ex)
        {
            if (lastInfoBarError != ex.Message)
            {
                lastInfoBarError = ex.Message;
                Log.Error(ex, "Drydock info bar failed");
            }
            infoBarState.Reset();
            infoBar.Shown = false;
        }
    }

    private void OnLogin() => setupAutoOpen.NoteLogin(DateTime.UtcNow);

    private void OnLogout(int type, int code) => setupAutoOpen.NoteLogout();

    // Opens the setup window by itself once per session, after the plugins had time to load; closes it again
    // when everything is ready and it was opened that way. The main window is never opened from here.
    private void CheckSetup()
    {
        if (disposed) return;
        // an import step waiting for an answer keeps the window open like a plugin that is not ready
        var ready = Status.RequiredReady && !Status.ImportOffered;
        if (setupAutoOpen.ShouldOpen(DateTime.UtcNow, Status.Results.Count > 0, ready))
        {
            setupWindow.IsOpen = true;
            setupOpenedByUs = true;
        }
        else if (setupOpenedByUs && ready)
        {
            setupOpenedByUs = false;
            // an import or skip answered in it: left open so the player sees what was brought in
            if (!setupWindow.ImportAnswered) setupWindow.IsOpen = false;
        }
    }

    // Fires on the refresh worker: whatever touches windows or the bar goes to the framework thread, without waiting for it.
    private void OnRefreshed()
    {
        if (disposed) return;
        Framework.RunOnFrameworkThread(() =>
        {
            UpdateInfoBar();
            CheckSetup();
        });
    }

    private void OnCommand(string command, string args)
    {
        var sub = args.Trim().ToLowerInvariant();
        switch (sub)
        {
            case "":
                OpenMain();
                break;
            case "setup":
                setupOpenedByUs = false;
                setupWindow.IsOpen = true;
                Status.Refresh();
                break;
            case "refresh":
                Status.Refresh();
                break;
            case "config":
                OpenConfig();
                break;
            case "what's new":
            case "whats new":
            case "whatsnew":
                mainWindow.ShowWhatsNew();
                break;
            default:
                // A tab by name: "/drydock fleet", "/drydock fc points" or "/drydock fcpoints".
                var tab = Array.Find(MainWindow.TabNames,
                    t => string.Equals(t.Replace(" ", ""), sub.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
                if (tab is not null)
                    mainWindow.ShowTab(tab);
                else
                    ChatGui.Print($"Drydock: unknown subcommand \"{sub}\". Use /drydock, /drydock <tab> (fleet, salvage, ...), /drydock setup, /drydock refresh, /drydock config or /drydock what's new.");
                break;
        }
    }

    private void OpenMain() => mainWindow.Toggle();
    private void OpenConfig() => configWindow.Toggle();

    public void Dispose() => Teardown();

    // Also runs on a constructor that threw partway, so every step tolerates what was never built.
    private void Teardown()
    {
        if (disposed) return;
        disposed = true;

        kitPurchaseHook?.Dispose();
        if (Status is not null) Status.Refreshed -= OnRefreshed;
        Framework.Update -= OnFrameworkUpdate;
        ClientState.Login -= OnLogin;
        ClientState.Logout -= OnLogout;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMain;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfig;

        CommandManager.RemoveHandler(CommandName);
        windowSystem.RemoveAllWindows();
        BigFont.Dispose();
        infoBar?.Remove();
        configWindow?.Flush(false);
        Status?.Dispose();
    }
}
