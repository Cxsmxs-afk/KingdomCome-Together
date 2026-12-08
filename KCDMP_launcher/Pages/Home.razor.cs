// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
// Portions from the original project, marczukmichal/kcd2-multiplayer; its author keeps their copyright (AUTHORS).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using KCDMP_launcher.Components;
using KCDMP_launcher.Components.Shared;
using KCDMP_launcher.Models;
using KCDMP_launcher.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Serilog;
using KcdMp.Wire;
using KcdMp.Setup;
using SessionRole = KCDMP_launcher.Models.SessionRole;


// TO DO
// SPLIT THIS MF INTO SEVERAL COMPONENTS, THIS FILE IS GETTING OUT OF HAND

namespace KCDMP_launcher.Pages
{
    public partial class Home
    {

        [Inject] public required IJSRuntime JSRuntime { get; set; }
        [Inject] public required UiService UiService { get; set; }

        [Inject] public required NetService NetService { get; set; }

        #region Constants
        private const string FavoritesFileName = "favorites.json";
        private const string SettingsFileName = "settings.json";
        private ServerList? serverListComponent;
        #endregion

        #region State
        private bool isLoading = false;
        private string errorMessage = "";



        // Modals
        private bool showExitConfirm = false;
        private bool showSettings = false;
        private bool showHostInfo = false;
        private bool showReportBug = false;
        private bool showAbout = false;   // WO-148
        private bool showVersionMismatch = false;
        private string versionMismatchMessage = "";
        private CancellationTokenSource? versionPollCts;
        // WO-123: the joiner's world transfer ("Receiving the world... 62%"), polled from the agent.
        private string joinStatusMessage = "";
        private string joinStatusState = "idle";   // WO-125: "choose" shows the first-join buttons
        private bool joinCanFresh;                 // WO-154: no usable save -- "Join with a new character"
        // WO-140: a joiner waits at the main menu and joins the host's world from there.
        internal const string JoinerReadyText = "Stay at the main menu. Don't load a save. Click CONNECT -- you'll join your host's world automatically.";
        private bool ownWorldModalShown;           // WO-140: the "you loaded your own save" modal, once per stretch

        private DotNetObjectReference<Home>? objRef;
        private AppSettings settings = new AppSettings();
        private ServerInfo? serverToEdit = null;
        #endregion

        #region Host state
        private Process? hostedRelayProcess = null;
        private List<string> hostLanAddresses = new List<string>();
        private string hostErrorMessage = "";
        #endregion

        #region Master server state (WO-35)
        private Process? hostedMasterServerProcess = null;
        #endregion

        #region Launch/connect state
        private enum LaunchStage { Idle, WaitingForConnect, Injecting, Verifying, PluginWaiting, Connected, Failed }
        private LaunchStage launchStage = LaunchStage.Idle;
        private Process? pendingGameProcess;
        private string? pendingDllPath;
        private string? pendingGameExe;
        private DateTime? nativeProofSince;
        private string launchStatusMessage = "";
        private SessionAgentRun? agentRun;
        private Process? agentProcess => agentRun?.Agent;
        #endregion

        #region Filter State
        private bool isFilterOpen = false;
        private string filterName = "";
        private string filterMap = "";
        private int? filterMinPlayers;
        private int? filterMaxPlayers;
        private int? filterMinPing;
        private int? filterMaxPing;
        private bool filterShowFavorites = false;
        private bool filterHideUnreachable = false;
        #endregion

        #region Data & Logic
        private HashSet<string> favoriteIps = new HashSet<string>();
        private string currentSortColumn = "Players";
        private bool isAscending = false;

        // Dummy Data
        private List<ServerInfo> servers = new List<ServerInfo>();
    //    private List<ServerInfo> servers = new List<ServerInfo>
    //{
    //    new ServerInfo { Name = "Official PL Server #1", Ip = "127.0.0.1", Port = 27015, MapName = "skalitz_survival", Players = 12, MaxPlayers = 64, Ping = 25 },
    //    new ServerInfo { Name = "Roleplay Tavern", Ip = "192.168.1.5", Port = 7777, MapName = "rataje_city", Players = 60, MaxPlayers = 64, Ping = 42 },
    //    new ServerInfo { Name = "High Ping Test", Ip = "10.0.0.2", Port = 28000, MapName = "debug_map", Players = 1, MaxPlayers = 10, Ping = 150 },
    //    new ServerInfo { Name = "Laggy Server", Ip = "10.0.0.2", Port = 28000, MapName = "forest", Players = 5, MaxPlayers = 10, Ping = 80 },
    //    new ServerInfo { Name = "Polish Hussars", Ip = "10.0.0.5", Port = 28000, MapName = "skalitz_survival", Players = 32, MaxPlayers = 64, Ping = 30 },
    //};
        private const string CustomServersFileName = "custom_servers.json";
        private bool showAddServer = false;
        private List<ServerInfo> customServers = new List<ServerInfo>();

        public void DisplayError()
        {
            UiService.ShowError("This is a test error message!");
        }

