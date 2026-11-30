using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DXVision;
using DXVision.GUI;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Native ZXWindow-based RTS Waiting Room UI for Archon Mode Co-op.
    /// Supports Entry view (Create Steam/Loopback room, auto-probe & join local 127.0.0.1:27099)
    /// and Room view (3-slot Archon roster with player colors & Ready state, Steam friend invite,
    /// Host single-player menu reuse for Load/New Survival/Custom Map, and Client Ready toggle).
    /// </summary>
    public static class CoopLobbyWindow
    {
        private sealed class PlayerSlotRow
        {
            public DXTextObject Background;
            public DXTextObject Swatch;
            public DXTextObject NameLabel;
            public DXTextObject RoleBadge;
            public CompactLobbyButton SwapButton;
        }

        private sealed class CompactLobbyButton : DXButton
        {
            public DXTextObject Label;
            public Color BaseBg;
            public Color HoverBg;
            public Color BaseBorder;
            public Color HoverBorder;
            public Color TextColor;
            private bool _wasIluminated;

            protected override void OnSetStyle()
            {
                base.OnSetStyle();
                if (Label == null) return;
                bool hover = Enabled && Iluminated;
                if (hover != _wasIluminated)
                {
                    _wasIluminated = hover;
                    SetDynamicText(Label, Label.Text, TextColor, hover ? HoverBorder : BaseBorder, hover ? HoverBg : BaseBg);
                }
            }
        }

        private sealed class ChaosPresetDef
        {
            public string Name;
            public int LatencyMs;
            public int JitterMs;
            public double LossRate;
        }

        private static readonly ChaosPresetDef[] ChaosPresets =
        {
            new ChaosPresetDef { Name = "轻微", LatencyMs = 40, JitterMs = 15, LossRate = 0.01 },
            new ChaosPresetDef { Name = "常规", LatencyMs = 80, JitterMs = 20, LossRate = 0.02 },
            new ChaosPresetDef { Name = "较差", LatencyMs = 140, JitterMs = 40, LossRate = 0.05 },
            new ChaosPresetDef { Name = "恶劣", LatencyMs = 220, JitterMs = 80, LossRate = 0.10 }
        };

        private static readonly Color[] SlotColors =
        {
            Color.DodgerBlue,
            Color.SpringGreen,
            Color.Orange
        };

        private static readonly Color PanelBgColor = Color.FromArgb(205, 14, 19, 24);
        private static readonly Color SlotBgActiveColor = Color.FromArgb(220, 22, 30, 38);
        private static readonly Color SlotBgEmptyColor = Color.FromArgb(150, 14, 18, 22);
        private static readonly Color BorderGoldColor = Color.FromArgb(180, 168, 134, 68);
        private static readonly Color BorderDimColor = Color.FromArgb(130, 72, 86, 98);

        private static DXGUIObject _window;
        private static bool _isClosing;
        private static bool _needsRefresh;
        private static bool _subscribed;
        private static double _lastLobbyStatusRefreshTicks = -100000.0;

        // Reopen tracking when Host closes waiting room temporarily to use singleplayer menus,
        // or when players return to Main Menu from a match.
        private static bool _reopenAfterSingleplayerMenu;
        private static double _reopenCooldownUntilTicks;
        private static double _noModalSinceTicks = -1.0;

        // Non-intrusive local loopback probe state
        private static LocalProbeResult _lastProbe = new LocalProbeResult { IsOnline = false };
        private static volatile bool _probeInFlight;
        private static double _lastProbeSentTicks = -100000.0;
        private static string _entryStatusMessage = string.Empty;

        // Top identity & shared view containers
        private static DXTextObject _identityLabel;
        private static DXTextObject _connLine1;
        private static DXTextObject _connLine2;
        private static DXObject _entryView;
        private static DXObject _roomView;

        // Entry View widgets
        private static DXButton _btnCreateSteam;
        private static DXButton _btnCreateLoopback;
        private static DXButton _btnCreateLan;
        private static DXTextObject _probeCardText;
        private static DXButton _btnJoinLoopback;
        // v0.2.13: one-click rejoin of the last LAN endpoint + its read-out line.
        private static DXButton _btnJoinLan;
        private static DXButton _btnJoinLast;
        private static DXTextObject _lastLanAddressText;
        // fork: read-only reachability check for the host's IP:port.
        private static DXButton _btnProbeLan;
        private static DXButton _btnRefreshProbe;
        private static DXTextObject _entryMessageText;

        // Room View widgets
        private static DXTextObject _rosterHeaderText;
        private static readonly PlayerSlotRow[] _slots = new PlayerSlotRow[3];
        private static DXTextObject _roomStatusBanner;
        private static DXButton _btnInviteSteam;
        private static DXButton _btnHostLoadSave;
        private static DXButton _btnHostNewSurvival;
        private static DXButton _btnHostCustomMap;
        private static DXTextObject _roomSettingsPanelBg;
        private static DXTextObject _lblGameMode;
        private static DXTextObject _lblBalancePreset;
        private static DXTextObject _lblSpawnMode;
        private static DXTextObject _lblDefeatRule;
        private static DXTextComboBox _cmbGameMode;
        private static DXTextComboBox _cmbBalancePreset;
        private static DXTextComboBox _cmbSpawnMode;
        private static DXTextComboBox _cmbDefeatRule;
        private static bool _suppressComboEvents;
        private static bool _comboThemeApplied;
        private static System.Reflection.FieldInfo _comboTextField;
        private static DXButton _btnDisbandRoom;
        private static DXTextObject _roomCodeText;
        private static DXButton _btnCopyRoomCode;
        private static DXTextObject _clientHintText;
        private static DXButton _btnClientReady;
        private static DXButton _btnLeaveRoom;

        // Local loopback network chaos simulator panel (inside Room View)
        private static DXObject _chaosPanel;
        private static DXTextObject _chaosPanelBg;
        private static DXTextObject _chaosTitleText;
        private static CompactLobbyButton _btnChaosToggle;
        private static CompactLobbyButton _btnChaosPreset;
        private static DXTextObject _chaosLatencyText;
        private static DXTextObject _chaosJitterText;
        private static DXTextObject _chaosLossText;
        private static DXTextObject _chaosClientNoteText;
        private static readonly List<CompactLobbyButton> _chaosAdjustButtons = new List<CompactLobbyButton>();

        public static bool IsOpen => _window != null && !_isClosing;

        /// <summary>Target used by the "join_lan_direct" test action (automated cross-machine verification).</summary>
        public static string TestLanTarget { get; set; } = string.Empty;

        /// <summary>Last status line shown under the lobby entry view (diagnostics / test harness).</summary>
        public static string GetStatusMessage() { return _entryStatusMessage ?? string.Empty; }

        /// <summary>Executes an equivalent button action for automated UI verification via ControlServer.</summary>
        public static bool InvokeTestAction(string action)
        {
            switch ((action ?? string.Empty).ToLowerInvariant())
            {
                case "host_loopback":
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                    return true;
                case "host_lan":
                    CoopSessionManager.StartHostSessionLan();
                    RefreshUI();
                    return true;
                case "join_lan":
                    JoinLanRoomClicked();
                    return true;
                case "join_lan_loopback":
                    // Upstream v0.2.13 test-action semantics: programmatic LAN-TCP join of the local
                    // host on the default port, no input dialog. Kept as an alias because fork's
                    // "join_lan" opens the clipboard-paste dialog (ControlServer cannot answer it).
                    CoopSessionManager.JoinSessionLan("127.0.0.1:" + LocalTcpLoopbackTransport.DefaultPort);
                    RefreshUI();
                    return true;
                case "join_lan_direct":
                    // Test hook: connect without the engine input dialog (ControlServer passes
                    // the target through _pendingLanTarget by setting it first).
                    if (!string.IsNullOrEmpty(TestLanTarget))
                    {
                        CoopSessionManager.JoinSessionLan(TestLanTarget.Trim());
                        RefreshUI();
                        return true;
                    }
                    return false;
                case "probe_lan":
                    // Test hook: same reachability check as the button, without the input dialog.
                    if (!string.IsNullOrEmpty(TestLanTarget))
                    {
                        ProbeLanHostAsync(TestLanTarget.Trim());
                        return true;
                    }
                    return false;
                case "join_loopback":
                    JoinLocalRoomClicked();
                    return true;
                case "toggle_ready":
                    ClientReadyClicked();
                    return true;
                case "leave":
                    LeaveOrDisbandClicked();
                    return true;
                case "open_load_save":
                    OpenHostSingleplayerMenu("房主正在选择存档...", GameBridge.OpenMainMenuLoadSave, rollSeed: false);
                    return true;
                case "open_new_survival":
                    OpenHostSingleplayerMenu("房主正在配置新生存地图...", GameBridge.OpenMainMenuNewSurvival, rollSeed: true);
                    return true;
                case "open_custom_map":
                    OpenHostSingleplayerMenu("房主正在选择自定义地图...", GameBridge.OpenMainMenuCustomMap, rollSeed: true);
                    return true;
                case "swap_seat_1":
                    CoopSessionManager.RequestSeatSwap(1);
                    RefreshUI();
                    return true;
                case "swap_seat_2":
                    CoopSessionManager.RequestSeatSwap(2);
                    RefreshUI();
                    return true;
                case "swap_seat_3":
                    CoopSessionManager.RequestSeatSwap(3);
                    RefreshUI();
                    return true;
                case "toggle_balance_preset":
                    CoopSessionManager.ToggleBalancePreset();
                    RefreshUI();
                    return true;
                case "toggle_game_mode":
                    CoopSessionManager.ToggleGameMode();
                    RefreshUI();
                    return true;
                case "toggle_defeat_rule":
                    CoopSessionManager.ToggleDefeatRule();
                    RefreshUI();
                    return true;
                case "toggle_spawn_mode":
                    CoopSessionManager.ToggleSpawnMode();
                    RefreshUI();
                    return true;
                case "toggle_chaos":
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                    return true;
                case "cycle_chaos_preset":
                    CycleChaosPresetClicked();
                    return true;
                case "probe_now":
                    TriggerLocalProbeIfDue(force: true);
                    RefreshUI();
                    return true;
                default:
                    return false;
            }
        }

        public static void ShowLobbyWindow()
        {
            try
            {
                EnsureSubscribed();

                if (_window != null && !_isClosing && GameBridge.IsAnyModalOpen())
                {
                    RefreshUI();
                    return;
                }

                _window = null;
                _isClosing = false;
                _reopenAfterSingleplayerMenu = false;
                _noModalSinceTicks = -1.0;
                _entryStatusMessage = string.Empty;

                var win = GameBridge.CreateZXWindow($"多人合作等候大厅 {ModInfo.Tag}", bigWindow: true);
                if (win == null)
                {
                    ModLogger.Error("[CoopLobbyWindow] CreateZXWindow returned null.");
                    return;
                }

                BuildWindowContents(win);
                _window = win;

                var closeBtn = GameBridge.AddZXWindowBottomButton(win, 2, "关闭窗口", DXKeys.Escape, -120);
                if (closeBtn != null)
                {
                    closeBtn.Activated += _ => CloseLobbyModalOnly(null);
                }

                RefreshUI();
                TriggerLocalProbeIfDue(force: true);

                GameBridge.ShowZXWindow(win, null, animType: 0);
                GameBridge.ClearWaitCursor();
                ModLogger.Info($"[CoopLobbyWindow] Opened RTS Waiting Room (Active={CoopSessionManager.IsSessionActive}, Phase={CoopSessionManager.RoomPhase}).");
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopLobbyWindow] Failed to show waiting room", ex);
            }
        }

        /// <summary>Called on Main Menu completion after boot or ReturnToMainMenu.</summary>
        public static void OnMainMenuLoadComplete()
        {
            if (CoopSessionManager.ShouldOpenLobbyOnMainMenu || CoopSessionManager.IsSessionActive)
            {
                bool shouldOpen = CoopSessionManager.ShouldOpenLobbyOnMainMenu;
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = false;
                if (shouldOpen && !GameBridge.IsAnyModalOpen() && !GameBridge.IsGameLoading())
                {
                    ShowLobbyWindow();
                }
            }
        }

        /// <summary>Called when a join attempt is rejected after returning to entry view.</summary>
        public static void NotifyEntryError(string message)
        {
            _entryStatusMessage = message ?? string.Empty;
            if (_window != null && !_isClosing)
                RefreshUI();
        }

        /// <summary>Clears stale lobby window reference when a level load resets the scene.</summary>
        internal static void ClearStaleWindowOnLevelEnter()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            _window = null;
            _isClosing = false;
        }

        /// <summary>Called from ReturnToMainMenuPrefix so no dangling modal reference remains.</summary>
        public static void ForceHideWithoutStopping()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            if (_window != null && !_isClosing)
            {
                _isClosing = true;
                var w = _window;
                _window = null;
                GameBridge.CloseZXWindow(w, () => { _isClosing = false; });
            }
        }

        /// <summary>Called globally once per frame from CoopSessionManager.OnFrameTick.</summary>
        public static void Tick()
        {
            try
            {
                if (_window != null && !_isClosing)
                {
                    if (!GameBridge.IsGameLoading() && DXGame.Current != null && DXGame.Current.CursorLocked)
                    {
                        GameBridge.ClearWaitCursor();
                    }
                    if (!CoopSessionManager.IsSessionActive)
                    {
                        TriggerLocalProbeIfDue(force: false);
                    }
                    else
                    {
                        double nowLobby = DXHelper_Environment.Ticks;
                        double refreshIntervalMs = CoopSessionManager.IsClientReceivingSnapshot ? 250.0 : 700.0;
                        if (nowLobby - _lastLobbyStatusRefreshTicks >= refreshIntervalMs || nowLobby < _lastLobbyStatusRefreshTicks)
                        {
                            _lastLobbyStatusRefreshTicks = nowLobby;
                            _needsRefresh = true;
                        }
                    }
                    if (_needsRefresh)
                    {
                        _needsRefresh = false;
                        RefreshUI();
                    }
                    return;
                }

                if (_reopenAfterSingleplayerMenu)
                {
                    if (GameBridge.IsGameLoading() || GameBridge.CurrentLevelState != null)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    double now = DXHelper_Environment.Ticks;
                    if (now < _reopenCooldownUntilTicks) return;

                    if (GameBridge.IsAnyModalOpen() || !GameBridge.IsOnMainMenu())
                    {
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    if (_noModalSinceTicks < 0.0)
                    {
                        _noModalSinceTicks = now;
                        return;
                    }

                    // Wait 950ms with no active modal (filters transition fade gaps between nested menus like SaveName InputBox -> New Survival Config).
                    if (now - _noModalSinceTicks >= 950.0)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        if (CoopSessionManager.IsSessionActive && CoopSessionManager.Transport.IsHost)
                        {
                            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                        }
                        ShowLobbyWindow();
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopLobbyWindow] Tick warning: {ex.Message}");
            }
        }

        public static void HandleSteamInviteAccepted(string lobbyId)
        {
            if (string.IsNullOrEmpty(lobbyId)) return;
            try
            {
                // Consume the pending invite ID immediately so CoopSessionManager.TryHandlePendingSteamInvite()
                // does not join the exact same lobby a second time on the next frame.
                SteamP2PTransport.ConsumePendingInviteLobbyId();
                ModLogger.Info($"[CoopLobbyWindow] Handling Steam Invite for Lobby {lobbyId}...");
                if (GameBridge.CurrentLevelState != null)
                {
                    CoopSessionManager.StopSession();
                    CoopSessionManager.JoinSession(false, lobbyId);
                    CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                    GameBridge.ReturnToMainMenu();
                    return;
                }

                CoopSessionManager.JoinSession(false, lobbyId);
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                if (GameBridge.IsOnMainMenu())
                {
                    ShowLobbyWindow();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CoopLobbyWindow] HandleSteamInviteAccepted({lobbyId}) failed", ex);
            }
        }

        private static void EnsureSubscribed()
        {
            if (_subscribed) return;
            _subscribed = true;
            CoopSessionManager.LobbyStateChanged += () => { _needsRefresh = true; };
        }

        private static void DismissOpenComboDropdowns()
        {
            try { _cmbGameMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbBalancePreset?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
        }

        private static void CloseLobbyModalOnly(Action onClosed)
        {
            DismissOpenComboDropdowns();
            if (_window == null)
            {
                onClosed?.Invoke();
                return;
            }
            if (_isClosing) return;

            _isClosing = true;
            var w = _window;
            _window = null;
            GameBridge.CloseZXWindow(w, () =>
            {
                _isClosing = false;
                onClosed?.Invoke();
            });
        }

        private static void BuildWindowContents(DXGUIObject win)
        {
            var content = GameBridge.GetZXWindowContent(win);
            if (content == null) return;

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            float cw = content.Width > 50f ? content.Width : 1020f * u;
            float ch = content.Height > 50f ? content.Height : 540f * u;
            ModLogger.Info($"[CoopLobbyWindow] Layout OContent size: {cw:F1}x{ch:F1} (Unit={u:F3})");

            // All children inside OContent use parent-relative coordinates (never AreaInPixels!).
            _identityLabel = CreateTextBox(0f, 0f, cw, 22f * u, 11f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_identityLabel);

            _connLine1 = CreateTextBox(0f, 22f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine1);

            _connLine2 = CreateTextBox(0f, 40f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine2);

            var divider = CreateSolidBox(0f, 60f * u, cw, Math.Max(1f, 2f * u), BorderGoldColor, Color.Transparent, 0f);
            content.AddObject(divider);

            float bodyY = 66f * u;
            float bodyH = ch - bodyY;
            float gap = 28f * u;
            float leftW = cw * 0.54f;
            float rightX = leftW + gap;
            float rightW = cw - rightX;

            _entryView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_entryView);

            _roomView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_roomView);

            BuildEntryView(leftW, rightX, rightW, bodyH, u);
            BuildRoomView(leftW, rightX, rightW, bodyH, u);
        }

        private static void BuildEntryView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            var leftTitle = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            leftTitle.Text = "创建合作房间（房主）";
            _entryView.AddObject(leftTitle);

            float padLeft = 10f * u;
            _btnCreateSteam = CreateNativeButton("创建 Steam 房间", padLeft, 40f * u, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: false);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = $"创建 Steam 房间失败: {ex.Message}";
                    CoopSessionManager.StopSession();
                    RefreshUI();
                    if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ControlEnabled)
                    {
                        try
                        {
                            GameBridge.ShowAlertMessageBox("无法创建 Steam 房间", ex.Message);
                        }
                        catch { }
                    }
                }
            });
            _entryView.AddObject(_btnCreateSteam);

            // Both sides dropped the v0.2.11 "Steam 房间" description block (精简大厅 UI): fork to make
            // room for its LAN button column, upstream to tighten the same column. Keep the tighter
            // fork spacing so the LAN create/join/rejoin rows below still fit inside bodyH.
            float secondBtnY = 40f * u + _btnCreateSteam.Height + 12f * u;
            _btnCreateLoopback = CreateNativeButton("创建本地测试房间", padLeft, secondBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = $"端口 27099 启动失败（可能已有房主在运行）: {ex.Message}";
                    CoopSessionManager.StopSession();
                    RefreshUI();
                }
            });
            _entryView.AddObject(_btnCreateLoopback);

            // LAN / frp TCP room (same wire protocol, host listens on 0.0.0.0 / ::).
            // v0.2.13 compact left column + fork firewall prompt: CreateLanRoomClicked asks for the
            // listen port (remembers it via LanEndpointStore) then opens the dual-stack listener and
            // offers the Windows Firewall rule, because a blocked inbound port looks exactly like
            // "host offline" to the teammate.
            float hostLanBtnY = secondBtnY + _btnCreateLoopback.Height + 12f * u;
            _btnCreateLan = CreateNativeButton("创建局域网房间", padLeft, hostLanBtnY, 20, CreateLanRoomClicked);
            _entryView.AddObject(_btnCreateLan);

            // Right column: Probe & Join
            var rightTitle = CreateTextBox(rightX, 0f, rightW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightTitle.Text = "加入已有房间（客机）";
            _entryView.AddObject(rightTitle);

            _probeCardText = CreateTextBox(rightX, 40f * u, rightW, 96f * u, 10.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1.5f);
            _entryView.AddObject(_probeCardText);

            float joinBtnY = _probeCardText.Y + _probeCardText.Height + 14f * u;
            _btnJoinLoopback = CreateNativeButton("加入本地房间", rightX, joinBtnY, -30, JoinLocalRoomClicked);
            _entryView.AddObject(_btnJoinLoopback);

            float lanBtnY = joinBtnY + _btnJoinLoopback.Height + 10f * u;
            _btnJoinLan = CreateNativeButton("加入局域网房间…", rightX, lanBtnY, -10, JoinLanRoomClicked);
            _entryView.AddObject(_btnJoinLan);

            // Read-only reachability check: lets the player prove, before joining, whether the
            // host's IP:port is actually reachable from this machine.
            float probeLanBtnY = lanBtnY + _btnJoinLan.Height + 10f * u;
            _btnProbeLan = CreateNativeButton("测试局域网房主连通性", rightX, probeLanBtnY, 0, ProbeLanHostClicked, smallFont: true);
            _entryView.AddObject(_btnProbeLan);

            // v0.2.13: "加入上次" reuses the endpoint cached by Core/LanEndpointStore.cs. Placed on the
            // client column (fork moved the join button there) right under the connectivity probe.
            float joinLastY = probeLanBtnY + _btnProbeLan.Height + 10f * u;
            _btnJoinLast = CreateNativeButton("加入上次", rightX, joinLastY, 0, JoinLastLanRoomClicked, smallFont: true);
            _entryView.AddObject(_btnJoinLast);

            // v0.2.13 reads "上次地址" on the same row as [加入上次]; fork's client column is narrower
            // than upstream's host column, so anchor it right of the button and clamp the width.
            float lastTextX = rightX + Math.Max(118f * u, _btnJoinLast.Width + 8f * u);
            float lastTextW = rightX + rightW - lastTextX;
            if (lastTextW < 120f * u) lastTextW = 120f * u;
            _lastLanAddressText = CreateTextBox(lastTextX, joinLastY, lastTextW, _btnJoinLast.Height,
                9f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_lastLanAddressText);

            float refreshBtnY = joinLastY + _btnJoinLast.Height + 26f * u;
            _btnRefreshProbe = CreateNativeButton("刷新本地探测", rightX, refreshBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                TriggerLocalProbeIfDue(force: true);
                RefreshUI();
            }, smallFont: true);
            _entryView.AddObject(_btnRefreshProbe);

            // v0.2.13 trimmed the base "Steam 好友联机" hint block (移除提示块 → 精简) to make room for
            // the LAN rows; fork had dropped it outright for the same reason. Keep the upstream
            // trimmed version — it still fits above the status line at bodyH - 32.
            float tipY = refreshBtnY + _btnRefreshProbe.Height + 14f * u;
            var joinTip = CreateTextBox(rightX, tipY, rightW, 46f * u, 10f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            joinTip.Text = "  Steam 好友联机：\n  接受邀请后自动进入等候房间。";
            _entryView.AddObject(joinTip);

            _entryMessageText = CreateTextBox(0f, bodyH - 32f * u, rightX + rightW, 28f * u,
                10.5f * u, FontStyle.Bold, Color.OrangeRed, ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_entryMessageText);
        }

        private static void BuildRoomView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            _rosterHeaderText = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _roomView.AddObject(_rosterHeaderText);

            float slotY = 34f * u;
            float slotH = 50f * u;
            float slotGap = 8f * u;

            for (int i = 0; i < 3; i++)
            {
                float y = slotY + i * (slotH + slotGap);
                var bg = CreateSolidBox(0f, y, leftW, slotH, SlotBgEmptyColor, BorderDimColor, 1.5f);
                _roomView.AddObject(bg);

                // Child coordinates are relative to bg so swatches/labels render in front of slot card bg.
                var swatch = CreateSolidBox(2f * u, 2f * u, 8f * u, slotH - 4f * u, SlotColors[i], Color.Transparent, 0f);
                bg.AddObject(swatch);

                var nameLbl = CreateTextBox(18f * u, 0f, leftW - 196f * u, slotH, 11.5f * u, FontStyle.Bold, Color.WhiteSmoke,
                    ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(nameLbl);

                var badgeLbl = CreateTextBox(leftW - 174f * u, 0f, 92f * u, slotH, 10.5f * u, FontStyle.Bold, Color.Gray,
                    ContentAlignment.MiddleRight, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(badgeLbl);

                byte targetSlot = (byte)(i + 1);
                var swapBtn = CreateCompactButton(
                    "移至此",
                    leftW - 76f * u,
                    6f * u,
                    68f * u,
                    slotH - 12f * u,
                    9.5f * u,
                    Color.FromArgb(225, 28, 42, 58),
                    BorderDimColor,
                    Color.WhiteSmoke,
                    () => CoopSessionManager.RequestSeatSwap(targetSlot));
                bg.AddObject(swapBtn);

                _slots[i] = new PlayerSlotRow
                {
                    Background = bg,
                    Swatch = swatch,
                    NameLabel = nameLbl,
                    RoleBadge = badgeLbl,
                    SwapButton = swapBtn
                };
            }

            float bannerY = slotY + 3f * slotH + 2f * slotGap + 8f * u;
            float bannerH = 52f * u;
            _roomStatusBanner = CreateTextBox(0f, bannerY, leftW, bannerH,
                10.5f * u, FontStyle.Bold, Color.Gold, ContentAlignment.MiddleCenter, PanelBgColor, BorderGoldColor, 1.5f);
            _roomView.AddObject(_roomStatusBanner);

            BuildLocalChaosPanel(leftW, bannerY + bannerH + 8f * u, bodyH, u);

            // Right column: Host & Client actions using native ZXButtonSteam + native ZXComboBox selectors
            _comboThemeApplied = false;
            var rightHeader = CreateTextBox(rightX, 0f, rightW, 22f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightHeader.Text = "房间操作";
            _roomView.AddObject(rightHeader);

            float ry = 22f * u;
            float gapY = -2f * u;

            _btnInviteSteam = CreateNativeButton("邀请 Steam 好友", rightX, ry, 0, InviteSteamClicked);
            _roomView.AddObject(_btnInviteSteam);

            ry += _btnInviteSteam.Height + gapY;
            _btnHostLoadSave = CreateNativeButton("从存档加载...", rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu("房主正在选择存档...", GameBridge.OpenMainMenuLoadSave, rollSeed: false);
            });
            _roomView.AddObject(_btnHostLoadSave);

            ry += _btnHostLoadSave.Height + gapY;
            _btnHostNewSurvival = CreateNativeButton("新建生存游戏...", rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu("房主正在配置新生存地图...", GameBridge.OpenMainMenuNewSurvival, rollSeed: true);
            });
            _roomView.AddObject(_btnHostNewSurvival);

            ry += _btnHostNewSurvival.Height + gapY;
            _btnHostCustomMap = CreateNativeButton("自定义地图...", rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu("房主正在选择自定义地图...", GameBridge.OpenMainMenuCustomMap, rollSeed: true);
            });
            _roomView.AddObject(_btnHostCustomMap);

            float leaveY = bodyH - _btnInviteSteam.Height + 2f * u;
            float settingsPadX = 8f * u;
            float colGap = 10f * u;
            float colW = (rightW - settingsPadX * 2f - colGap) * 0.5f;
            float col1X = rightX + settingsPadX;
            float col2X = col1X + colW + colGap;

            float lblH = 14f * u;
            float cmbH = 22f * u;
            float settingsTop = ry + _btnHostCustomMap.Height + 2f * u;
            float row1LblY = settingsTop + 5f * u;
            float row1CmbY = row1LblY + lblH + 2f * u;
            float row2LblY = row1CmbY + cmbH + 5f * u;
            float row2CmbY = row2LblY + lblH + 2f * u;
            float settingsH = (row2CmbY + cmbH + 6f * u) - settingsTop;

            _roomSettingsPanelBg = CreateSolidBox(rightX, settingsTop, rightW, settingsH, PanelBgColor, BorderGoldColor, 1f);
            _roomSettingsPanelBg.Z = -10;
            _roomView.AddObject(_roomSettingsPanelBg);

            _lblGameMode = CreateTextBox(col1X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblGameMode.Text = "合作模式";
            _lblGameMode.Z = 5;
            _roomView.AddObject(_lblGameMode);

            _cmbGameMode = CreateNativeComboBox(
                new List<string> { "执政官共控", "独立基地 (M4)" },
                CoopSessionManager.GameMode == CoopGameMode.MultiFaction ? 1 : 0,
                col1X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetGameMode(idx == 1 ? CoopGameMode.MultiFaction : CoopGameMode.Archon);
                    RefreshUI();
                });
            _cmbGameMode.Z = 10;
            _roomView.AddObject(_cmbGameMode);

            _lblBalancePreset = CreateTextBox(col2X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblBalancePreset.Text = "新局预设";
            _lblBalancePreset.Z = 5;
            _roomView.AddObject(_lblBalancePreset);

            _cmbBalancePreset = CreateNativeComboBox(
                new List<string> { "联机均衡", "原版纯净" },
                CoopSessionManager.BalancePreset == CoopBalancePreset.Balanced ? 0 : 1,
                col2X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetBalancePreset(idx == 0 ? CoopBalancePreset.Balanced : CoopBalancePreset.Vanilla);
                    RefreshUI();
                });
            _cmbBalancePreset.Z = 10;
            _roomView.AddObject(_cmbBalancePreset);

            _lblSpawnMode = CreateTextBox(col1X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightCyan,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblSpawnMode.Text = "出生布局";
            _lblSpawnMode.Z = 5;
            _roomView.AddObject(_lblSpawnMode);

            _cmbSpawnMode = CreateNativeComboBox(
                new List<string> { "分离分城 (对称)", "聚集联城 (并网)" },
                CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0,
                col1X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetSpawnMode(idx == 1 ? MultiFactionSpawnMode.Clustered : MultiFactionSpawnMode.Separated);
                    RefreshUI();
                });
            _cmbSpawnMode.Z = 10;
            _roomView.AddObject(_cmbSpawnMode);

            _lblDefeatRule = CreateTextBox(col2X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightSkyBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblDefeatRule.Text = "败北规则";
            _lblDefeatRule.Z = 5;
            _roomView.AddObject(_lblDefeatRule);

            _cmbDefeatRule = CreateNativeComboBox(
                new List<string> { "流亡交接 (全灭败)", "一损俱损 (单灭败)" },
                CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0,
                col2X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetDefeatRule(idx == 1 ? MultiFactionDefeatRule.AnyBaseLost : MultiFactionDefeatRule.AllBasesLost);
                    RefreshUI();
                });
            _cmbDefeatRule.Z = 10;
            _roomView.AddObject(_cmbDefeatRule);

            // LAN branch: room code readout + clipboard button, placed under the settings panel.
            float roomCodeY = settingsTop + settingsH + 8f * u;
            _roomCodeText = CreateTextBox(rightX, roomCodeY, rightW, 40f * u, 11f * u, FontStyle.Bold,
                Color.LightSkyBlue, ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1.5f);
            _roomView.AddObject(_roomCodeText);

            _btnCopyRoomCode = CreateNativeButton("复制房间码", rightX, roomCodeY + _roomCodeText.Height + 4f * u,
                30, CopyRoomCodeClicked, smallFont: true);
            _roomView.AddObject(_btnCopyRoomCode);

            _btnDisbandRoom = CreateNativeButton("解散房间", rightX, leaveY, -120, LeaveOrDisbandClicked);
            _roomView.AddObject(_btnDisbandRoom);

            // Client controls share the right column when !IsHost
            _btnClientReady = CreateNativeButton("进入准备状态", rightX, 40f * u, -30, ClientReadyClicked);
            _roomView.AddObject(_btnClientReady);

            float hintY = 40f * u + _btnClientReady.Height + 16f * u;
            _clientHintText = CreateTextBox(rightX, hintY, rightW, 170f * u, 10.5f * u, FontStyle.Regular, Color.LightGray,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            _roomView.AddObject(_clientHintText);

            _btnLeaveRoom = CreateNativeButton("退出房间", rightX, leaveY, -120, LeaveOrDisbandClicked);
            _roomView.AddObject(_btnLeaveRoom);
        }

        private static void BuildLocalChaosPanel(float leftW, float panelY, float bodyH, float u)
        {
            _chaosAdjustButtons.Clear();
            float chaosH = Math.Max(112f * u, bodyH - panelY - 4f * u);
            _chaosPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = chaosH
            };
            _roomView.AddObject(_chaosPanel);

            _chaosPanelBg = CreateSolidBox(0f, 0f, leftW, chaosH, PanelBgColor, BorderDimColor, 1.5f);
            _chaosPanel.AddObject(_chaosPanelBg);

            _chaosTitleText = CreateTextBox(10f * u, 7f * u, 192f * u, 24f * u, 10f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosTitleText.Text = "网络波动模拟 (本地测试)";
            _chaosPanelBg.AddObject(_chaosTitleText);

            _btnChaosToggle = CreateCompactButton("模拟: 已关闭", 206f * u, 7f * u, 90f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 32, 38, 46), BorderDimColor, Color.Silver, () =>
                {
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                });
            _chaosPanelBg.AddObject(_btnChaosToggle);

            float presetX = 301f * u;
            _btnChaosPreset = CreateCompactButton("预设: 常规", presetX, 7f * u, leftW - presetX - 9f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 26, 36, 48), BorderGoldColor, Color.Khaki, CycleChaosPresetClicked);
            _chaosPanelBg.AddObject(_btnChaosPreset);

            float row1Y = 36f * u;
            float row2Y = 63f * u;
            float row3Y = 90f * u;
            float labelW = 190f * u;
            float rowH = 23f * u;

            _chaosLatencyText = CreateTextBox(12f * u, row1Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLatencyText);

            _chaosJitterText = CreateTextBox(12f * u, row2Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosJitterText);

            _chaosLossText = CreateTextBox(12f * u, row3Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLossText);

            float btnStartX = 206f * u;
            float btnW = 44f * u;
            float btnGap = 4f * u;
            float btnH = 22f * u;

            AddChaosStepRow(row1Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-50", -50), ("-10", -10), ("+10", 10), ("+50", 50) },
                delta => AdjustChaosLatency(delta));

            AddChaosStepRow(row2Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-20", -20), ("-5", -5), ("+5", 5), ("+20", 20) },
                delta => AdjustChaosJitter(delta));

            AddChaosStepRow(row3Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-5%", -5), ("-1%", -1), ("+1%", 1), ("+5%", 5) },
                delta => AdjustChaosLossPercent(delta));

            _chaosClientNoteText = CreateTextBox(btnStartX, row1Y, leftW - btnStartX - 10f * u, row3Y + rowH - row1Y,
                9.5f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleLeft,
                Color.FromArgb(180, 18, 25, 32), BorderDimColor, 1f);
            _chaosPanelBg.AddObject(_chaosClientNoteText);
        }

        private static void AddChaosStepRow(
            float y, float startX, float w, float gap, float h, float u,
            (string Text, int Delta)[] steps, Action<int> onDelta)
        {
            Color bg = Color.FromArgb(230, 28, 36, 44);
            Color border = Color.FromArgb(180, 110, 130, 150);
            for (int i = 0; i < steps.Length; i++)
            {
                int d = steps[i].Delta;
                var b = CreateCompactButton(steps[i].Text, startX + i * (w + gap), y, w, h, 9f * u,
                    bg, border, Color.WhiteSmoke, () => onDelta(d));
                _chaosAdjustButtons.Add(b);
                _chaosPanelBg.AddObject(b);
            }
        }

        private static void RefreshUI()
        {
            if (_window == null || _isClosing) return;

            bool inSession = CoopSessionManager.IsSessionActive;
            RefreshHeaderAndConnections(inSession);

            _entryView.Visible = !inSession;
            _roomView.Visible = inSession;

            if (!inSession)
            {
                RefreshEntryView();
            }
            else
            {
                RefreshRoomView();
            }
        }

        private static void RefreshEntryView()
        {
            LanEndpointStore.EnsureLoaded();
            GameBridge.SetZXButtonSteamText(_btnCreateSteam, "创建 Steam 房间");
            GameBridge.SetZXButtonSteamText(_btnCreateLoopback, "创建本地测试房间");
            GameBridge.SetZXButtonSteamText(_btnCreateLan, "创建局域网房间");
            // fork keeps the trailing ellipsis (the button opens an IP input dialog).
            GameBridge.SetZXButtonSteamText(_btnJoinLan, "加入局域网房间…");
            GameBridge.SetZXButtonSteamText(_btnJoinLast, "加入上次");

            string lastAddress = LanEndpointStore.LastJoinAddress;
            bool hasLastAddress = !string.IsNullOrWhiteSpace(lastAddress);
            if (_btnJoinLast != null)
                _btnJoinLast.Enabled = hasLastAddress;
            SetDynamicText(_lastLanAddressText,
                hasLastAddress ? $"上次地址: {lastAddress}" : "上次地址: 无",
                textColor: hasLastAddress ? Color.LightGreen : Color.Silver);

            var probe = _lastProbe;
            if (probe != null && probe.IsOnline)
            {
                bool joinable = probe.PlayerCount < probe.MaxPlayers;
                string phaseLabel = DescribePhase((LobbyRoomPhase)probe.RoomPhase);
                SetDynamicText(
                    _probeCardText,
                    $"  检测到本地房主 (127.0.0.1:27099)\n" +
                    $"  房主: {probe.HostName}   |   人数: {probe.PlayerCount} / {probe.MaxPlayers}\n" +
                    $"  状态: {phaseLabel}",
                    textColor: joinable ? Color.LightGreen : Color.Orange,
                    borderColor: joinable ? Color.SpringGreen : Color.OrangeRed);
                _btnJoinLoopback.Enabled = joinable;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback, joinable ? "加入本地房间" : "本地房间已满");
                GameBridge.SetZXButtonSteamHue(_btnJoinLoopback, joinable ? -30 : 0);
            }
            else
            {
                SetDynamicText(
                    _probeCardText,
                    "  未检测到本地房主 (127.0.0.1:27099)\n" +
                    "  请先在另一窗口点击 [创建本地测试房间]，\n" +
                    "  或等待 1.5 秒自动探测。",
                    textColor: Color.Silver,
                    borderColor: BorderDimColor);
                _btnJoinLoopback.Enabled = false;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback, "暂未检测到主机");
                GameBridge.SetZXButtonSteamHue(_btnJoinLoopback, 0);
            }

            SetDynamicText(_entryMessageText, _entryStatusMessage ?? string.Empty);
        }

        private static void RefreshRoomView()
        {
            bool isHost = CoopSessionManager.Transport.IsHost;
            byte localId = CoopSessionManager.Transport.LocalPlayerId;
            var peers = CoopSessionManager.GetEffectivePeers();

            bool isMultiFaction = CoopSessionManager.GameMode == CoopGameMode.MultiFaction;
            string modeTitle = isMultiFaction ? "独立基地合作 (M4)" : "执政官共控模式";
            SetDynamicText(_rosterHeaderText, $"房间成员 ({peers.Count} / 3) — {modeTitle}");

            byte localSlot = CoopSessionManager.GetFactionSlotForTransportId(localId);
            bool canSwapSeat = CoopSessionManager.IsSessionActive
                && !CoopSessionManager.IsInSyncedLevel
                && CoopSessionManager.RoomPhase == LobbyRoomPhase.InLobby
                && localId != 0;

            for (int i = 0; i < 3; i++)
            {
                byte slotFactionId = (byte)(i + 1);
                PeerInfo match = null;
                foreach (var p in peers)
                {
                    if (p != null && p.EffectiveFactionSlot == slotFactionId) { match = p; break; }
                }

                var row = _slots[i];
                if (match != null)
                {
                    bool isMe = match.PlayerId == localId;
                    bool isSlotHost = match.PlayerId == 1;
                    SetSolidBoxColors(row.Background, SlotBgActiveColor, isMe ? SlotColors[i] : BorderGoldColor);
                    SetSolidBoxColors(row.Swatch, SlotColors[i], Color.Transparent);

                    SetDynamicText(row.NameLabel, $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (我)" : "")}",
                        textColor: Color.WhiteSmoke);

                    if (isSlotHost)
                    {
                        SetDynamicText(row.RoleBadge, "★ 房主", textColor: Color.Gold);
                    }
                    else if (match.IsReady)
                    {
                        SetDynamicText(row.RoleBadge, "✓ 已准备", textColor: Color.SpringGreen);
                    }
                    else
                    {
                        SetDynamicText(row.RoleBadge, "○ 未准备", textColor: Color.Orange);
                    }

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && !isMe;
                        if (row.SwapButton.Visible)
                        {
                            SetCompactButtonStyle(
                                row.SwapButton,
                                "互换",
                                Color.FromArgb(225, 28, 42, 58),
                                Color.FromArgb(240, 46, 72, 100),
                                BorderGoldColor,
                                Color.Gold,
                                Color.WhiteSmoke);
                        }
                    }
                }
                else
                {
                    SetSolidBoxColors(row.Background, SlotBgEmptyColor, BorderDimColor);
                    SetSolidBoxColors(row.Swatch, Color.FromArgb(90, SlotColors[i]), Color.Transparent);

                    SetDynamicText(row.NameLabel, $"P{slotFactionId} · 空位（等待玩家加入）",
                        textColor: Color.DimGray);
                    SetDynamicText(row.RoleBadge, "空位", textColor: Color.DimGray);

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && slotFactionId != localSlot;
                        if (row.SwapButton.Visible)
                        {
                            SetCompactButtonStyle(
                                row.SwapButton,
                                "移至此",
                                Color.FromArgb(225, 28, 42, 58),
                                Color.FromArgb(240, 46, 72, 100),
                                BorderDimColor,
                                Color.Gold,
                                Color.LightGray);
                        }
                    }
                }
            }

            UpdateRoomBanner(isHost, peers.Count);

            _btnInviteSteam.Visible = isHost;
            _btnHostLoadSave.Visible = isHost;
            _btnHostNewSurvival.Visible = isHost;
            _btnHostCustomMap.Visible = isHost;
            _roomCodeText.Visible = isHost;
            _btnCopyRoomCode.Visible = isHost;
            if (_roomSettingsPanelBg != null) _roomSettingsPanelBg.Visible = isHost;
            if (_lblGameMode != null) _lblGameMode.Visible = isHost;
            if (_cmbGameMode != null) _cmbGameMode.Visible = isHost;
            if (_lblBalancePreset != null) _lblBalancePreset.Visible = isHost;
            if (_cmbBalancePreset != null) _cmbBalancePreset.Visible = isHost;
            if (_lblSpawnMode != null) _lblSpawnMode.Visible = isHost && isMultiFaction;
            if (_cmbSpawnMode != null) _cmbSpawnMode.Visible = isHost && isMultiFaction;
            if (_lblDefeatRule != null) _lblDefeatRule.Visible = isHost && isMultiFaction;
            if (_cmbDefeatRule != null) _cmbDefeatRule.Visible = isHost && isMultiFaction;
            if (!isHost || !isMultiFaction)
            {
                try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
            }
            if (!isHost) DismissOpenComboDropdowns();
            _btnDisbandRoom.Visible = isHost;

            _btnClientReady.Visible = !isHost;
            _clientHintText.Visible = !isHost;
            _btnLeaveRoom.Visible = !isHost;

            bool isBalanced = CoopSessionManager.BalancePreset == CoopBalancePreset.Balanced;
            string presetDesc = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);

            if (isHost)
            {
                var unwrapped = CoopSessionManager.UnwrapTransport();
                bool isSteam = unwrapped is SteamP2PTransport;
                var steamTrans = unwrapped as SteamP2PTransport;
                bool lobbyValid = steamTrans != null && steamTrans.CurrentLobbyId.IsValid();
                string lobbyErr = steamTrans?.LobbyError;
                if (string.IsNullOrEmpty(lobbyErr))
                    lobbyErr = CoopSessionManager.SteamLobbyError;
                bool hasLobbyErr = isSteam && !lobbyValid && !string.IsNullOrEmpty(lobbyErr);
                _btnInviteSteam.Enabled = isSteam && (lobbyValid || hasLobbyErr);
                GameBridge.SetZXButtonSteamText(_btnInviteSteam,
                    hasLobbyErr
                        ? "大厅创建失败"
                        : ((isSteam && !lobbyValid) ? "正在创建大厅..." : "邀请 Steam 好友"));
                GameBridge.SetZXButtonSteamHue(_btnInviteSteam, hasLobbyErr ? 140 : 0);

                bool canStart = CoopSessionManager.CanHostStartGame;
                bool hasSaves = GameBridge.HasAnySaveGames();

                _btnHostLoadSave.Enabled = canStart && hasSaves;
                _btnHostNewSurvival.Enabled = canStart;
                _btnHostCustomMap.Enabled = canStart;

                GameBridge.SetZXButtonSteamHue(_btnHostLoadSave, (canStart && hasSaves) ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostNewSurvival, canStart ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostCustomMap, canStart ? -30 : 0);
                // fork: host-side always-visible room code (host:port, VPN/Radmin adapter first).
                // v0.2.13 note: the port now comes from the live transport's ListenPort, so a host
                // that picked a custom port shares the code its listener is actually on.
                string roomCodeLine = $"房间码: {BuildRoomCode()}";
                if (CoopSessionManager.IsLanSession)
                {
                    string fw = LocalTcpLoopbackTransport.FirewallStatus;
                    if (!string.IsNullOrEmpty(fw) && fw != "未检测")
                        roomCodeLine += $"  |  防火墙: {fw}";
                }
                SetDynamicText(_roomCodeText, roomCodeLine, textColor: Color.LightSkyBlue);

                EnsureComboBoxThemeApplied();
                _suppressComboEvents = true;
                try
                {
                    if (_cmbGameMode != null)
                    {
                        int desired = isMultiFaction ? 1 : 0;
                        if (_cmbGameMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbGameMode);
                            _cmbGameMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbBalancePreset != null)
                    {
                        int desired = isBalanced ? 0 : 1;
                        if (_cmbBalancePreset.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbBalancePreset);
                            _cmbBalancePreset.SelectedIndex = desired;
                        }
                    }
                    if (_cmbSpawnMode != null)
                    {
                        int desired = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0;
                        if (_cmbSpawnMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbSpawnMode);
                            _cmbSpawnMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbDefeatRule != null)
                    {
                        int desired = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0;
                        if (_cmbDefeatRule.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbDefeatRule);
                            _cmbDefeatRule.SelectedIndex = desired;
                        }
                    }
                }
                finally
                {
                    _suppressComboEvents = false;
                }
            }
            else
            {
                var localPeer = CoopSessionManager.LocalPeer;
                bool ready = localPeer != null && localPeer.IsReady;
                bool joined = CoopSessionManager.Transport.LocalPlayerId != 0;
                _btnClientReady.Enabled = joined;
                GameBridge.SetZXButtonSteamText(_btnClientReady,
                    !joined ? "正在连接房主..." : (ready ? "取消准备" : "进入准备状态"));
                GameBridge.SetZXButtonSteamHue(_btnClientReady, ready ? 0 : -30);
                string defeatDesc = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? "一损俱损 (任意基地沦陷即败)"
                    : "流亡交接 (全员基地沦陷才败)";
                string spawnDesc = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? "聚集联城 (18~24格并网)"
                    : "分离分城 (85~105格对称)";
                string modeDesc = isMultiFaction
                    ? $"\n  合作模式: 独立基地 (M4)\n  出生布局: {spawnDesc}\n  败北规则: {defeatDesc}"
                    : "\n  合作模式: 执政官共控";

                SetDynamicText(_clientHintText, (CoopSessionManager.RoomPhase == LobbyRoomPhase.InGame
                    ? "  房主当前正在对局中，\n  等待房主返回大厅或同步重连。"
                    : "  点击上方按钮切换准备状态。\n  全员准备后房主即可选图或读档，\n  加载完毕后将自动同步并开始。")
                    + $"{modeDesc}\n  新生存预设: {presetDesc}");
            }

            RefreshLocalChaosPanel(isHost);
        }

        private static void RefreshLocalChaosPanel(bool isHost)
        {
            if (_chaosPanel == null) return;
            bool isLocal = CoopSessionManager.IsLocalLoopbackSession;
            _chaosPanel.Visible = isLocal;
            if (!isLocal) return;

            bool enabled = CoopSessionManager.LocalChaosEnabled;
            int lat = CoopSessionManager.LocalChaosLatencyMs;
            int jit = CoopSessionManager.LocalChaosJitterMs;
            double loss = CoopSessionManager.LocalChaosLossRate;
            bool lockedByEnv = CoopSessionManager.IsLocalChaosLockedByEnv;
            bool canEdit = isHost && !lockedByEnv;

            SetSolidBoxColors(_chaosPanelBg, PanelBgColor, enabled ? Color.Orange : BorderDimColor);
            SetDynamicText(_chaosTitleText,
                enabled ? "网络波动模拟 (模拟中)" : "网络波动模拟 (本地测试)",
                textColor: enabled ? Color.Orange : Color.Gold);

            int estRtt = lat * 2 + jit;
            SetDynamicText(_chaosLatencyText, $"单向延迟: {lat} ms (RTT~{estRtt}ms)",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosJitterText, $"随机抖动: 0~{jit} ms",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosLossText, $"随机丢包: {loss * 100.0:0.#} %",
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);

            _btnChaosToggle.Visible = canEdit;
            _btnChaosPreset.Visible = canEdit;
            foreach (var b in _chaosAdjustButtons)
            {
                b.Visible = canEdit;
            }

            if (canEdit)
            {
                _chaosClientNoteText.Visible = false;
                if (enabled)
                {
                    SetCompactButtonStyle(_btnChaosToggle, "模拟: 已开启",
                        Color.FromArgb(220, 140, 74, 18), Color.FromArgb(240, 178, 96, 26),
                        Color.Orange, Color.Gold, Color.White);
                }
                else
                {
                    SetCompactButtonStyle(_btnChaosToggle, "模拟: 已关闭",
                        Color.FromArgb(220, 34, 42, 50), Color.FromArgb(235, 50, 62, 74),
                        BorderDimColor, Color.Silver, Color.Silver);
                }

                string presetName = DetectChaosPresetName(lat, jit, loss);
                SetCompactButtonStyle(_btnChaosPreset, $"预设: {presetName}",
                    Color.FromArgb(220, 26, 40, 54), Color.FromArgb(240, 38, 58, 78),
                    BorderGoldColor, Color.Gold, Color.Khaki);
            }
            else
            {
                _chaosClientNoteText.Visible = true;
                string note = lockedByEnv
                    ? "  已由环境变量 TABCOOP_CHAOS\n  锁定参数，界面不可修改。"
                    : (enabled
                        ? "  当前已开启（由房主同步）\n  双向均已应用相同延迟/丢包，\n  顶部状态栏可查看实时 RTT。"
                        : "  当前未开启（由房主同步）\n  房主可在左侧实时开启并调参。");
                SetDynamicText(_chaosClientNoteText, note,
                    textColor: enabled ? Color.Orange : Color.LightSteelBlue,
                    borderColor: enabled ? Color.Orange : BorderDimColor);
            }
        }

        private static string DetectChaosPresetName(int lat, int jit, double loss)
        {
            foreach (var p in ChaosPresets)
            {
                if (p.LatencyMs == lat && p.JitterMs == jit && Math.Abs(p.LossRate - loss) < 0.0005)
                    return p.Name;
            }
            return "自定义";
        }

        private static void CycleChaosPresetClicked()
        {
            if (!CoopSessionManager.IsLocalLoopbackSession || !CoopSessionManager.Transport.IsHost || CoopSessionManager.IsLocalChaosLockedByEnv)
                return;

            int curIdx = -1;
            for (int i = 0; i < ChaosPresets.Length; i++)
            {
                var p = ChaosPresets[i];
                if (p.LatencyMs == CoopSessionManager.LocalChaosLatencyMs
                    && p.JitterMs == CoopSessionManager.LocalChaosJitterMs
                    && Math.Abs(p.LossRate - CoopSessionManager.LocalChaosLossRate) < 0.0005)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + 1) % ChaosPresets.Length;
            var next = ChaosPresets[nextIdx];
            CoopSessionManager.SetLocalChaosSettings(true, next.LatencyMs, next.JitterMs, next.LossRate);
            RefreshUI();
        }

        private static void AdjustChaosLatency(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs + deltaMs,
                CoopSessionManager.LocalChaosJitterMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosJitter(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs + deltaMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosLossPercent(int deltaPct)
        {
            double nextLoss = CoopSessionManager.LocalChaosLossRate + deltaPct / 100.0;
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs,
                nextLoss);
            RefreshUI();
        }

        private static void UpdateRoomBanner(bool isHost, int peerCount)
        {
            if (CoopSessionManager.HasVersionMismatch)
            {
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.VersionMismatchSummary}\n请双方更新至完全一致的 Mod 版本后再开始游戏",
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (!string.IsNullOrEmpty(CoopSessionManager.SteamLobbyError))
            {
                string hintLine = isHost
                    ? "请点击右侧 [大厅创建失败] 查看排查建议，或解散房间重试"
                    : "请确认 Steam 在线状态与网络连接正常，或退出后重新接受邀请";
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.SteamLobbyError}\n{hintLine}",
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (isHost)
            {
                if (!CoopSessionManager.HasJoinedClient)
                {
                    SetDynamicText(_roomStatusBanner,
                        "等待至少 1 名客机加入房间后，方可开启或读取游戏",
                        textColor: Color.Orange, borderColor: Color.Orange);
                }
                else if (!CoopSessionManager.AreAllClientsReady)
                {
                    SetDynamicText(_roomStatusBanner,
                        $"已有 {peerCount} 名玩家在房间，等待所有客机进入准备状态...",
                        textColor: Color.Gold, borderColor: Color.Goldenrod);
                }
                else
                {
                    string presetLabel = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
                    SetDynamicText(_roomStatusBanner,
                        $"全员已准备就绪！请在右侧开启游戏\n新生存预设: {presetLabel}",
                        textColor: Color.SpringGreen, borderColor: Color.SpringGreen);
                }
                return;
            }

            if (CoopSessionManager.Transport.LocalPlayerId == 0)
            {
                SetDynamicText(_roomStatusBanner,
                    "正在与房主建立联机握手...",
                    textColor: Color.Gold, borderColor: Color.Goldenrod);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
            {
                SetDynamicText(_roomStatusBanner,
                    string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                        ? "房主正在选择地图或存档..."
                        : CoopSessionManager.HostActionHint,
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) && snapUi.Active)
            {
                SetDynamicText(_roomStatusBanner,
                    $"{snapUi.Title} — {snapUi.Detail}",
                    textColor: Color.Cyan, borderColor: Color.DeepSkyBlue);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
            {
                SetDynamicText(_roomStatusBanner,
                    "房主正在加载游戏，即将自动接收存档快照并同步进入...",
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            bool meReady = CoopSessionManager.LocalPeer != null && CoopSessionManager.LocalPeer.IsReady;
            SetDynamicText(_roomStatusBanner,
                meReady ? "您已准备就绪，等待房主开始游戏..." : "请点击右侧 [进入准备状态] 以通知房主开局",
                textColor: meReady ? Color.SpringGreen : Color.Orange,
                borderColor: meReady ? Color.SpringGreen : Color.Orange);
        }

        private static void RefreshHeaderAndConnections(bool inSession)
        {
            string persona = "本地玩家";
            string steamTag = "未连接 Steam";
            try
            {
                persona = SteamFriends.GetPersonaName() ?? Environment.UserName ?? "Player";
                var sid = SteamUser.GetSteamID();
                if (sid.IsValid()) steamTag = $"SteamID: {sid.m_SteamID}";
            }
            catch { }

            if (!inSession)
            {
                SetDynamicText(_identityLabel, $"当前玩家: {persona} ({steamTag})   |   状态: 未加入房间",
                    textColor: Color.Khaki);
                if (_connLine1 != null) _connLine1.Visible = false;
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            // v0.2.12 header layout wins (upstream): faction-slot role + 全房同步缓冲 + per-peer
            // 链路延迟 lines rendered through FormatConnectionLine into _connLine1/_connLine2.
            // fork's own contribution (LAN 链路摘要 + 本机 RTT readout) is re-attached on top of it:
            // ActivePathSummary is what proves *which* address the LAN listener actually bound
            // (0.0.0.0 / [v6]), and CurrentSmoothedRttMs is the number the adaptive-delay tuner uses.
            byte mySlot = CoopSessionManager.GetFactionSlotForTransportId(CoopSessionManager.Transport.LocalPlayerId);
            string role = CoopSessionManager.Transport.IsHost ? $"房主 P{mySlot}" : $"客机 P{mySlot}";
            var snapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            int delayTicks = CoopSessionManager.InputDelayTicks;
            int delayMs = (int)Math.Round(delayTicks * Determinism.LockstepClock.MsPerLogicTick);

            var selfDiag = CoopSessionManager.Transport as ITransportDiagnostics;
            double selfRtt = (selfDiag != null && selfDiag.ActiveDirectRttMs > 0.0)
                ? selfDiag.ActiveDirectRttMs
                : CoopSessionManager.CurrentSmoothedRttMs;
            string selfRttText = selfRtt > 0.0 ? $"{selfRtt:F0}ms" : "--";

            if (snapshots.Count == 0)
            {
                string modeLabel = CoopSessionManager.IsLanSession
                    ? "局域网 TCP"
                    : (CoopSessionManager.IsLocalLoopbackSession ? "本地回环" : "Steam P2P");
                string selfPath = selfDiag != null ? TranslatePathSummary(selfDiag.ActivePathSummary) : modeLabel;
                SetDynamicText(_identityLabel,
                    $"当前玩家: {persona}  |  角色: {role}  |  模式: {modeLabel}  |  链路: {selfPath}  |  RTT: {selfRttText}",
                    textColor: Color.SpringGreen);
                if (_connLine1 != null)
                {
                    _connLine1.Visible = true;
                    SetDynamicText(_connLine1, "链路状态: 等待客机加入后探测直连/中继方式与推算实际延迟...",
                        textColor: Color.Silver);
                }
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            string roomSyncNote = snapshots.Count >= 2 ? $"{delayTicks}t ({delayMs}ms, 3人协同)" : $"{delayTicks}t ({delayMs}ms)";
            // fork: the self link/RTT read-out stays on the identity line — the per-peer lines below
            // only cover 客机↔房主, and the host has no peer line for its own bound endpoint.
            string selfPathTag = selfDiag != null
                ? $"  |  链路: {TranslatePathSummary(selfDiag.ActivePathSummary)}  |  RTT: {selfRttText}"
                : string.Empty;
            SetDynamicText(_identityLabel,
                $"当前玩家: {persona}  |  角色: {role}  |  全房同步缓冲: {roomSyncNote}{selfPathTag}",
                textColor: Color.SpringGreen);

            if (_connLine1 != null)
            {
                _connLine1.Visible = true;
                FormatConnectionLine(_connLine1, snapshots[0], snapshots.Count);
            }
            if (_connLine2 != null)
            {
                if (snapshots.Count >= 2)
                {
                    _connLine2.Visible = true;
                    FormatConnectionLine(_connLine2, snapshots[1], snapshots.Count);
                }
                else
                {
                    _connLine2.Visible = false;
                }
            }
        }

        private static void FormatConnectionLine(DXTextObject target, CoopSessionManager.RoomPeerLinkSnapshot snap, int clientCount)
        {
            string pathZh = TranslatePathSummary(snap.PathSummary);
            string delayText = snap.EstimatedActualDelayMs >= 0.0
                ? $"推算实际延迟: ~{snap.EstimatedActualDelayMs:F0}ms (链路RTT {snap.RawRttMs:F0}ms)"
                : "推算实际延迟: 探测中...";

            Color color = snap.EstimatedActualDelayMs < 0.0
                ? Color.LightSteelBlue
                : (snap.EstimatedActualDelayMs <= 115.0
                    ? Color.SpringGreen
                    : (snap.EstimatedActualDelayMs <= 210.0 ? Color.Gold : Color.OrangeRed));

            string bulkTag = string.Empty;
            if (snap.BulkKbps > 0)
            {
                string speedStr = snap.BulkKbps >= 1024
                    ? $"{snap.BulkKbps / 1024.0:F1}MB/s"
                    : $"{snap.BulkKbps}KB/s";
                bool splitPath = !string.IsNullOrEmpty(snap.BulkPathSummary)
                    && !string.Equals(snap.BulkPathSummary, snap.PathSummary, StringComparison.Ordinal);
                bulkTag = splitPath
                    ? $"  |  存档通道: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})"
                    : $"  |  存档测速: {speedStr}";
            }

            string text = $"  P{snap.PlayerId} ({snap.PlayerName}) ↔ 房主: {pathZh}  |  {delayText}{bulkTag}";
            SetDynamicText(target, text, textColor: color);
        }

        private static string TranslatePathSummary(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "探测中";
            if (raw.StartsWith("Direct ", StringComparison.Ordinal))
                return "UDP直连 (" + raw.Substring("Direct ".Length) + ")";
            if (raw == "Steam Relay") return "Steam 中继 (Relay)";
            if (raw == "Steam Direct") return "Steam 直连 (P2P)";
            if (raw == "Steam Connecting") return "Steam 连接中...";
            if (raw == "Steam Idle") return "Steam 待握手";
            if (raw.StartsWith("Local Loopback", StringComparison.Ordinal))
                return raw.Replace("Local Loopback", "本地回环");
            if (raw.StartsWith("LAN TCP", StringComparison.Ordinal))
                return raw.Replace("LAN TCP", "局域网 TCP");
            // Defensive: the fork label for the same state was "LAN (ip:port)"; INetworkTransport is
            // converging on the upstream "LAN TCP (...)" wording, translate both so the lobby never
            // shows a raw English prefix if one side's string is still in flight.
            if (raw.StartsWith("LAN (", StringComparison.Ordinal))
                return raw.Replace("LAN (", "局域网 (");
            // fork: IPv6 端点在链路摘要里以 "[240e::1]:27099" 形式出现，不做额外翻译。
            return raw;
        }

        private static void OpenHostSingleplayerMenu(string hostHint, Func<bool> openMenuAction, bool rollSeed)
        {
            if (!CoopSessionManager.CanHostStartGame) return;

            // Ensure any return-to-menu fade-out object (#=zbvwh$ickzalV) is detached before opening
            // singleplayer menus; otherwise ZXGame.#=zXAMaTPI= silently no-ops on Play if still in Scene.
            GameBridge.ClearLoadingFadeOverlay();

            if (rollSeed)
            {
                CoopSessionManager.RollNewGameSeed();
            }

            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostSelectingMenu, hostHint);
            _reopenAfterSingleplayerMenu = true;
            _reopenCooldownUntilTicks = DXHelper_Environment.Ticks + 600.0;
            _noModalSinceTicks = -1.0;

            CloseLobbyModalOnly(() =>
            {
                GameBridge.ClearLoadingFadeOverlay();
                bool ok = openMenuAction != null && openMenuAction();
                if (!ok)
                {
                    ModLogger.Warn("[CoopLobbyWindow] Singleplayer menu action returned false; restoring waiting room.");
                    _reopenAfterSingleplayerMenu = false;
                    CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                    ShowLobbyWindow();
                }
            });
        }

        /// <summary>Builds the "share this address" hint shown under the LAN host button.</summary>
        private static string BuildLanAddressHint()
        {
            var v6Infos = LocalTcpLoopbackTransport.GetGlobalIPv6AddressInfos();
            var infos = LocalTcpLoopbackTransport.GetLocalAddressInfos();
            if (infos.Count == 0 && v6Infos.Count == 0)
            {
                return $"房间监听 {LocalTcpLoopbackTransport.DefaultPort} 端口（IPv4 + IPv6）\n" +
                       "未检测到可用 IP（请先连上 Wi-Fi 或网线）。";
            }

            // Physical adapters first (GetLocalAddressInfos already sorted), then虚拟网卡, then APIPA.
            var physical = new List<string>();
            var virtualOnes = new List<string>();
            var invalid = new List<string>();
            foreach (var info in infos)
            {
                if (info.Rank == 0) physical.Add(info.Display);
                else if (info.Rank == 1) virtualOnes.Add(info.Display);
                else invalid.Add(info.Display);
            }

            var sb = new System.Text.StringBuilder();
            sb.Append("房间监听 ").Append(LocalTcpLoopbackTransport.DefaultPort).Append(" 端口（IPv4 + IPv6 双栈）\n");

            // IPv6 is listed first on purpose: on a network behind carrier-grade NAT (IPv4 100.64/10,
            // ISP does another NAT on top) no IPv4 address of ours is reachable from a remote
            // teammate, while the global IPv6 address usually is.
            if (v6Infos.Count > 0)
            {
                sb.Append("异地联机把 IPv6 告诉队友: ").Append(v6Infos[0].Address);
                if (v6Infos.Count > 1)
                {
                    var rest = new List<string>();
                    for (int i = 1; i < v6Infos.Count; i++) rest.Add(v6Infos[i].Address);
                    sb.Append("\n其他 IPv6: ").Append(string.Join(", ", rest.ToArray()));
                }
            }
            else
            {
                sb.Append("本机没有全局 IPv6（异地联机需要它）");
            }

            if (physical.Count > 0)
            {
                sb.Append("\n同一局域网用 IPv4: ").Append(infos[0].Address);
                if (physical.Count > 1)
                {
                    sb.Append("\n同网卡其他地址: ").Append(string.Join(", ", physical.GetRange(1, physical.Count - 1).ToArray()));
                }
            }
            if (virtualOnes.Count > 0)
            {
                sb.Append("\n虚拟网卡(VPN): ").Append(string.Join(", ", virtualOnes.ToArray()));
            }
            // Tell the host whether Windows Firewall will actually let teammates in: a blocked
            // inbound port looks exactly like "the host is offline" from the other machine.
            string fw = LocalTcpLoopbackTransport.FirewallStatus;
            if (!string.IsNullOrEmpty(fw) && fw != "未检测")
            {
                sb.Append("\n防火墙: ").Append(fw);
                if (fw.IndexOf("未能", StringComparison.Ordinal) >= 0)
                {
                    sb.Append("\n管理员命令: ").Append(LocalTcpLoopbackTransport.BuildFirewallCommand(LocalTcpLoopbackTransport.DefaultPort));
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Client-side LAN join dialog. Merged from both sides:
        /// - upstream v0.2.13: endpoint comes from TABCOOP_LAN_JOIN / <see cref="LanEndpointStore"/>
        ///   and accepts "IP 或 域名:端口" (frp/nps relay hosts), saving it back on success;
        /// - fork: clipboard prefill (one-paste join of the host's room code), the 169.254 / fe80
        ///   dead-address guards, and the per-machine address summary in the dialog body.
        /// Both go through CoopSessionManager.JoinSessionLan so the transport gets IsLanMode=true.
        /// </summary>
        private static void JoinLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string suggested = Environment.GetEnvironmentVariable("TABCOOP_LAN_JOIN");

            // Clipboard before the remembered address: the fork flow is "host copies 房间码,
            // client clicks 加入局域网房间 and pastes with one Ctrl+V". The remembered endpoint
            // stays reachable through [加入上次] + the 上次地址 read-out below.
            if (string.IsNullOrWhiteSpace(suggested))
            {
                string clip = TryGetClipboardText();
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    string c = clip.Trim();
                    if (c.Length >= 7)
                    {
                        suggested = c;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(suggested))
            {
                suggested = LanEndpointStore.LastJoinAddress;
            }

            if (string.IsNullOrEmpty(suggested))
            {
                string local = LocalTcpLoopbackTransport.GetPreferredLanAddress();
                if (!string.IsNullOrEmpty(local))
                {
                    suggested = local;
                    int dot = suggested.LastIndexOf('.');
                    if (dot > 0) suggested = suggested.Substring(0, dot + 1);
                }
            }
            if (string.IsNullOrEmpty(suggested))
            {
                suggested = "127.0.0.1:" + LocalTcpLoopbackTransport.DefaultPort;
            }

            string hint = BuildJoinDialogHint();

            try
            {
                GameBridge.ShowInputBoxMessageBox(
                    "加入局域网房间",
                    $"请输入房主地址（IP 或域名:端口，默认端口 {LocalTcpLoopbackTransport.DefaultPort}）\n" +
                    "例如 192.168.1.10:27099、xxx.sakurafrp.com:37099\n" +
                    "同一局域网: 192.168.1.100 或 192.168.1.100:27099\n" +
                    "异地联机: 240e:345:6789:abcd:1234:5678:9abc:def0\n" +
                    "         （IPv6 带端口要加方括号 [240e::1]:27099）\n" +
                    "注意：169.254.x.x 和 fe80:: 都不是可用地址。" +
                    (string.IsNullOrEmpty(hint) ? string.Empty : "\n" + hint),
                    suggested,
                    64,
                    text =>
                    {
                        string target = (text ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(target))
                        {
                            _entryStatusMessage = "未输入 IP，已取消。";
                            RefreshUI();
                            return;
                        }
                        if (target.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            _entryStatusMessage = $"169.254.x.x 是无效地址（网卡没拿到 IP），无法连接。请让对方运行 ipconfig 查看真正的 192.168.x.x 或公网 IPv6 地址。";
                            RefreshUI();
                            return;
                        }
                        if (target.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase))
                        {
                            _entryStatusMessage = "fe80:: 是链路本地地址，只在同一台交换机内有效，跨网络无法连接。请让对方提供公网 IPv6（240e: 开头）或局域网 IPv4。";
                            RefreshUI();
                            return;
                        }
                        try
                        {
                            CoopSessionManager.JoinSessionLan(target);
                            // v0.2.13: cache it so [加入上次] can rejoin without typing.
                            LanEndpointStore.SaveLastJoin(target);
                            _entryStatusMessage = $"正在连接房主 {target} …";
                        }
                        catch (Exception ex)
                        {
                            _entryStatusMessage = $"连接房主失败: {ex.Message}";
                            try { CoopSessionManager.StopSession(); } catch { }
                        }
                        RefreshUI();
                    },
                    () => { _entryStatusMessage = "已取消加入房间。"; RefreshUI(); },
                    text => !string.IsNullOrWhiteSpace(text) && text.Trim().Length >= 7,
                    "AllCharactersExceptNewLines");
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"无法打开 IP 输入框: {ex.Message}";
                RefreshUI();
            }
        }

        /// <summary>One-line "my own addresses" summary appended to the join dialog for troubleshooting.</summary>
        private static string BuildJoinDialogHint()
        {
            var parts = new List<string>();
            var infos = LocalTcpLoopbackTransport.GetLocalAddressInfos();
            foreach (var info in infos)
            {
                if (info.Rank == 0) parts.Add(info.Display);
            }
            var v6 = LocalTcpLoopbackTransport.GetGlobalIPv6AddressInfos();
            if (v6.Count > 0) parts.Add("IPv6 " + v6[0].Address);
            if (parts.Count == 0) return string.Empty;
            return "本机地址: " + string.Join(", ", parts.ToArray());
        }

        /// <summary>
        /// Offers a UAC elevation prompt when the automatic (unelevated) firewall open failed.
        /// Windows silently drops inbound TCP without a rule, which is the single most common
        /// reason a LAN room appears unreachable to the other machine.
        /// </summary>
        private static void PromptForFirewallIfNeeded()
        {
            // v0.2.13 lets the host pick the listen port, so the rule must target the live
            // transport's ListenPort, not the hardcoded default.
            int port = CurrentLanListenPort();
            if (LocalTcpLoopbackTransport.FirewallRuleExists(port))
            {
                return;
            }

            try
            {
                GameBridge.ShowYesNoMessageBox(
                    "放行局域网端口",
                    $"Windows 防火墙默认会拦截外部连接，队友将无法连上你的房间。\n\n" +
                    $"是否现在放行 TCP {port}？（会弹出管理员授权窗口）\n\n" +
                    $"如果选择“否”，你需要手动以管理员身份运行：\n" +
                    LocalTcpLoopbackTransport.BuildFirewallCommand(port),
                    () =>
                    {
                        Task.Run(() =>
                        {
                            bool ok = LocalTcpLoopbackTransport.EnsureFirewallOpenElevated(port);
                            _entryStatusMessage = ok
                                ? $"已放行 TCP {port}，队友现在可以连接了。"
                                : $"未能自动放行 TCP {port}。请以管理员身份运行：{LocalTcpLoopbackTransport.BuildFirewallCommand(port)}";
                            _needsRefresh = true;
                        });
                    },
                    () =>
                    {
                        _entryStatusMessage = $"未放行 TCP {port}：队友可能连不上。手动放行命令：{LocalTcpLoopbackTransport.BuildFirewallCommand(port)}";
                        RefreshUI();
                    });
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"无法弹出放行提示: {ex.Message}。请手动运行：{LocalTcpLoopbackTransport.BuildFirewallCommand(port)}";
                RefreshUI();
            }
        }

        /// <summary>
        /// Asks for the host address and runs the same LobbyProbe handshake the mod uses, so the
        /// player gets a definitive "reachable / not reachable" answer without starting a session.
        /// This is the check that distinguishes a firewall/NAT problem from a wrong IP.
        /// </summary>
        private static void ProbeLanHostClicked()
        {
            string suggested = string.Empty;
            string local = LocalTcpLoopbackTransport.GetPreferredLanAddress();
            if (!string.IsNullOrEmpty(local))
            {
                int dot = local.LastIndexOf('.');
                suggested = dot > 0 ? local.Substring(0, dot + 1) : local;
            }

            try
            {
                GameBridge.ShowInputBoxMessageBox(
                    "测试房主连通性",
                    $"请输入房主的 IP（默认端口 {LocalTcpLoopbackTransport.DefaultPort}）。\n" +
                    "同一局域网: 192.168.1.100    异地联机: 240e:345:...\n" +
                    "本操作只发送一个探测包，不会加入房间。\n" +
                    "如果这里显示“无响应”，说明对方的 27099 端口没有放行（防火墙）或 IP 不对。",
                    suggested,
                    64,
                    text =>
                    {
                        string target = (text ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(target))
                        {
                            _entryStatusMessage = "未输入 IP，已取消连通性测试。";
                            RefreshUI();
                            return;
                        }
                        ProbeLanHostAsync(target);
                    },
                    () => { RefreshUI(); },
                    text => !string.IsNullOrWhiteSpace(text) && text.Trim().Length >= 7,
                    "AllCharactersExceptNewLines");
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"无法打开探测输入框: {ex.Message}";
                RefreshUI();
            }
        }

        private static void ProbeLanHostAsync(string target)
        {
            string host;
            int port;
            // Handles bare IPv6, "1.2.3.4:27099" and "[240e::1]:27099" without mangling colons.
            LocalTcpLoopbackTransport.ParseEndpoint(target, LocalTcpLoopbackTransport.DefaultPort, out host, out port);
            string display = LocalTcpLoopbackTransport.IsIPv6Literal(host) ? $"[{host}]:{port}" : $"{host}:{port}";

            _entryStatusMessage = $"正在探测 {display} …";
            RefreshUI();

            Task.Run(() =>
            {
                LocalProbeResult result;
                string failure;
                bool reachable = LocalTcpLoopbackTransport.ProbeLanHost(host, port, 1200, out result, out failure);
                var probed = result;
                _entryStatusMessage = reachable
                    ? $"✅ {display} 可达 — 房主: {probed.HostName}，人数 {probed.PlayerCount}/{probed.MaxPlayers}，{DescribePhase((LobbyRoomPhase)probed.RoomPhase)}。现在可以点【加入局域网房间…】。"
                    : $"❌ {display} 无响应 — {failure}。";
                _needsRefresh = true;
            });
        }

        private static void JoinLocalRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            try
            {
                CoopSessionManager.JoinSession(useLoopback: true, "127.0.0.1");
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"连接本地房主失败: {ex.Message}";
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void CreateLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            int defaultPort = LanEndpointStore.LastHostPort > 0
                ? LanEndpointStore.LastHostPort
                : LocalTcpLoopbackTransport.DefaultPort;
            string envPortText = Environment.GetEnvironmentVariable("TABCOOP_LAN_PORT");
            if (int.TryParse(envPortText, out int envPort) && envPort > 0 && envPort <= 65535)
                defaultPort = envPort;
            GameBridge.ShowInputBox(
                "创建局域网房间",
                "请输入监听端口（默认 27099；frp/nps 请映射这个 TCP 端口）：",
                defaultPort.ToString(),
                text =>
                {
                    if (!int.TryParse((text ?? string.Empty).Trim(), out int port) || port <= 0 || port > 65535)
                    {
                        _entryStatusMessage = "端口无效，请输入 1~65535。";
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        // v0.2.13 port-prompt + remembering, on the fork LAN host path so the
                        // listener is dual-stack (IPv4 + IPv6) and the firewall offer fires.
                        CoopSessionManager.StartHostSessionLan(port);
                        LanEndpointStore.SaveLastHostPort(port);
                        RefreshUI();
                        PromptForFirewallIfNeeded();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = $"创建局域网房间失败: {ex.Message}";
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 5);
        }

        private static void JoinLastLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string target = LanEndpointStore.LastJoinAddress;
            if (string.IsNullOrWhiteSpace(target))
            {
                _entryStatusMessage = "还没有可用的上次地址，请先手动加入一次局域网房间。";
                RefreshUI();
                return;
            }

            try
            {
                // Same LAN transport path as a manual join, so [加入上次] gets IsLanMode=true
                // (dual-stack connect + IPv6 endpoint parsing) instead of the loopback overload.
                CoopSessionManager.JoinSessionLan(target);
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = $"连接上次房间失败: {ex.Message}";
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void InviteSteamClicked()
        {
            if (CoopSessionManager.UnwrapTransport() is SteamP2PTransport steamTrans)
            {
                if (steamTrans.CurrentLobbyId.IsValid())
                {
                    steamTrans.OpenSteamInviteOverlay();
                }
                else if (!string.IsNullOrEmpty(steamTrans.LobbyError))
                {
                    GameBridge.ShowAlertMessageBox(
                        "Steam 大厅创建失败",
                        steamTrans.LobbyErrorDetail ?? steamTrans.LobbyError);
                }
            }
        }

        private static void ClientReadyClicked()
        {
            var localPeer = CoopSessionManager.LocalPeer;
            bool curReady = localPeer != null && localPeer.IsReady;
            CoopSessionManager.SetLocalReady(!curReady);
            RefreshUI();
        }

        /// <summary>
        /// Host-side "copy room code": puts the most useful reachable endpoint on the clipboard so
        /// the host can paste it to a teammate. Prefers the physical IPv4 address (the one a
        /// teammate on the same LAN / Radmin VPN should use); falls back to a global IPv6 address
        /// (for remote teammates behind CGNAT); never copies a loopback or APIPA address.
        /// </summary>
        private static void CopyRoomCodeClicked()
        {
            string code = BuildRoomCode();
            if (string.IsNullOrEmpty(code))
            {
                _entryStatusMessage = "未能生成房间码：本机没有可用的局域网 / 公网地址。";
                RefreshUI();
                return;
            }

            bool ok = TrySetClipboardText(code);
            _entryStatusMessage = ok
                ? $"已复制房间码: {code}  —  发给队友，让对方在【加入局域网房间…】里一键粘贴。"
                : $"房间码 {code} 已生成，但复制到剪贴板失败，请手动记录。";
            RefreshUI();
        }

        /// <summary>
        /// Port the live LAN listener is on. v0.2.13 lets the host pick the listen port, so the
        /// shared room code and the firewall rule must follow the transport's upstream
        /// <c>ListenPort</c> property instead of the hardcoded default.
        /// </summary>
        private static int CurrentLanListenPort()
        {
            if (CoopSessionManager.UnwrapTransport() is LocalTcpLoopbackTransport lan
                && lan.IsLanMode && lan.ListenPort > 0 && lan.ListenPort <= 65535)
            {
                return lan.ListenPort;
            }
            return LocalTcpLoopbackTransport.DefaultPort;
        }

        /// <summary>Builds the shareable "room code" string (host:port).</summary>
        private static string BuildRoomCode()
        {
            int port = CurrentLanListenPort();

            // 1) 虚拟网卡（Radmin / ZeroTier / Hamachi 等 VPN）地址优先：这是点对点组网地址，
            //    对加入了同一个虚拟网络的队友一定可达 —— 即使双方物理上异地、隔了 CGNAT/NAT。
            //    这是「异地联机」场景下唯一能连上的 IPv4 地址，所以必须排在物理网卡前面。
            // 2) 其次物理网卡地址：同一局域网/同一路由器下的队友用它。
            // 3) 最后公网 IPv6：异地且双方都有公网 IPv6 时用。
            var infos = LocalTcpLoopbackTransport.GetLocalAddressInfos();
            foreach (var info in infos)
            {
                if (info.Rank == 1 && !info.Address.StartsWith("169.254.", StringComparison.Ordinal))
                {
                    return info.Address + ":" + port;
                }
            }
            foreach (var info in infos)
            {
                if (info.Rank == 0 && !info.Address.StartsWith("169.254.", StringComparison.Ordinal))
                {
                    return info.Address + ":" + port;
                }
            }
            string v6 = LocalTcpLoopbackTransport.GetPreferredGlobalIPv6();
            if (!string.IsNullOrEmpty(v6))
            {
                return "[" + v6 + "]:" + port;
            }
            return string.Empty;
        }

        /// <summary>
        /// Reads clipboard text (used to prefill the join input box). Runs on a fresh STA thread
        /// because the mod's main render thread is MTA and WinForms Clipboard requires STA.
        /// </summary>
        private static string TryGetClipboardText()
        {
            string result = string.Empty;
            Exception err = null;
            var t = new Thread(() =>
            {
                try { result = Clipboard.GetText(); }
                catch (Exception ex) { err = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(1500);
            return err == null ? (result ?? string.Empty) : string.Empty;
        }

        /// <summary>Writes clipboard text (STA thread). Returns true on success.</summary>
        private static bool TrySetClipboardText(string text)
        {
            bool ok = false;
            var t = new Thread(() =>
            {
                try
                {
                    Clipboard.SetText(text ?? string.Empty);
                    ok = true;
                }
                catch
                {
                    ok = false;
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(1500);
            return ok;
        }

        private static void LeaveOrDisbandClicked()
        {
            _reopenAfterSingleplayerMenu = false;
            _entryStatusMessage = string.Empty;
            CoopSessionManager.StopSession();
            TriggerLocalProbeIfDue(force: true);
            RefreshUI();
        }

        private static void TriggerLocalProbeIfDue(bool force)
        {
            if (_probeInFlight) return;
            double now = DXHelper_Environment.Ticks;
            if (!force && now - _lastProbeSentTicks < 1500.0) return;

            _probeInFlight = true;
            _lastProbeSentTicks = now;

            Task.Run(() =>
            {
                try
                {
                    _lastProbe = LocalTcpLoopbackTransport.ProbeLocalHost("127.0.0.1", LocalTcpLoopbackTransport.DefaultPort, 250);
                }
                catch
                {
                    _lastProbe = new LocalProbeResult { IsOnline = false };
                }
                finally
                {
                    _probeInFlight = false;
                    _needsRefresh = true;
                }
            });
        }

        private static string DescribePhase(LobbyRoomPhase phase)
        {
            switch (phase)
            {
                case LobbyRoomPhase.InLobby: return "等候大厅中";
                case LobbyRoomPhase.HostSelectingMenu: return "房主正在选图";
                case LobbyRoomPhase.HostLoadingLevel: return "正在加载同步关卡";
                case LobbyRoomPhase.InGame: return "游戏中（支持重连/中途加入）";
                default: return "就绪";
            }
        }

        private static void ResetComboTextSurface(DXTextComboBox cb)
        {
            if (cb == null) return;
            try
            {
                if (_comboTextField == null)
                    _comboTextField = HarmonyLib.AccessTools.Field(typeof(DXTextComboBox), "_OText");
                if (_comboTextField?.GetValue(cb) is DXTextObject txtObj)
                    ResetTextSurface(txtObj);
            }
            catch { }
        }

        private static void EnsureComboBoxThemeApplied()
        {
            if (_comboThemeApplied) return;
            if (_cmbGameMode == null || _cmbGameMode.Scene == null) return;
            _comboThemeApplied = true;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            StyleLobbyComboBox(_cmbGameMode, u);
            StyleLobbyComboBox(_cmbBalancePreset, u);
            StyleLobbyComboBox(_cmbSpawnMode, u);
            StyleLobbyComboBox(_cmbDefeatRule, u);
        }

        private static void StyleLobbyComboBox(DXTextComboBox cb, float u)
        {
            if (cb == null) return;
            try
            {
                var tr = new DXTextRenderer
                {
                    Font = new Font("Microsoft YaHei", Math.Max(8f, 9f * u), FontStyle.Bold),
                    ColorText = Color.WhiteSmoke,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ColorBackground = Color.Transparent,
                    MakeTransparent = true,
                    SizeBottomShadow = SizeF.Empty
                };
                cb.ShaderEffect = null;
                cb.ButtonTextRenderer = tr;
                cb.ItemTextRenderer = tr;
                cb.Image = DXImage.FromColor(Color.FromArgb(235, 22, 34, 44));
                cb.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                if (cb.ListView != null)
                {
                    cb.ListView.ShaderEffect = null;
                    cb.ListView.Image = DXImage.FromColor(Color.FromArgb(245, 18, 28, 36));
                    cb.ListView.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                    cb.ListView.GridRows.DefaultRowHeight = Math.Max(18f, 20f * u);
                }
                ResetComboTextSurface(cb);
            }
            catch { }
        }

        private static DXTextComboBox CreateNativeComboBox(
            List<string> items, int selectedIndex,
            float x, float y, float w, float h,
            Action<int> onSelectedChanged)
        {
            var cb = GameBridge.CreateZXComboBox(items, selectedIndex);
            cb.X = x;
            cb.Y = y;
            cb.Width = w;
            cb.Height = h;
            cb.SelectedIndexChanged += sender =>
            {
                ResetComboTextSurface(sender as DXTextComboBox);
                if (_suppressComboEvents) return;
                try
                {
                    int idx = sender.SelectedIndex;
                    if (idx >= 0) onSelectedChanged?.Invoke(idx);
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[CoopLobbyWindow] ComboBox selection callback failed", ex);
                }
            };
            return cb;
        }

        private static DXButton CreateNativeButton(string text, float x, float y, int hueRotation, Action onClick, bool smallFont = false)
        {
            var btn = GameBridge.CreateZXButtonSteam(text, DXKeys.None, hueRotation, smallFont);
            if (btn == null)
            {
                btn = new DXButton();
            }
            btn.X = x;
            btn.Y = y;
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] Button '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static CompactLobbyButton CreateCompactButton(
            string text, float x, float y, float w, float h, float fontSize,
            Color bgColor, Color borderColor, Color textColor, Action onClick)
        {
            var lbl = CreateTextBox(0f, 0f, w, h, fontSize, FontStyle.Bold, textColor,
                ContentAlignment.MiddleCenter, bgColor, borderColor, 1f);
            lbl.Text = text;

            var btn = new CompactLobbyButton
            {
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Image = null,
                Border = null,
                Label = lbl,
                BaseBg = bgColor,
                HoverBg = Color.FromArgb(240, Math.Min(255, bgColor.R + 24), Math.Min(255, bgColor.G + 24), Math.Min(255, bgColor.B + 24)),
                BaseBorder = borderColor,
                HoverBorder = Color.Gold,
                TextColor = textColor
            };
            btn.AddObject(lbl);
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] CompactButton '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static void SetCompactButtonStyle(
            CompactLobbyButton btn, string text,
            Color baseBg, Color hoverBg, Color baseBorder, Color hoverBorder, Color textColor)
        {
            if (btn == null || btn.Label == null) return;
            btn.BaseBg = baseBg;
            btn.HoverBg = hoverBg;
            btn.BaseBorder = baseBorder;
            btn.HoverBorder = hoverBorder;
            btn.TextColor = textColor;
            bool hover = btn.Enabled && btn.Iluminated;
            SetDynamicText(btn.Label, text, textColor, hover ? hoverBorder : baseBorder, hover ? hoverBg : baseBg);
        }

        private static void ResetTextSurface(DXTextObject obj)
        {
            if (obj == null || obj.Image == null) return;
            try { obj.Image.Dispose(); } catch { }
            obj.Image = null;
        }

        private static void SetSolidBoxColors(DXTextObject box, Color bgColor, Color borderColor)
        {
            if (box == null) return;
            if (box.TextRenderer.ColorBackground == bgColor &&
                box.TextRenderer.ColorAreaBorder == borderColor)
                return;

            box.TextRenderer.ColorBackground = bgColor;
            box.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            box.TextRenderer.ColorAreaBorder = borderColor;

            // Reset GPU image so DXTextObject creates a fresh surface instead of ReLoadInGPU().
            ResetTextSurface(box);
            box.Text = "  ";
            ResetTextSurface(box);
            box.Text = " ";
        }

        private static void SetDynamicText(
            DXTextObject obj,
            string text,
            Color? textColor = null,
            Color? borderColor = null,
            Color? bgColor = null)
        {
            if (obj == null) return;
            string desired = text ?? string.Empty;
            bool colorChanged =
                (textColor.HasValue && obj.TextRenderer.ColorText != textColor.Value) ||
                (borderColor.HasValue && obj.TextRenderer.ColorAreaBorder != borderColor.Value) ||
                (bgColor.HasValue && obj.TextRenderer.ColorBackground != bgColor.Value);
            bool textChanged = !string.Equals(obj.Text, desired, StringComparison.Ordinal);

            if (!colorChanged && !textChanged) return;

            if (textColor.HasValue) obj.TextRenderer.ColorText = textColor.Value;
            if (borderColor.HasValue) obj.TextRenderer.ColorAreaBorder = borderColor.Value;
            if (bgColor.HasValue)
            {
                obj.TextRenderer.ColorBackground = bgColor.Value;
                obj.TextRenderer.MakeTransparent = bgColor.Value == Color.Transparent;
            }

            if (!textChanged)
            {
                ResetTextSurface(obj);
                obj.Text = desired == " " ? "  " : desired + " ";
            }

            ResetTextSurface(obj);
            obj.Text = desired;
        }

        private static DXTextObject CreateSolidBox(
            float x, float y, float w, float h,
            Color bgColor, Color borderColor, float borderWidth)
        {
            // Render a single space with transparent text so DXTextObject creates a properly
            // sized GPU surface (1x1 EmptyBitmap can streak when stretched across pixels).
            var obj = CreateTextBox(x, y, w, h, 8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, bgColor, borderColor, borderWidth);
            obj.Text = " ";
            return obj;
        }

        private static DXTextObject CreateTextBox(
            float x, float y, float w, float h,
            float fontSize,
            FontStyle style,
            Color textColor,
            ContentAlignment align,
            Color bgColor,
            Color borderColor,
            float borderWidth)
        {
            var obj = new DXTextObject
            {
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            obj.TextRenderer.Font = new Font("Microsoft YaHei", Math.Max(8f, fontSize), style);
            obj.TextRenderer.ColorText = textColor;
            obj.TextRenderer.TextAlign = align;
            obj.TextRenderer.ColorBackground = bgColor;
            obj.TextRenderer.ColorAreaBorder = borderColor;
            obj.TextRenderer.AreaBorderWidth = borderWidth;
            obj.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            return obj;
        }
    }
}
