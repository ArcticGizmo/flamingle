using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Flamingle.App.Native;
using Flamingle.App.Services;
using Flamingle.App.Views;
using Flamingle.App.Views.Settings;
using Flamingle.Core;
using Flamingle.Core.Changelog;
using Flamingle.Core.Geometry;
using Flamingle.Core.Grouping;
using Flamingle.Core.Persistence;
using Flamingle.Core.Saved;
using Flamingle.Core.Settings;
using Flamingle.Core.Zones;

namespace Flamingle.App;

public partial class App : Application
{
    private readonly FlockRegistry _registry = new();
    private readonly WinEventHooks _hooks = new();
    private JsonFile<AppSettings>? _settingsFile;
    private JsonFile<FlockSnapshot>? _flocksFile;
    private AppSettings _settings = AppSettings.Default;
    private FlockController? _controller;
    private ZoneDragService? _zones;
    private ZoneContainerService? _containers;
    private SavedFlockService? _saved;
    private RelaunchService? _relaunch;
    private FlockDesignService? _design;
    private TaskbarService? _taskbar;
    private HotkeyService? _hotkeys;
    private readonly UpdateService _updates = new();
    private TrayNotifier? _notifier;
    private TrayIcon? _tray;
    private NativeMenuItem? _updateItem;
    private PickerWindow? _picker;
    private SettingsWindow? _settingsWindow;
    private ChangelogWindow? _changelogWindow;