        private IEnumerable<ServerInfo> filteredAndSortedServers
        {
            get
            {
                var allServers = servers.Concat(customServers).AsEnumerable();
                var query = allServers;

                if (!string.IsNullOrWhiteSpace(filterName))
                    query = query.Where(s => s.Name != null && s.Name.Contains(filterName, StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrWhiteSpace(filterMap) && filterMap != "All Maps")
                    query = query.Where(s => s.MapName == filterMap);

                if (filterMinPlayers.HasValue) query = query.Where(s => s.Players >= filterMinPlayers.Value);
                if (filterMaxPlayers.HasValue) query = query.Where(s => s.Players <= filterMaxPlayers.Value);

                if (filterMinPing.HasValue) query = query.Where(s => s.Ping >= filterMinPing.Value);
                if (filterMaxPing.HasValue) query = query.Where(s => s.Ping <= filterMaxPing.Value);

                if (filterHideUnreachable)
                {
                    query = query.Where(s => s.Ping >= 0);
                }

                if (filterShowFavorites)
                    query = query.Where(s => favoriteIps.Contains(s.Ip));

                return currentSortColumn switch
                {
                    "Name" => isAscending ? query.OrderBy(s => s.Name) : query.OrderByDescending(s => s.Name),
                    "Map" => isAscending ? query.OrderBy(s => s.MapName) : query.OrderByDescending(s => s.MapName),
                    "Players" => isAscending ? query.OrderBy(s => s.Players) : query.OrderByDescending(s => s.Players),
                    "Ping" => isAscending ? query.OrderBy(s => s.Ping) : query.OrderByDescending(s => s.Ping),
                    _ => query
                };
            }
        }
        private List<string> availableMaps => servers.Select(s => s.MapName).Distinct().ToList();

        private void ResetFilters()
        {
            filterName = "";
            filterMap = "";
            filterMinPlayers = null;
            filterMaxPlayers = null;
            filterMinPing = null;
            filterMaxPing = null;
            filterShowFavorites = false;
            filterHideUnreachable = true;
            StateHasChanged();
        }
        #endregion

        #region Lifecycle & Methods
        protected override async Task OnInitializedAsync()
        {
            LoadFavorites();
            LoadSettings();
            LoadCustomServers();
            StartSetupCheck();   // WO-150: in the background; replaces the old "open Settings when no game path" check
            CheckInstallIntegrity();
            Globals.OnStyleChanged += OnStyleChanged;
            await EnsureLocalMasterServerAsync();
            await RefreshApp();
        }

        /// <summary>
        /// WO-32 follow-up: a mixed install (some DLLs from one build, some
        /// from another -- the half-applied-installer failure) is invisible
        /// to the wire protocol because the mix is inside one machine, so
        /// the launcher checks for it the moment it starts. Reuses the
        /// version-mismatch modal: same shape of problem, same "someone
        /// needs to update" conversation, just with yourself.
        /// </summary>
        private void CheckInstallIntegrity()
        {
            var problem = InstallIntegrity.CheckForPartialInstall();
            if (problem is null) return;
            Log.Warning("Partial install detected: {Problem}", problem);
            versionMismatchMessage = problem;
            showVersionMismatch = true;
        }

        private void OnStyleChanged() => _ = ApplyStyleProfile();

        /// <summary>
        /// Pushes the current StyleProfile's palette over site.css's :root
        /// defaults (see StyleProfile.ToCssVariables). Called once after first
        /// render -- JS interop is not available before then -- and again on
        /// every Globals.OnStyleChanged, so switching or editing a profile
        /// takes effect immediately without a restart.
        /// </summary>
        private async Task ApplyStyleProfile()
        {
            try { await JSRuntime.InvokeVoidAsync("applyKcdTheme", Globals.CurrentStyleProfile.ToCssVariables()); }
            catch (Exception ex) { Log.Debug(ex, "Could not apply the style profile"); }
        }

        //CUSTOM SERVERS LOGIC
        private void LoadCustomServers()
        {
            try
            {
                if (File.Exists(CustomServersFileName))
                {
                    var json = File.ReadAllText(CustomServersFileName);
                    var loaded = JsonSerializer.Deserialize<List<ServerInfo>>(json);
                    if (loaded != null) customServers = loaded;
                }
            }
            catch (Exception caughtFailure) { KcdMp.Wire.ProcessFaultLog.Support.ReportThrottled("launcher-custom-servers", caughtFailure); }
            NoteCustomServerKeys();   // WO-154: each entry's address as the file has it, for an edit
        }

        private void AddCustomServer(ServerInfo newServer)
        {
            if (!customServers.Any(s => s.Ip == newServer.Ip && s.Port == newServer.Port))
            {
                customServers.Add(newServer);
                SaveCustomServer(newServer, ServerChange.Add);   // WO-154: this entry only
            }
            showAddServer = false;
            StateHasChanged();
        }
        private void OpenAddModal()
        {
            serverToEdit = null;
            showAddServer = true;
            StateHasChanged();
        }

        public void OpenEditModal(ServerInfo server)
        {
            serverToEdit = server;
            showAddServer = true;
            StateHasChanged();
        }

        private void HandleServerUpdate(ServerInfo updatedServer)
        {
            SaveCustomServer(updatedServer, ServerChange.Edit);   // WO-154: this entry only
            StateHasChanged();
        }


        private void RemoveCustomServer(ServerInfo server)
        {
            var customToRemove = customServers.FirstOrDefault(s => s.Ip == server.Ip && s.Port == server.Port);

            if (customToRemove != null)
            {
                customServers.Remove(customToRemove);

                SaveCustomServer(customToRemove, ServerChange.Remove);   // WO-154: this entry only
                serverListComponent?.ClearSelection();
                StateHasChanged();
            }
        }

        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            if (firstRender)
            {
                objRef = DotNetObjectReference.Create(this);
                await JSRuntime.InvokeVoidAsync("registerGlobalKeys", objRef);
                await ApplyStyleProfile();

                await JSRuntime.InvokeVoidAsync("eval", @"
                document.addEventListener('keydown', (e) => {
                    if(e.key === 'F10') {
                        e.preventDefault();
                        DotNet.invokeMethodAsync('KCDMP_launcher', 'ToggleSettingsStatic');
                    }
                })
            ");
            }
        }

        public void Dispose()
        {
            Globals.OnStyleChanged -= OnStyleChanged;
            objRef?.Dispose();
        }

        // JS Invokables
        [JSInvokable("ToggleSettingsStatic")] public static void ToggleSettingsStatic() { }

        [JSInvokable]
        public void ToggleFiltersJS()
        {
            isFilterOpen = !isFilterOpen;
            StateHasChanged();
        }

        [JSInvokable]
        public void ToggleSettingsJS()
        {
            // WO-154: opening re-reads settings.json (a value the mod menu wrote shows as saved);
            // closing without SAVE puts the unsaved edits back.
            if (showSettings) CancelSettings();
            else OpenSettings();
            StateHasChanged();
        }

        [JSInvokable]
        public void ExitApp()
        {
            if (showSettings) { CancelSettings(); StateHasChanged(); return; }
            if (isFilterOpen) { isFilterOpen = false; StateHasChanged(); return; }
            showExitConfirm = true;
            StateHasChanged();
        }

        [JSInvokable]
        public async Task RefreshApp()
        {
            if (isLoading) return;
            isLoading = true;
            StateHasChanged();

            // Independent of the list fetch below: an empty list is what "the
            // master is fine and nobody is hosting" looks like too, and the
            // status bar must not show that as "offline" (WO-35).
            Globals.IsMasterOnline = await NetService.IsMasterServerOnlineAsync(settings.MasterServerUrl);

            var fetchedServers = await NetService.GetServersFromMasterAsync(settings.MasterServerUrl);
            servers = fetchedServers;
            StateHasChanged();

            var tasks = servers.Concat(customServers).Select(async server =>
            {
                server.Ping = await NetService.SendPingServerAsync(server.Ip);

                // The info endpoint is a different port from the one peers
                // connect on. The master server (WO-35) now publishes each
                // relay's real one; fall back to the configured guess only
                // for a manually-added server, which the master never told
                // us about.
                var infoPort = server.InfoPort > 0 ? server.InfoPort : settings.ServerInfoPort;
                var details = await NetService.GetDedicatedServerInfoAsync(server.Ip, infoPort);

                if (details != null)
                {
                    server.MapName = details.MapName;
                    server.Players = details.Players;
                    server.MaxPlayers = details.MaxPlayers;
                    server.IsOnline = true;
                }
                else
                {
                    // Registered with the master but not answering. Leave the
                    // registered map name in place and say it is offline rather
                    // than showing counts we do not have.
                    server.IsOnline = false;
                }
                await InvokeAsync(StateHasChanged);
            });

            await Task.WhenAll(tasks);

            isLoading = false;
            StateHasChanged();
        }


        // Actions
        private void SortTable(string columnName) 
        { 
            if (currentSortColumn == columnName) 
            { 
                isAscending = !isAscending; 
            }
            else 
            { 
                currentSortColumn = columnName; isAscending = true; 
            } 
        }

        private void ToggleFavorite(ServerInfo server)
        {
            bool add = !favoriteIps.Contains(server.Ip);
            if (add) favoriteIps.Add(server.Ip);
            else favoriteIps.Remove(server.Ip);
            SaveFavorite(server.Ip, add);   // WO-154: this address only
        }

        /// <summary>
        /// Start the game and wait until it is ready to be injected into.
        ///
        /// This was written against a design that did not exist yet, and every
        /// assumption in it has since been settled by the native-plugin work:
        ///
        /// - It passed "+map &lt;name&gt;" to boot straight into a level. KCD2
        ///   loads a save; there is no level to boot into, so the argument and
        ///   the level-directory check that guarded it are both gone.
        /// - It injected the instant WHGame.dll became loadable, and started
        ///   the agent right after. Both happened well before the game's own
        ///   per-frame update loop was actually ticking, which is what the DLL
        ///   itself checks for -- see ConnectToGame below.
        ///
        /// The game must be the Modding Tools build. That is checked here
        /// rather than left to fail confusingly later — see AppSettings.GamePath.
        /// </summary>
        private async Task LaunchGame(SessionLaunchPlan? plan)
        {
            if (launchPreparationBusy || roleSwitchBusy || roleGame is not null)
            {
                Log.Information("MP-LAUNCH launch refused reason=game-already-tracked");
                UiService.ShowError("Close the current game before launching another session.");
                return;
            }
            launchPreparationBusy = true;
            try { await LaunchGameCoreAsync(plan); }
            finally { launchPreparationBusy = false; }
        }

        private async Task LaunchGameCoreAsync(SessionLaunchPlan? plan)
        {
            if (O4BlocksSession()) return;
            if (!await EnsureSetupReadyAsync()) return;   // WO-150: Host and Join unlock at Ready!
            lastLaunchPlan = plan;   // WO-157: LAUNCH ANYWAY repeats the selected role and destination
            if (plan == null && !settings.MenuTakeover)
            {
                UiService.ShowError("Enable the in-game co-op menu first.");
                return;
            }

            if (launchStage != LaunchStage.Idle && launchStage != LaunchStage.Failed)
            {
                UiService.ShowError("A launch is already in progress.");
                return;
            }

            if (string.IsNullOrEmpty(settings.GamePath) || !File.Exists(settings.GamePath))
            {
                UiService.ShowError("Game Executable not found! Please check Settings.");
                return;
            }

            if (!IsModdingToolsBuild(settings.GamePath))
            {
                UiService.ShowError(
                    "That looks like the retail game. KCD2 must be launched from the Modding Tools build " +
                    "(KCD2Mod), which is the only one with the debug API on port 1403 and the separate " +
                    "module DLLs the plugin hooks. Check Settings.");
                return;
            }

            // WO-127: a Steam host has no address to probe (the agent dials the code).
            // An unreachable address says why, in plain words, from the same test
            // the TEST CONNECTION button runs.
            if (plan?.Server is { SteamCode: null } server && !await IsServerReachableAsync(server))
            {
                await ShowConnectionTestAsync(server, launching: true);
                return;
            }

            string dllFullPath = ResolveAgainstLauncher(settings.DllPath);
            string agentPath = ResolveAgainstLauncher(settings.AgentPath);
            // WO-154: a file the launch needs that is gone or empty -- what an antivirus quarantine
            // leaves -- is told in plain words, by its name only (the old messages showed full paths).
            // WO-157: no injector exe any more (the launcher loads the DLL itself); a mod file the check
            // finds wrong offers "Launch anyway" instead of a dead end.
            if (!await PreLaunchFilesOkAsync(GameRootOf(settings.GamePath), dllFullPath, agentPath, Path.ChangeExtension(agentPath, ".dll")))
                return;

            // WO-175 S2: the player's whole saves folder backed up first (before WO-159 stages a start save into it).
            // A failure is logged and shown; the game starts anyway.
            await Wo175BackupBeforeSessionAsync();

            if (!await Wo159ConsentReadyAsync())
                return;

            bool menuPreparationStarted = false, gameStarted = false;
            try
            {
                var gameStartInfo = new ProcessStartInfo
                {
                    FileName = settings.GamePath,
                    UseShellExecute = false,
                    WorkingDirectory = GameRootOf(settings.GamePath)
                };

                // F4: inspect this installation's previous run before history or the game replaces its log.
                if (!await PrepareFacialFallbackAsync(GameRootOf(settings.GamePath)))
                {
                    UiService.ShowError("Der vorhandene Facial-Patch konnte nicht sicher geprüft oder entfernt werden. Schließe das Spiel und prüfe die Schreibrechte im Mod-Ordner vor dem nächsten Start.\n\nThe existing facial patch could not be verified or removed. Close the game and check write access to the mod folder before launching again.");
                    return;
                }
                // WO-144: the previous launch's logs are kept before the game starts over them
                LogBundle.KeepHistory(GameRootOf(settings.GamePath), Path.GetDirectoryName(agentPath) ?? "");
                // WO-154: the agent's first start of a launch (the keys pak). Windows refusing it stops
                // the launch here, before a game is started for nothing.
                if (await RefreshKeysPakAsync(agentPath, GameRootOf(settings.GamePath), IsInstalledFile(agentPath)) is { } keysBlock)
                {
                    ShowBlocked(keysBlock);
                    return;
                }
                // The engine indexes saves at startup. Prepare after the earlier launch gates have passed.
                menuPreparationStarted = settings.MenuTakeover;
                await Wo159PrepareMenuAsync(agentPath, menuPreparationStarted);
                var gameStartLocal = DateTime.Now;   // WO-154: the gate reads only this game's kcd.log
                var gameProcess = StartChecked(gameStartInfo);
                if (gameProcess == null)
                {
                    UiService.ShowError("The game process could not be started.");
                    return;
                }
                gameStarted = true;

                launchStage = LaunchStage.WaitingForConnect;
                launchStatusMessage = "Waiting for the game to start...";
                // WO-154: CONNECT waits until it can work (the host's world, the joiner's host), with the reason shown.
                var menuScope = roleGame = new MenuGameScope(gameProcess, gameStartLocal, gameStartInfo.WorkingDirectory,
                    GameLocator.InstallRootOf(gameStartInfo.FileName) ?? gameStartInfo.WorkingDirectory);
                pendingGameProcess = gameProcess;
                if (plan == null) menuScope.ChoosingHost = true;
                else SetSessionPlan(menuScope, plan, "launcher");
                Wo159StartDriver(menuScope, menuPreparationStarted);
                StateHasChanged();

                bool ready = await WaitForInjectableAsync(gameProcess, settings.InjectDelaySeconds);
                if (!ReferenceEquals(pendingGameProcess, gameProcess)) return;
                if (!ready)
                {
                    UiService.ShowError(gameProcess.HasExited
                        ? "Game process exited unexpectedly before injection."
                        : $"WHGame.dll did not load within {settings.InjectDelaySeconds}s, so the DLL was not injected.");
                    ResetLaunchState();
                    return;
                }

                pendingDllPath = dllFullPath;
                pendingGameExe = settings.GamePath;   // WO-157: the load checks it is this game
                // WO-140: the joiner's flow is the main menu (a joiner who loads his own save plays alone,
                // in a separate world -- the field trap); only the host loads a save first.
                launchStatusMessage = plan == null ? "Choose a saved host in the game menu." : RoleLaunchStatus(plan.Hosting);
                StateHasChanged();
            }
            catch (LaunchBlockedException lb)
            {
                ShowBlocked(lb.Block);   // WO-154: Windows refused the game's start
                ResetLaunchState();
            }
            catch (Exception ex)
            {
                // WO-127: plain words on screen, the exception in the log.
                errorMessage = ex.Message;
                Log.Error(ex, "Launch failed");
                UiService.ShowError("The game couldn't be started. Check the game path in Settings, then try again.");
                ResetLaunchState();
            }
            finally
            {
                if (menuPreparationStarted && !gameStarted) await Wo159CleanupPreparedMenuAsync();
            }
        }

        // Inject once for this game, then wait for this DLL's own readiness evidence.
        private async Task ConnectToGame()
        {
            if (launchStage != LaunchStage.WaitingForConnect || roleSwitchBusy || roleGame?.ActionInProgress == true)
            {
                Log.Information("MP-LAUNCH CONNECT not taken: action already active");
                return;
            }
            if (pendingGameProcess is not { } game || pendingPlan is not { } plan || pendingDllPath is not { } dllPath)
            {
                Log.Information("MP-LAUNCH CONNECT not taken: no prepared session");
                return;
            }

            if (game.HasExited)
            {
                UiService.ShowError("The game process has already exited.");
                ResetLaunchState();
                return;
            }

            // WO-154: the button is disabled while the gate is closed; a click that still arrives is not acted on.
            if (!ConnectEnabled)
            {
                Log.Information("MP-LAUNCH CONNECT not taken: {Reason}", connectGateReason);
                return;
            }
            if (plan.Hosting && hostedRelayProcess is not { HasExited: false })
            {
                Log.Warning("MP-LAUNCH CONNECT not taken: selected host relay is unavailable");
                UiService.ShowError("Start the local relay from Host Game before connecting.");
                return;
            }
            StopConnectGate();

            string waitingText = launchStatusMessage;   // WO-154: back to it when Windows refuses a start

            try
            {
                launchStage = LaunchStage.Injecting;
                launchStatusMessage = "Injecting...";
                StateHasChanged();

                // WO-157: the launcher loads the DLL itself (no KCDMP_LauncherInjector.exe for Windows to
                // remove or refuse): the same steps and checks, failing closed with a plain message.
                if (!ReferenceEquals(pendingGameProcess, game) || game.HasExited) return;
                DateTime injectedAfter = DateTime.UtcNow;
                var inject = await InjectFromLauncherAsync(game.Id, dllPath);
                if (!ReferenceEquals(pendingGameProcess, game) || game.HasExited) return;
                if (!inject.Ok)
                {
                    UiService.ShowError(inject.Message);
                    ResetLaunchState();
                    return;
                }

                nativeProofSince = injectedAfter;
                await FinishPluginConnectAsync(game, plan, dllPath, injectedAfter);
            }
            catch (LaunchBlockedException lb)
            {
                if (!CurrentPluginConnect(game, plan)) return;
                ShowBlocked(lb.Block);
                launchStage = nativeProofSince is null ? LaunchStage.WaitingForConnect : LaunchStage.PluginWaiting;
                launchStatusMessage = nativeProofSince is null ? waitingText : "The plugin is loaded. Check the agent file, then try again.";
                if (launchStage == LaunchStage.WaitingForConnect && roleGame is { } scope && RoleSessionCurrent(scope) && ReferenceEquals(pendingPlan, plan))
                    StartConnectGate(plan, scope);
                StateHasChanged();
            }
            catch (Exception ex)
            {
                if (!CurrentPluginConnect(game, plan)) return;
                errorMessage = ex.Message;
                Log.Error(ex, "Connect failed");
                UiService.ShowError("The multiplayer part couldn't be started. Try again; if it keeps failing, send the logs with Report a bug.");
                if (nativeProofSince is null) ResetLaunchState();
                else PluginConnectWaiting("Couldn't check or start multiplayer. Try again.");
            }
        }

        /// <summary>
        /// WO-125: the first-join answer ("Bring my character" / "Start fresh"),
        /// sent to the agent's /join-choice. The agent asks the host only after it.
        /// </summary>
        private async Task SendJoinChoiceAsync(string choice)
        {
            bool ok = await NetService.PostJoinChoiceAsync(agentRun?.Launch.StatusPort ?? settings.VersionIpcPort, choice);
            joinStatusMessage = !ok ? "The choice did not reach the agent -- try again."
                : choice.StartsWith("restore:", StringComparison.Ordinal) ? "Restoring the selected character..."
                : choice == "bring" || choice.StartsWith("character:", StringComparison.Ordinal) ? "Bringing your character..."
                : "Starting fresh...";
            joinStatusState = ok ? "chosen" : joinStatusState;
            await InvokeAsync(StateHasChanged);
        }

        /// <summary>
        /// WO-19. Polls the just-started agent's release-version IPC endpoint
        /// (dotnet/KcdMp.Client/VersionIpcServer.cs) for a bounded window,
        /// looking for the first connected peer whose release version
        /// differs from this launcher's own (<see cref="Globals.Version"/> --
        /// launcher and its bundled agent always ship under the same VERSION,
        /// so there is no need to also ask the agent for "its own" version).
        ///
        /// Deliberately does NOT run on every protocol mismatch: that case
        /// never gets this far, because the relay's hard refusal
        /// (ProtocolVersionMismatchException on the agent side) already
        /// prevents a connection, so this endpoint would report no peer at
        /// all. This only ever fires for a connection that *succeeded* but
        /// carries a different release version -- exactly the case the WO
        /// asked for, kept separate from the existing hard refusal rather
        /// than replacing any part of it.
        ///
        /// Stops after showing the notice once, after finding a same-version
        /// peer (nothing to say), or after the window elapses with no peer
        /// seen at all (solo session, or the agent never got that far).
        /// </summary>
        private async Task PollVersionMismatchAsync(int statusPort, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddMinutes(5);
            while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                await Task.Delay(3000, ct).ContinueWith(_ => { });
                if (ct.IsCancellationRequested) return;

                var status = await NetService.GetVersionStatusAsync(statusPort);
                if (ct.IsCancellationRequested) return;
                var peer = status?.Peers.FirstOrDefault();
                if (peer is null) continue; // agent not up yet, or no peer connected yet -- keep waiting

                var comparison = ReleaseVersionCompare.Compare(Globals.Version, peer.ReleaseVersion);
                if (comparison == ReleaseVersionComparison.Equal) return; // nothing to say

                versionMismatchMessage = comparison switch
                {
                    ReleaseVersionComparison.LocalIsOlder =>
                        $"You're on {Globals.Version}, your host is on {peer.ReleaseVersion} -- you'll need to update.",
                    ReleaseVersionComparison.LocalIsNewer =>
                        $"You're on {Globals.Version}, your host is on {peer.ReleaseVersion} -- they'll need to update.",
                    _ => "Versions don't match -- make sure everyone's on the latest release.",
                };
                showVersionMismatch = true;
                await InvokeAsync(StateHasChanged);
                return;
            }
        }

        private void ResetLaunchState()
        {
            launchStage = LaunchStage.Idle;
            pendingGameProcess = null;
            pendingPlan = null;
            pendingDllPath = null;
            nativeProofSince = null;
            showConnectedPanel = false;
            hidePendingPanel = false;
            showJoinRole = false;
            launchStatusMessage = "";
            versionPollCts?.Cancel();
            versionPollCts = null;
            StopConnectGate();   // WO-154
            Wo159OnLaunchReset();   // WO-159: the game's own menu again
            connectGateOpen = true;
            connectGateReason = "";
            StateHasChanged();
        }

        private bool PendingConnectCanBeCancelled => launchStage == LaunchStage.WaitingForConnect
            && !w159Takeover && !roleSwitchBusy && roleGame is { ActionInProgress: false, LoadIssued: false };

        private void CancelPendingConnect()
        {
            if (PendingConnectCanBeCancelled) ResetLaunchState();
        }

        private void StopAgentFromPreviousGame(Process game)
        {
            if (agentRun is not { } previous || previous.Agent.HasExited) return;
            if (ReferenceEquals(previous.Game, game) || !previous.Game.HasExited)
                throw new InvalidOperationException("The tracked agent still has its game process.");
            try { previous.Agent.Kill(); }
            catch (InvalidOperationException) when (previous.Agent.HasExited) { }
            if (!previous.Agent.WaitForExit(2000))
                throw new InvalidOperationException("The previous game's agent did not exit.");
        }