    private static string Version
    {
        get
        {
            var v = typeof(App).Assembly.GetName().Version;
            return v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Tray-resident: no main window, so closing the picker mustn't exit the app.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Carries settings and flocks over from the old Gaggle data folder on first run.
            LegacyData.Migrate(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppProfile.IsDev);

            var dataDir = AppProfile.DataDirectory();
            _settingsFile = new JsonFile<AppSettings>(Path.Combine(dataDir, "settings.json"));
            _settings = _settingsFile.Load(AppSettings.Default);
            // First launch after an update: pick the changelog entries newer than the version that last ran here,
            // then stamp this version so they're shown only once. No last-seen version is a fresh install —
            // seeded silently, nothing to show.
            var whatsNew = PendingChangelog(_settings);
            _settings = _settings with { LastSeenVersion = Version };
            // Write the settings back so the file always shows every option (including newly added ones).
            _settingsFile.Save(_settings);
            StartWithWindows.Refresh();

            // Re-attach to flocks from the last run whose windows are still open.
            _flocksFile = new JsonFile<FlockSnapshot>(Path.Combine(dataDir, "flocks.json"));
            _registry.Load(_flocksFile.Load(FlockSnapshot.Empty).ToGroups(WindowQuery.IsAlive));
            _registry.Changed += OnRegistryChanged;
            SaveFlocks();

            _notifier = new TrayNotifier();
            _notifier.Shown += () => DebugLog.Write("notification shown");
            AdoptStableMonitorKeys(Monitors.All());

            _controller = new FlockController(_registry, _hooks, () => _settings);
            _controller.Notice += ToastWindow.Show;
            _controller.Start();

            _containers = new ZoneContainerService(() => _settings, _hooks, Path.Combine(dataDir, "zones.json"));
            _containers.Notice += ToastWindow.Show;
            _containers.Slotted += (hwnd, monitor) => _controller.JoinZoneFlock(hwnd, monitor);
            _containers.Unslotted += hwnd => _controller.LeaveZoneFlock(hwnd);
            // A layout of one desktop takes only that desktop's zone flock along (all of them, if zone flocks span desktops).
            _containers.Rehomed += (from, to, desktop) =>
                _registry.RehomeZoneFlocks(from, to.DeviceName, g => FlockController.ZoneFlockName(to.DeviceName, g.ZoneDesktop),
                    _settings.ZoneFlockPerDesktop ? desktop : null);
            _containers.Swapped += (a, b, desktop) =>
                _registry.SwapZoneFlocks(a.DeviceName, b.DeviceName, g => FlockController.ZoneFlockName(g.ZoneMonitor!, g.ZoneDesktop),
                    _settings.ZoneFlockPerDesktop ? desktop : null);
            _containers.DisplaysChanged += AdoptStableMonitorKeys;
            _containers.LayoutPicked += ApplyLayout;
            _containers.SettingsRequested += () => ShowSettings("zones");
            _containers.MinimiseRequested += device =>
            {
                if (!_controller.MinimiseZoneFlock(device))
                    ToastWindow.Show("This layout has no flock — turn on \"Zoned windows form a flock\" in Settings → Zones.");
            };
            _containers.PanelFlocksFor = device => new PanelFlocks(_controller.CurrentZoneFlock(device)?.Name, _saved?.All ?? []);
            _containers.FlockRenameRequested += (device, name) =>
            {
                if (_controller.CurrentZoneFlock(device) is { } group) _registry.Rename(group, name);
            };
            _containers.FlockSaveRequested += (device, name) =>
            {
                if (_controller.CurrentZoneFlock(device) is { } group) _saved?.Save(group, name);
            };
            _containers.FlockLoadRequested += LoadSavedFlock;
            _containers.Start();

            _zones = new ZoneDragService(_hooks, () => _settings, _containers);
            _zones.Start();

            _saved = new SavedFlockService(Path.Combine(dataDir, "saved-flocks.json"), _containers);
            _saved.Load();
            _saved.Notice += ToastWindow.Show;
            _saved.Notified += n => Notify(n, "flocks");
            _saved.Changed += () =>
            {
                _settingsWindow?.RefreshFlocks();
                _containers.RefreshPanels();
            };

            _relaunch = new RelaunchService(_containers, _controller, ApplyLayout, FormFlock);
            _relaunch.Notice += ToastWindow.Show;
            _relaunch.Notified += n => Notify(n, "flocks");

            var saved = _saved;
            _design = new FlockDesignService(_containers, _hooks, saved.Update, OpenWindows,
                (handle, z) => saved.CaptureWindow((IntPtr)handle, z),
                (flock, isNew) =>
                {
                    ShowSettings("flocks");
                    _settingsWindow?.ShowForm(flock, isNew);
                });
            _design.Notice += ToastWindow.Show;
            // A window dragged in design mode is being added to a saved flock, not snapped into a zone.
            _zones.Paused = () => _design.IsOpen;

            _taskbar = new TaskbarService(_registry, _controller, _hooks, () => _settings);
            _taskbar.Sync();

            // Out-of-context hooks deliver on this (UI) thread's message loop.
            _hooks.Start();

            _hotkeys = new HotkeyService();
            _hotkeys.LayoutMenuRequested += () =>
            {
                if (_design?.IsOpen != true) _containers.ToggleEditAtCursor();
            };
            _hotkeys.SlotRequested += slot => _controller.ToggleSlot(slot);
            ApplyHotkeys();

            SetupTray(desktop);

            _updates.Notice += ToastWindow.Show;
            _updates.Notified += n => Notify(n, "about");
            _updates.Changed += () =>
            {
                UpdateTrayUpdateItem();
                _settingsWindow?.RefreshUpdates();
            };
            _updates.ExitRequested += () => desktop.Shutdown();

            if (whatsNew is { Count: > 0 })
                Dispatcher.UIThread.Post(() => ShowChangelog(UpdatedSubhead(whatsNew), whatsNew), DispatcherPriority.Background);

            desktop.Exit += (_, _) =>
            {
                _hotkeys?.Dispose();
                _zones?.Dispose();
                _relaunch?.Dispose();
                _containers?.Dispose();
                _taskbar?.Dispose();
                _hooks.Dispose();
                _notifier?.Dispose();
                _tray?.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyHotkeys()
    {
        if (_hotkeys is null) return;
        var refused = _hotkeys.Apply(_settings);
        if (refused.Count > 0)
            Notify(new("Some shortcuts aren't working",
                $"Another app already uses {string.Join(", ", refused)}. Change them in Settings → Shortcuts.", Warning: true),
                "shortcuts");
    }

    /// <summary>
    /// Background news: a Windows notification (clicking it opens Settings on <paramref name="page"/>), or a toast
    /// when they're switched off or Windows won't take one.
    /// </summary>
    private void Notify(Notification n, string page)
    {
        var sent = _settings.WindowsNotifications && _notifier?.Show(n.Title, n.Text, n.Warning, () => ShowSettings(page)) == true;
        DebugLog.Write($"notify \"{n.Title}\": {(sent ? "sent to Windows" : "toast")}");
        if (!sent) ToastWindow.Show($"{n.Title} — {n.Text}");
    }

    /// <summary>The tray holds only the essentials; everything else lives in the settings window, which clicking
    /// the icon opens.</summary>
    private void SetupTray(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var menu = new NativeMenu();

        // Read-only, like Perch's: which Flamingle this is (the (Dev) suffix marks a dev build beside an installed one).
        menu.Add(new NativeMenuItem($"Flamingle{AppProfile.DisplaySuffix} - {Version}") { IsEnabled = false });
        menu.Add(new NativeMenuItemSeparator());

        var settings = new NativeMenuItem("Settings…");
        settings.Click += (_, _) => ShowSettings();
        menu.Add(settings);

        var openData = new NativeMenuItem("Open data folder");
        openData.Click += (_, _) => OpenDataFolder();
        menu.Add(openData);

        menu.Add(new NativeMenuItemSeparator());

        _updateItem = new NativeMenuItem();
        _updateItem.Click += (_, _) => CheckOrRestartToUpdate();
        menu.Add(_updateItem);
        UpdateTrayUpdateItem();

        menu.Add(new NativeMenuItemSeparator());

        var quit = new NativeMenuItem("Quit Flamingle");
        quit.Click += (_, _) => desktop.Shutdown();
        menu.Add(quit);

        _tray = new TrayIcon
        {
            Icon = TrayIconArt.Create(AppProfile.IsDev),
            Menu = menu,
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowSettings();
        TrayIcon.SetIcons(this, [_tray]);
        UpdateTrayTooltip();
    }

    private void UpdateTrayTooltip()
    {
        if (_tray is null) return;
        _tray.ToolTipText = _registry.Groups.Count switch
        {
            0 => $"Flamingle{AppProfile.DisplaySuffix}",
            1 => $"Flamingle{AppProfile.DisplaySuffix} — 1 flock",
            var n => $"Flamingle{AppProfile.DisplaySuffix} — {n} flocks",
        };
    }

    /// <summary>One tray item for updates: check (and download), then — once one's downloaded — restart to install it.</summary>
    private void UpdateTrayUpdateItem()
    {
        if (_updateItem is null) return;
        var status = _updates.Status;
        _updateItem.Header = status.ReadyVersion is { } ready ? $"Restart to update to {ready}"
            : status.Busy ? status.Text
            : "Check for updates";
        _updateItem.IsEnabled = !status.Busy;
    }

    private void CheckOrRestartToUpdate()
    {
        if (_updates.Status.ReadyVersion is not null) _updates.RestartToUpdate();
        else _updates.Check();
    }

    private void ShowSettings() => ShowSettings(null);

    /// <summary>Open (or bring forward) the settings window, on <paramref name="page"/> if given.</summary>
    private void ShowSettings(string? page)
    {
        if (_controller is null) return;
        if (_settingsWindow is not null)
        {
            if (page is not null) _settingsWindow.Select(page);
            _settingsWindow.Activate();
            return;
        }

        var window = new SettingsWindow(new SettingsHost
        {
            Settings = () => _settings,
            Update = UpdateSettings,
            Registry = _registry,
            ToggleFlock = group => _controller.Toggle(group),
            NewFlock = ShowPicker,
            SavedFlocks = () => _saved?.All ?? [],
            SaveFlock = group => _saved?.Save(group),
            DeleteSavedFlock = id => _saved?.Delete(id),
            UpdateSavedFlock = flock => _saved?.Update(flock),
            DesignSavedFlock = (flock, isNew) => _design?.Open(flock, isNew),
            LoadSavedFlock = AskWhereAndLoad,
            FreeSavedFlockName = name => _saved?.FreeName(name) ?? name,
            OpenWindows = OpenWindows,
            CaptureWindow = (handle, z) => _saved?.CaptureWindow((IntPtr)handle, z),
            LayoutIdFor = monitor => ZoneLayout.ById(_containers?.LayoutIdFor(monitor) ?? _settings.LayoutIdFor(monitor.DeviceName)).Id,
            ApplyLayout = ApplyLayout,
            ApplyDefaultLayout = ApplyDefaultLayout,
            UseDefaultLayout = UseDefaultLayout,
            ClearMonitorLayouts = ClearMonitorLayouts,
            ShowZones = monitor => _zones?.Preview(monitor),
            FillZones = monitor => _containers?.FillWithOpenWindows(monitor),
            SuspendHotkeys = suspend =>
            {
                if (suspend) _hotkeys?.Suspend();
                else ApplyHotkeys();
            },
            OpenDataFolder = OpenDataFolder,
            Version = Version,
            UpdateStatus = () => _updates.Status,
            CheckForUpdates = _updates.Check,
            RestartToUpdate = _updates.RestartToUpdate,
            PreviewChangelog = PreviewChangelog,
        }, page ?? "flocks");
        window.Closed += (_, _) => { if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null; };
        _settingsWindow = window;
        window.Show();
    }

    /// <summary>The windows open now, for the designer to add one from.</summary>
    private static IReadOnlyList<WindowChoice> OpenWindows() => WindowQuery.Candidates()
        .Select(w => new WindowChoice(w.Handle, string.IsNullOrEmpty(w.ProcessName) ? "Window" : w.ProcessName, w.Title))
        .ToList();

    /// <summary>
    /// ▶ in Settings: ask which monitor to load onto (every screen offers "Load here", the one it was saved on marked),
    /// then load there. Only asked when there's a choice to make — more than one monitor, and the flock all on one.
    /// </summary>
    private void AskWhereAndLoad(SavedFlock flock)
    {
        var monitors = Monitors.All();
        if (monitors.Count < 2 || flock.Windows.Count == 0 || flock.Windows.Select(w => w.Placement.Monitor).Distinct().Count() != 1)
        {
            Relaunch(flock, null);
            return;
        }
        var first = flock.Windows[0].Placement;
        var savedOn = PlacementMapper.Monitor(first.Monitor, first.WorkArea, monitors).DeviceName;
        LoadTargetWindow.Ask(flock.Name, monitors, savedOn, ZoneOccupant, m => Relaunch(flock, m.DeviceName));
    }

    /// <summary>What's in a monitor's zones now — its zone flock on the desktop being looked at — or null.</summary>
    private string? ZoneOccupant(string device)
        => _controller?.CurrentZoneFlock(device) is { Members.Count: > 0 } g
            ? $"{g.Members.Count} window{(g.Members.Count == 1 ? "" : "s")} in \"{g.Name}\""
            : null;

    /// <summary>A saved flock picked in a layout's panel: load it onto that layout's monitor.</summary>
    private void LoadSavedFlock(string deviceName, Guid id)
    {
        if (_saved?.All.FirstOrDefault(f => f.Id == id) is { } flock) Relaunch(flock, deviceName);
    }

    /// <summary>
    /// Load a saved flock: find or start its apps and put their windows back. Inputs take their defaults for now —
    /// the load prompt that asks for them (and works out computed ones) is the next step.
    /// </summary>
    private void Relaunch(SavedFlock flock, string? ontoDevice)
    {
        if (_relaunch is null) return;
        var resolved = InputValues.Resolve(flock.InputList, new Dictionary<string, string>(), _ => null);
        _relaunch.Load(flock, resolved.Values, ontoDevice, resolved.Failed);
    }

    /// <summary>The windows a load placed become a flock with the saved flock's name. If they all went into one
    /// monitor's zones and make up its whole zone flock, that zone flock just takes the name.</summary>
    private void FormFlock(SavedFlock saved, IReadOnlyList<long> handles)
    {
        var groups = handles.Select(_registry.FindByWindow).Distinct().ToList();
        if (groups is [{ ZoneMonitor: not null } zone] && zone.Members.Count == handles.Count)
        {
            _registry.Rename(zone, saved.Name);
            return;
        }
        _registry.Create(saved.Name, handles.Select(h => WindowQuery.ToMember(WindowQuery.Snapshot((IntPtr)h))));
    }

    /// <summary>Pick a monitor's layout (from settings or a layout chip): remember it, and re-flow the windows
    /// already in its zones.</summary>
    private void ApplyLayout(MonitorInfo monitor, string layoutId)
    {
        // Switch the live layout first: saving the settings redraws the settings window, which shows the live one.
        _containers?.SetLayout(monitor, layoutId);
        UpdateSettings(_settings.WithLayout(monitor.DeviceName, layoutId));
    }

    /// <summary>Settings › Zones: pick the default layout. Monitors with no layout of their own switch over with it.</summary>
    private void ApplyDefaultLayout(string layoutId)
    {
        var from = ZoneLayout.ById(_settings.DefaultZoneLayout).Id;
        var next = _settings with { DefaultZoneLayout = layoutId };
        _containers?.FollowDefaultLayout(from, layoutId, next.FollowsDefaultLayout);
        UpdateSettings(next);
    }

    /// <summary>Settings › Zones: forget the layout picked for a monitor, so it follows the default again (on every
    /// desktop).</summary>
    private void UseDefaultLayout(MonitorInfo monitor)
    {
        var next = _settings.WithDefaultLayoutFor(monitor.DeviceName);
        _containers?.ResetLayouts(d => d == monitor.DeviceName, next.LayoutIdFor(monitor.DeviceName));
        UpdateSettings(next);
    }

    /// <summary>Settings › Zones: forget every monitor's pick (connected or not), so they all follow the default.</summary>
    private void ClearMonitorLayouts()
    {
        var next = _settings.WithoutMonitorLayouts();
        _containers?.ResetLayouts(_ => true, ZoneLayout.ById(next.DefaultZoneLayout).Id);
        UpdateSettings(next);
    }

    /// <summary>A monitor's GDI name (<c>\\.\DISPLAY3</c>) changes every time it reconnects, so state keyed by it
    /// (saved by an older version, or made mid display change before the stable id could be read) folds into the
    /// connected monitor's stable key — joining the zone flock already there rather than sitting beside it.</summary>
    private void AdoptStableMonitorKeys(IReadOnlyList<MonitorInfo> monitors)
    {
        foreach (var m in monitors)
        {
            if (m.GdiName is not { } gdi || gdi == m.DeviceName) continue;
            if (_settings.ZoneLayouts.TryGetValue(gdi, out var layout) && !_settings.ZoneLayouts.ContainsKey(m.DeviceName))
                UpdateSettings(_settings.WithLayout(m.DeviceName, layout));
            _registry.FoldZoneFlocks(gdi, m.DeviceName, g => FlockController.ZoneFlockName(m.DeviceName, g.ZoneDesktop));
        }
    }

    private void ShowPicker()
    {
        if (_controller is null) return;
        if (_picker is not null)
        {
            _picker.Activate();
            return;
        }

        // Seed the snap-group guess from the window the user was in before they opened settings.
        var seed = _controller.LastFocus;
        var windows = WindowQuery.Candidates();
        var guess = seed != 0 ? SnapGroupDetector.Detect(seed, windows) : [];
        var rows = windows
            .Select(w => new PickerWindow.Row(w, guess.Contains(w.Handle), _registry.FindByWindow(w.Handle)?.Name))
            .ToList();

        var picker = new PickerWindow(rows, _registry.Groups.Count + 1, fromSnapGuess: seed != 0);
        picker.Confirmed += (name, picked) => _controller.Create(name, picked.Select(WindowQuery.ToMember));
        picker.Closed += (_, _) => { if (ReferenceEquals(_picker, picker)) _picker = null; };
        _picker = picker;
        picker.Show();
    }

    /// <summary>Persist new settings and re-apply whatever they affect.</summary>
    private void UpdateSettings(AppSettings settings)
    {
        var old = _settings;
        _settings = settings;
        _settingsFile?.Save(settings);

        if (old.LayoutMenuHotkey != settings.LayoutMenuHotkey || old.SlotHotkeyModifiers != settings.SlotHotkeyModifiers)
            ApplyHotkeys();
        if (old.LayoutPerDesktop != settings.LayoutPerDesktop)
            _containers?.RekeyDesktops();
        _taskbar?.Sync();
        _settingsWindow?.Refresh();
    }

    private void OnRegistryChanged()
    {
        SaveFlocks();
        UpdateTrayTooltip();
        _taskbar?.Sync();
        _settingsWindow?.RefreshFlocks();
        _containers?.RefreshPanels();
    }

    private void SaveFlocks() => _flocksFile?.Save(FlockSnapshot.From(_registry));

    /// <summary>The changelog sections to show on this launch: none unless the pop-up is on and a different version
    /// ran here last — then only the releases in between.</summary>
    private static IReadOnlyList<ChangelogSection>? PendingChangelog(AppSettings settings)
    {
        if (!settings.ShowChangelogOnUpdate || string.IsNullOrWhiteSpace(settings.LastSeenVersion)) return null;
        if (settings.LastSeenVersion == Version || ChangelogMarkdown.LoadEmbedded() is not { } markdown) return null;
        return ChangelogParser.UnseenSince(markdown, settings.LastSeenVersion, Version);
    }

    private static string UpdatedSubhead(IReadOnlyList<ChangelogSection> sections) => sections.Count == 1
        ? $"Updated to {sections[0].Display}."
        : $"Updated to {sections[0].Display} — {sections.Count} releases since {sections[^1].Display}.";

    private void ShowChangelog(string subhead, IReadOnlyList<ChangelogSection> sections)
    {
        _changelogWindow?.Close();
        var window = new ChangelogWindow(subhead, sections,
            onSuppress: () => UpdateSettings(_settings with { ShowChangelogOnUpdate = false }));
        window.Closed += (_, _) => { if (ReferenceEquals(_changelogWindow, window)) _changelogWindow = null; };
        _changelogWindow = window;
        window.Show();
        window.Activate();
    }

    /// <summary>Settings → Changelog (Debug builds): the window an update from one version to another would show,
    /// empty range included.</summary>
    private void PreviewChangelog(string from, string to)
    {
        if (ChangelogMarkdown.LoadEmbedded() is not { } markdown) return;
        var sections = ChangelogParser.UnseenSince(markdown, from, to);
        ShowChangelog(sections.Count == 0
            ? $"Nothing between {from} and {to}."
            : $"Preview: {from} → {to} ({sections.Count} release{(sections.Count == 1 ? "" : "s")}).", sections);
    }

    private static void OpenDataFolder()
    {
        var dir = AppProfile.DataDirectory();
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }
}