        // Host flow: start a local relay, show the address a friend needs to
        // join it, and launch the game connected to it (127.0.0.1, since the
        // host's own agent always talks to a relay on this machine regardless
        // of what address a friend uses to reach it).
        private async Task OpenHostModal()
        {
            if (O4BlocksSession()) return;
            if (HostSettingsLocked)
            {
                UiService.ShowError(RoleMenuText);
                return;
            }
            roleSwitchBusy = true;
            try
            {
                if (!await EnsureSetupReadyAsync()) return;   // WO-150: before a relay is started
                hostLanAddresses = NetService.GetLocalIPv4Addresses();
                if (!await EnsureHostedRelayAsync() && hostErrorMessage.Length == 0) return;
                showHostInfo = true;
                StartHostStatusPoll();
            }
            finally
            {
                roleSwitchBusy = false;
                StateHasChanged();
            }
        }

        private async Task<bool> EnsureHostedRelayAsync()
        {
            if (hostRelayPreparation is { } pending) return await pending;
            try { return await (hostRelayPreparation = PrepareHostedRelayAsync()); }
            finally { hostRelayPreparation = null; }
        }

        private Task<bool>? hostRelayPreparation;

        private async Task<bool> PrepareHostedRelayAsync()
        {
            hostErrorMessage = "";
            if (hostedRelayProcess is { HasExited: false }) return true;
            string relayPath = ResolveAgainstLauncher(settings.RelayPath);
            if (BlockedBeforeLaunch("", relayPath, Path.ChangeExtension(relayPath, ".dll"))) return false;
            bool startOurs = !settings.RelayReuse || await ApplyRelayDecisionAsync(await DecideRelayAsync(relayPath));
            if (startOurs && !await StartRelayAsync(relayPath)) return false;
            return hostedRelayProcess is { HasExited: false };
        }

        /// <summary>Starts this install's relay. False only when Windows refused it (the player has been told).</summary>
        private async Task<bool> StartRelayAsync(string relayPath)
        {
            try
            {
                var relayStartInfo = new ProcessStartInfo
                {
                    FileName = relayPath,
                    Arguments = RelayArguments(),   // WO-127: + Steam when "Also allow Steam" is on
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(relayPath)
                };
                hostedRelayProcess = StartChecked(relayStartInfo);
                // Give it a moment to bind before anyone tries to connect.
                // WO-154: until it answers, or 8 s -- a relay that failed to bind used to die after the
                // fixed 500 ms and looked hosted; the host's agent then went without its host claim.
                if (hostedRelayProcess is not null) await WaitForRelayAsync(hostedRelayProcess);
                if (hostedRelayProcess == null || hostedRelayProcess.HasExited)
                {
                    Log.Warning("The relay exited right after starting (code {Code})", hostedRelayProcess?.ExitCode);
                    hostErrorMessage = RelayExitedMessage(relayPath);
                    hostedRelayProcess = null;
                }
                return true;
            }
            catch (LaunchBlockedException lb)
            {
                ShowBlocked(lb.Block);   // WO-154: Windows refused the relay
                hostedRelayProcess = null;
                return false;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not start the relay");
                hostErrorMessage = "Hosting couldn't start on this computer. Check the relay path in Settings, then try again.";
                hostedRelayProcess = null;
                return true;
            }
        }

        private Task LaunchAsHost()
        {
            if (!showHostInfo || HostSettingsLocked) return Task.CompletedTask;
            showHostInfo = false;
            return SelectLauncherRoleAsync(SessionRole.Host, LocalHostTarget());
        }

        private void StopHostingFromModal()
        {
            if (!showHostInfo || HostSettingsLocked) return;
            StopHostedRelay();
            showHostInfo = false;
        }

        private void StopHostedRelay()
        {
            try
            {
                if (hostedRelayProcess != null && !hostedRelayProcess.HasExited)
                {
                    hostedRelayProcess.Kill();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to stop the hosted relay process");
            }
            hostedRelayProcess = null;
        }

        /// <summary>
        /// Starts the master server locally, alongside the launcher itself,
        /// so a default install has something answering MasterServerUrl
        /// instead of showing "Could not connect to Master Server!" on every
        /// launch (WO-35). Unlike the relay, this runs unconditionally at
        /// startup rather than only on Host -- the browser fetches the list
        /// immediately in OnInitializedAsync, before the player has done
        /// anything.
        ///
        /// Only when the configured URL is loopback: pointing MasterServerUrl
        /// at a friend's real address means their instance is the one meant
        /// to answer, and starting a private, empty one of our own here would
        /// just be a wasted background process that nobody's relay announces
        /// to.
        /// </summary>
        private async Task EnsureLocalMasterServerAsync()
        {
            Log.Debug("EnsureLocalMasterServerAsync: MasterServerUrl = \"{Url}\"", settings.MasterServerUrl);

            if (!Uri.TryCreate(settings.MasterServerUrl, UriKind.Absolute, out var uri) || !IsLoopbackHost(uri.Host))
            {
                Log.Debug("EnsureLocalMasterServerAsync: not a loopback URL, not starting a local instance.");
                return;
            }

            if (await IsMasterServerRespondingAsync(uri))
            {
                Log.Debug("EnsureLocalMasterServerAsync: something is already answering on port {Port}.", uri.Port);
                return;
            }

            if (hostedMasterServerProcess != null && !hostedMasterServerProcess.HasExited)
            {
                return;
            }

            string masterServerPath = ResolveAgainstLauncher(settings.MasterServerPath);
            if (!File.Exists(masterServerPath))
            {
                Log.Warning("Master server executable missing. The status bar will read \"Master: Offline\" until one is installed or Settings -> Master Server URL points elsewhere.");
                return;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = masterServerPath,
                    Arguments = $"--urls http://0.0.0.0:{uri.Port}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(masterServerPath)
                };
                hostedMasterServerProcess = Process.Start(startInfo);
                if (hostedMasterServerProcess is null)
                {
                    Log.Warning("Process.Start returned null for the master server; not retrying this launch.");
                    return;
                }
                Log.Information("Starting local master server (pid {Pid})", hostedMasterServerProcess.Id);

                // Polled rather than a single fixed delay: a self-contained
                // ASP.NET Core app's cold start (JIT, Kestrel bind) can take
                // longer than any one guessed wait, and a single check right
                // after Process.Start can race RefreshApp's first fetch --
                // exactly what this replaces, found live: the process started
                // and kept running, but RefreshApp's request landed before
                // Kestrel had actually opened the port.
                var deadline = DateTime.UtcNow.AddSeconds(8);
                var up = false;
                while (DateTime.UtcNow < deadline)
                {
                    if (hostedMasterServerProcess.HasExited)
                    {
                        // The most common real reason: two launcher instances
                        // both decided to start one (this check and
                        // Process.Start above are not atomic together), and
                        // this one lost the port to the other. That other
                        // instance's copy is a perfectly good master server,
                        // so check for it once before giving up rather than
                        // reporting a failure that is not actually happening.
                        Log.Information("This launcher's own master server process exited early (code {Code}); checking whether another instance already claimed the port.",
                            hostedMasterServerProcess.ExitCode);
                        up = await IsMasterServerRespondingAsync(uri);
                        break;
                    }

                    if (await IsMasterServerRespondingAsync(uri))
                    {
                        up = true;
                        break;
                    }

                    await Task.Delay(200);
                }

                if (up)
                {
                    Log.Information("Master server is up on port {Port}.", uri.Port);
                }
                else
                {
                    Log.Warning("Local master server did not answer on port {Port} within 8s; giving up for this launch.", uri.Port);
                    hostedMasterServerProcess = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not start the local master server");
                // WO-154: classified for the log only -- the master server is optional (the browser list stays empty).
                if (LaunchBlocks.FromStartFailure(ex, Path.GetFileName(masterServerPath), IsInstalledFile(masterServerPath)) is { } b)
                    Log.Warning("{Line} (the optional master server; nothing shown)", b.LogLine);
                hostedMasterServerProcess = null;
            }
        }

        /// <summary>Cheap liveness probe: is anything answering the master API at all, ours or someone else's.</summary>
        private static async Task<bool> IsMasterServerRespondingAsync(Uri baseUri)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
                using var response = await http.GetAsync(new Uri(baseUri, MasterApi.StatusPath));
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsLoopbackHost(string host) =>
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));

        private void StopHostedMasterServer()
        {
            try
            {
                if (hostedMasterServerProcess != null && !hostedMasterServerProcess.HasExited)
                {
                    hostedMasterServerProcess.Kill();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to stop the hosted master server process");
            }
            hostedMasterServerProcess = null;
        }

        /// <summary>
        /// Both builds name their executable KingdomCome.exe, so the filename
        /// cannot tell them apart, and neither can WHGame.dll — retail ships
        /// that one too. What actually differs is that the Modding Tools build
        /// links its engine modules as separate DLLs (45 of them beside the
        /// executable) while retail is monolithic (6, none of these).
        ///
        /// Framework.dll and CrySystem.dll are the two the plugin depends on
        /// specifically: the IAT hook rewrites WHGame.dll's import of
        /// Framework.dll's C_ModulesManager::Update, and the reflection ABI is
        /// exported from CrySystem.dll. So this tests for what is needed rather
        /// than for an install path.
        /// </summary>
        public static bool IsModdingToolsBuild(string gamePath) =>
            KcdMp.Setup.GameLocator.IsModdingToolsBuild(gamePath);   // WO-150: the one copy, shared with Setup

        /// <summary>
        /// The install root, two levels above KingdomCome.exe
        /// (&lt;root&gt;\Bin\&lt;config&gt;\KingdomCome.exe) -- where Warhorse ships
        /// steam_appid.txt for the Modding Tools build, not beside the exe.
        ///
        /// This matters because we start the game with Process.Start rather
        /// than through Steam itself, so there is no Steam-injected app-id
        /// context for the process -- SteamAPI_Init() falls back to reading
        /// steam_appid.txt from the process's *working directory*. Launching
        /// with WorkingDirectory set to the exe's own folder (the previous
        /// behavior) means that file is never found, which is consistent with
        /// what WO-31 observed: the game runs, but any save referencing DLC
        /// content is greyed out in the load list, matching a process that
        /// never established which App ID it should check DLC ownership
        /// against. See docs/WO-31-findings.md.
        ///
        /// Falls back to the exe's own directory -- the old behavior -- if
        /// steam_appid.txt cannot be found within a few levels, so an
        /// unexpected install layout degrades to what shipped before rather
        /// than breaking outright.
        /// </summary>
        public static string GameRootOf(string gamePath)
        {
            string dir = Path.GetDirectoryName(gamePath) ?? "";
            string fallback = dir;

            for (int i = 0; i < 4 && dir.Length > 0; i++)
            {
                if (File.Exists(Path.Combine(dir, "steam_appid.txt")))
                    return dir;
                dir = Path.GetDirectoryName(dir) ?? "";
            }

            return fallback;
        }

        /// <summary>
        /// WO-39, item K: where the log bundle should look for kcd.log --
        /// derived from the configured game path; empty when unconfigured
        /// (LogBundle skips what it cannot find).
        /// </summary>
        private string LogBundleGameRoot =>
            string.IsNullOrWhiteSpace(settings.GamePath) ? "" : GameRootOf(settings.GamePath);

        /// <summary>WO-39, item K: where the agent writes agent.log.</summary>
        private string LogBundleAgentDirectory =>
            Path.GetDirectoryName(ResolveAgainstLauncher(settings.AgentPath)) ?? "";

        /// <summary>
        /// WO-81: where the relay writes relay*.log, if it is running (or has
        /// ever run) from this install -- same resolution rule as
        /// LogBundleAgentDirectory, and the same "just resolve the path,
        /// AddIfPresent skips what is not there" handling for a joiner's
        /// machine, which has no local relay process at all.
        /// </summary>
        private string LogBundleRelayDirectory =>
            Path.GetDirectoryName(ResolveAgainstLauncher(settings.RelayPath)) ?? "";

        /// <summary>
        /// A relative path in settings means "next to the launcher", which is
        /// where a packaged build puts the DLL, the injector and the agent.
        /// </summary>
        private static string ResolveAgainstLauncher(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            if (!Path.IsPathRooted(path))
                path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            return Path.GetFullPath(path);
        }

        /// <summary>
        /// True once the DLL's hook target is loadable. The injector only needs
        /// a live pid, but the DLL's install() looks up WHGame.dll's import of
        /// Framework.dll's C_ModulesManager::Update and gives up if it is not
        /// there — injecting before then attaches a DLL that hooks nothing.
        ///
        /// Falls back to a plain wait if the module list cannot be read, which
        /// happens when the launcher and the game differ in bitness or the
        /// process is still initialising.
        /// </summary>
        private static async Task<bool> WaitForInjectableAsync(Process game, int timeoutSeconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(5, timeoutSeconds));

            while (DateTime.UtcNow < deadline)
            {
                if (game.HasExited) return false;

                try
                {
                    game.Refresh();
                    foreach (ProcessModule module in game.Modules)
                    {
                        if (string.Equals(module.ModuleName, "WHGame.dll", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"Could not read the game's module list yet: {ex.Message}");
                }

                await Task.Delay(500);
            }

            return !game.HasExited;
        }

        /// <summary>
        /// WO-55: a ping time proves reachability, but its absence proves
        /// nothing -- home routers (exactly where a Dynamic DNS address
        /// points) commonly drop WAN ICMP while forwarding the relay's TCP
        /// port fine. So a failed ping falls back to the operation that
        /// actually matters: opening a TCP connection to the relay port,
        /// which is what the agent will do moments later anyway.
        /// </summary>
        private async Task<bool> IsServerReachableAsync(ServerInfo server)
        {
            if (server.Ping >= 0)
            {
                return true;
            }
            return await NetService.CanConnectTcpAsync(server.Ip, server.Port);
        }


        private void ConfirmExit()
        {
            versionPollCts?.Cancel();
            hostPollCts?.Cancel();
            setupPollCts?.Cancel();   // WO-150
            StopHostedRelay();
            StopHostedMasterServer();
            Environment.Exit(0);
        }

        // Persistence
        private void LoadFavorites() { try { if (File.Exists(FavoritesFileName)) favoriteIps = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(FavoritesFileName)) ?? new(); } catch (Exception caughtFailure) { KcdMp.Wire.ProcessFaultLog.Support.ReportThrottled("launcher-favorites", caughtFailure); } }

        /// <summary>
        /// WO-154: settings.json is read key by key (LauncherSettingsStore): a value that does not
        /// read keeps its default instead of resetting every setting, and the values as read are
        /// the baseline every later save is compared with. The migrations below correct the
        /// in-memory value only -- the file keeps what the player has until the player changes it.
        /// </summary>
        private void LoadSettings()
        {
            var problems = new List<string>();
            settings = settingsStore.Load(problems);
            foreach (var p in problems) Log.Warning("settings: {Problem}", p);
        }

        /// <summary>The launcher's own corrections of known stale values (memory only, see LoadSettings).</summary>
        private static void MigrateStaleSettings(AppSettings s)
        {
            MigrateStaleMasterServerUrl(s);
            MigrateStaleMasterServerPath(s);
        }

        /// <summary>
        /// An existing settings.json predating WO-35 has the old Flask-shaped
        /// default baked in ("http://localhost:5000/servers/servers_list") --
        /// a fresh AppSettings() only supplies the new default
        /// (EnsureLocalMasterServerAsync's own logic) for a settings.json that
        /// does not exist yet. Migrated only when it is exactly that known old
        /// literal, never when it looks like something the player configured
        /// on purpose.
        /// </summary>
        private static readonly string[] KnownStaleMasterServerUrls =
        [
            "http://localhost:5000/servers/servers_list", // pre-WO-35 (Flask)
            "http://localhost:5100",                      // WO-35's first pass -- see AppModels.cs
        ];

        /// <summary>
        /// Same idea as <see cref="MigrateStaleMasterServerUrl"/>: a
        /// settings.json saved before the master server got its own
        /// MasterServer\ subfolder (see AppModels.cs and
        /// tools/Publish-Release.ps1) would otherwise keep pointing at a bare
        /// filename that no longer exists there.
        /// </summary>
        private static readonly string[] KnownStaleMasterServerPaths =
        [
            "KcdMpMasterServer.exe", // flat-merged, pre-subfolder-isolation
        ];

        private static void MigrateStaleMasterServerUrl(AppSettings s)
        {
            if (Array.IndexOf(KnownStaleMasterServerUrls, s.MasterServerUrl) >= 0)
            {
                s.MasterServerUrl = new AppSettings().MasterServerUrl;
            }
        }

        private static void MigrateStaleMasterServerPath(AppSettings s)
        {
            if (Array.IndexOf(KnownStaleMasterServerPaths, s.MasterServerPath) >= 0)
            {
                s.MasterServerPath = new AppSettings().MasterServerPath;
            }
        }

        /// <summary>The settings window's SAVE: only what the player changed is written (WO-154, Home.Wo154.cs).</summary>
        private void SaveSettings()
        {
            WriteSettings("the settings window");
            showSettings = false;
        }


        #endregion
    }
}

