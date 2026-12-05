using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Gaming.XboxGameBar;
using RTSSGameBar.Protocol;
using RTSSGameBar.Widget.Ipc;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace RTSSGameBar.Widget
{
    public sealed partial class GamingWidget : Page
    {
        private readonly PipeClient _pipeClient = new PipeClient();
        private readonly DispatcherTimer _refreshTimer;
        private static readonly TimeSpan VisibleRefreshInterval = TimeSpan.FromSeconds(5);

        private HelperLauncher _helperLauncher;
        private XboxGameBarWidget _widget;
        private RtssStatus _status;
        private bool _refreshing;
        private int _pendingCommands;
        private int _frameCommitGeneration;
        private int _zoomCommitGeneration;
        private bool _frameCommitPending;
        private bool _frameWriterRunning;
        private bool _zoomCommitPending;
        private bool _zoomWriterRunning;
        private int _committedFrameLimitMilli = 60000;
        private int _desiredFrameLimitMilli = 60000;
        private int _committedOsdZoom = 1;
        private int _desiredOsdZoom = 1;
        private bool _widgetVisibilityHooked;
        private bool _widgetOpacityHooked;
        private bool _widgetThemeHooked;
        private bool _coreWindowVisibilityHooked;
        private bool _isLoaded;
        private int _lifecycleGeneration;
        private int _loggedVisibilityReadErrorGeneration = -1;
        private static readonly object LifecycleLogLock = new object();
        private const string LifecycleLogFileName = "widget-lifecycle.log";
        private string _lastRenderedStatusKey;
        private bool _syncingControls;
        private bool _entryFocusPending;
        private bool _visibleState;

        private string _selectedProfile = ProtocolConstants.GlobalProfile;
        private bool _manualProfileSelection;
        private string _manualHintSnapshot = string.Empty;
        private List<string> _profileList = new List<string>();
        private string _activeProfileHint = string.Empty;
        private string _profileMissing = string.Empty;

        // Never cache XAML DependencyObject instances in static fields. Game Bar can tear down
        // and recreate a XAML view while keeping the widget process alive; a static Brush can then
        // retain an RCW whose underlying COM object belongs to the old view. Keep only value-type
        // colors static and create fresh brushes for the current XAML view when rendering status.
        private static readonly Color LedGreenColor = Color.FromArgb(255, 52, 199, 89);
        private static readonly Color LedAmberColor = Color.FromArgb(255, 255, 185, 0);
        private static readonly Color LedRedColor = Color.FromArgb(255, 255, 69, 58);
        private static readonly Color LedGrayColor = Color.FromArgb(255, 120, 120, 120);

        public GamingWidget()
        {
            InitializeComponent();

            _helperLauncher = new HelperLauncher(_pipeClient);

            // Keep Game Bar / UWP input and B/Back handling native. Only XYFocus neighbors are
            // assigned, and only between controls that are currently enabled. This keeps the normal
            // column deterministic while preserving the direct path to Integration when RTSS
            // controls are disabled by Install/UpdateRequired state.

            _refreshTimer = new DispatcherTimer { Interval = VisibleRefreshInterval };
            _refreshTimer.Tick += RefreshTimer_Tick;
            Loaded += GamingWidget_Loaded;
            Unloaded += GamingWidget_Unloaded;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _widget = e.Parameter as XboxGameBarWidget;
            ApplyRequestedWidgetAppearance();
            base.OnNavigatedTo(e);
        }

        private async void GamingWidget_Loaded(object sender, RoutedEventArgs e)
        {
            var generation = ++_lifecycleGeneration;
            _isLoaded = true;
            try
            {
                HookWindowVisibility();
                HookWidgetAppearance();
                DetailText.Text = "Starting local bridge…";

                // Yield once so the lightweight shell can paint before helper discovery begins.
                await Task.Delay(1);
                if (!IsLifecycleCurrent(generation))
                    return;

                var launch = await _helperLauncher.EnsureRunningAsync();
                if (!IsLifecycleCurrent(generation))
                    return;
                if (!launch.Success)
                {
                    SetError(launch.ToString());
                    ApplyStatus(null);
                    return;
                }

                await RefreshStatusAsync();
                if (!IsLifecycleCurrent(generation))
                    return;

                ConfigureRefreshTimerForCurrentVisibility();
                _visibleState = IsCurrentlyVisible();
                QueueEntryFocus();
            }
            catch (Exception ex)
            {
                LogLifecycleException("GamingWidget.Loaded", ex);
                if (IsLifecycleCurrent(generation))
                {
                    try
                    {
                        _refreshTimer.Stop();
                        SetError("Widget initialization failed: " + ex.Message);
                    }
                    catch { }
                }
            }
        }

        private void GamingWidget_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            ++_lifecycleGeneration;
            _refreshTimer.Stop();
            UnhookWindowVisibility();
            UnhookWidgetAppearance();
            _pipeClient.Disconnect();
        }

        private async void RefreshTimer_Tick(object sender, object e)
        {
            var generation = _lifecycleGeneration;
            try
            {
                if (!IsLifecycleCurrent(generation))
                {
                    _refreshTimer.Stop();
                    return;
                }

                // Visibility events normally stop the timer. Re-check here as a cheap race/fallback
                // guard so a queued tick can never turn into hidden RTSS polling.
                if (!IsCurrentlyVisible())
                {
                    _refreshTimer.Stop();
                    return;
                }

                if (_pendingCommands == 0 && !_frameCommitPending && !_frameWriterRunning && !_zoomCommitPending && !_zoomWriterRunning)
                    await RefreshStatusAsync(false);
            }
            catch (Exception ex)
            {
                LogLifecycleException("RefreshTimer.Tick", ex);
            }
        }

        private async Task<bool> RefreshStatusAsync(bool showErrors = true)
        {
            if (_refreshing || _pendingCommands > 0 || _frameCommitPending || _frameWriterRunning || _zoomCommitPending || _zoomWriterRunning)
                return false;

            _refreshing = true;
            try
            {
                var response = await SendStatusRequestAsync();
                if (!response.Success)
                    throw new InvalidOperationException(response.ErrorMessage ?? response.ErrorCode ?? "Status request failed.");

                var status = response.Status;
                var desired = ResolveDesiredProfile(status);
                if (!string.Equals(desired, _selectedProfile, StringComparison.OrdinalIgnoreCase))
                {
                    // The hinted game profile changed (game started/stopped). Re-read once with the
                    // new profile so the visible values always belong to the selected profile.
                    _selectedProfile = desired;
                    var second = await SendStatusRequestAsync();
                    if (second.Success && second.Status != null)
                        status = second.Status;
                }

                _status = status;
                CaptureCommittedValues(_status);
                ApplyStatus(_status);
                if (showErrors)
                    SetError(null);
                return true;
            }
            catch (Exception ex)
            {
                _pipeClient.Disconnect();
                var recovered = await _helperLauncher.EnsureRunningAsync();
                if (recovered.Success)
                {
                    try
                    {
                        var retry = await SendStatusRequestAsync();
                        if (retry.Success)
                        {
                            _status = retry.Status;
                            CaptureCommittedValues(_status);
                            ApplyStatus(_status);
                            if (showErrors)
                                SetError(null);
                            return true;
                        }
                    }
                    catch { }
                }

                ApplyStatus(null);
                if (showErrors)
                    SetError(ex.Message);
                return false;
            }
            finally
            {
                _refreshing = false;
            }
        }

        private Task<RtssResponse> SendStatusRequestAsync()
        {
            return _pipeClient.SendAsync(new RtssRequest
            {
                Command = RtssCommand.GetStatus,
                Profile = _selectedProfile
            }, 2600);
        }

        private string ResolveDesiredProfile(RtssStatus status)
        {
            var hint = status?.ActiveProfileHint ?? string.Empty;
            if (_manualProfileSelection)
            {
                // A manual choice stays in effect until the running game changes.
                if (string.Equals(_manualHintSnapshot, hint, StringComparison.OrdinalIgnoreCase))
                    return _selectedProfile;
                _manualProfileSelection = false;
            }

            if (!string.IsNullOrEmpty(hint) && ProfileExists(status?.AvailableProfiles, hint))
                return hint;
            return ProtocolConstants.GlobalProfile;
        }

        private static bool ProfileExists(IEnumerable<string> profiles, string profile)
        {
            if (string.IsNullOrEmpty(profile))
                return true;
            if (profiles == null)
                return false;

            foreach (var candidate in profiles)
            {
                if (string.Equals(candidate, profile, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private void CaptureCommittedValues(RtssStatus status)
        {
            if (status?.FrameLimit != null)
            {
                _committedFrameLimitMilli = FrameLimitToMilli(status.FrameLimit.Value);
                if (!_frameCommitPending && !_frameWriterRunning)
                    _desiredFrameLimitMilli = _committedFrameLimitMilli;
            }
            if (status?.OsdZoom != null)
            {
                _committedOsdZoom = status.OsdZoom.Value;
                if (!_zoomCommitPending && !_zoomWriterRunning)
                    _desiredOsdZoom = _committedOsdZoom;
            }
        }

        private void ApplyStatus(RtssStatus status)
        {
            var renderKey = BuildRenderStatusKey(status);
            if (string.Equals(renderKey, _lastRenderedStatusKey, StringComparison.Ordinal))
            {
                TryApplyEntryFocus();
                return;
            }
            _lastRenderedStatusKey = renderKey;

            if (status == null)
            {
                RtssStatusLed.Fill = new SolidColorBrush(LedGrayColor);
                IntegrationStatusLed.Fill = new SolidColorBrush(LedGrayColor);
                RtssStateText.Text = "Unavailable";
                IntegrationStateText.Text = "Unknown";
                DetailText.Text = "The local helper is not connected.";
                IntegrationVersionText.Text = string.Empty;

                _syncingControls = true;
                try
                {
                    FrameLimitSlider.Value = 0;
                    FrameLimitValueText.Text = "--";
                    FrameLimitPresetComboBox.SelectedIndex = -1;
                    LimiterTypeComboBox.SelectedIndex = -1;
                    LimiterEnabledToggle.IsOn = false;
                    OverlayToggle.IsOn = false;
                    OsdZoomSlider.Value = 1;
                    OsdZoomValueText.Text = "--";
                    OsdPositionComboBox.SelectedIndex = -1;
                    ProfileComboBox.Items.Clear();
                    ProfileComboBox.SelectedIndex = -1;
                }
                finally
                {
                    _syncingControls = false;
                }

                // Keep the current profile selection: a transient helper failure must not
                // silently move the user (and later writes) to Global. The selector is
                // repopulated and re-selected on the next successful status read.
                _profileList = new List<string>();
                _activeProfileHint = string.Empty;
                _profileMissing = string.Empty;
                ProfileHintText.Text = string.Empty;

                SetControlAvailability(false);
                RtssActionButton.IsEnabled = false;
                IntegrationActionButton.IsEnabled = false;
                UpdateFocusGraph();
                TryApplyEntryFocus();
                return;
            }

            RtssStateText.Text = !status.Installed ? "Not installed" : !status.Running ? "Stopped" : "Running";
            IntegrationStateText.Text = IntegrationStateDisplayName(status.IntegrationState);
            RtssStatusLed.Fill = new SolidColorBrush(
                !status.Installed ? LedRedColor : status.Running ? LedGreenColor : LedGrayColor);
            IntegrationStatusLed.Fill = new SolidColorBrush(IntegrationLedColor(status.IntegrationState));
            DetailText.Text = status.Detail ?? string.Empty;

            _syncingControls = true;
            try
            {
                if (status.FrameLimit.HasValue)
                {
                    var frameLimit = Math.Max(0, Math.Min(1000, status.FrameLimit.Value));
                    FrameLimitSlider.Value = frameLimit;
                    FrameLimitValueText.Text = FormatFrameLimit(frameLimit);
                    FrameLimitPresetComboBox.SelectedIndex = PresetIndexForFrameLimit(frameLimit);
                }
                else
                {
                    FrameLimitValueText.Text = "--";
                    FrameLimitPresetComboBox.SelectedIndex = -1;
                }

                LimiterTypeComboBox.SelectedIndex = status.LimiterType.HasValue
                    ? Math.Max(-1, Math.Min(3, (int)status.LimiterType.Value))
                    : -1;
                LimiterEnabledToggle.IsOn = status.LimiterEnabled == true;
                OverlayToggle.IsOn = status.OverlayVisible == true;

                if (status.OsdZoom.HasValue)
                {
                    var zoom = Math.Max(1, Math.Min(8, status.OsdZoom.Value));
                    OsdZoomSlider.Value = zoom;
                    OsdZoomValueText.Text = zoom + "×";
                }
                else
                {
                    OsdZoomValueText.Text = "--";
                }

                OsdPositionComboBox.SelectedIndex = PositionComboIndex(status.OsdPosition);
            }
            finally
            {
                _syncingControls = false;
            }

            SyncProfileComboBox(status);
            UpdateProfileHintText(status);

            var installedVersion = string.IsNullOrWhiteSpace(status.PluginVersion) ? "unknown" : status.PluginVersion;
            var bundledVersion = string.IsNullOrWhiteSpace(status.BundledPluginVersion) ? ProtocolConstants.BundledPluginVersion : status.BundledPluginVersion;
            IntegrationVersionText.Text = status.PluginInstalled
                ? "Installed: " + installedVersion + " · Bundled: " + bundledVersion
                : "Bundled plugin: " + bundledVersion;

            var controllable = status.Running && status.PluginConnected && !status.PluginUpdateAvailable;
            SetControlAvailability(controllable);

            RtssActionButton.Content = status.Running ? "Close" : "Start";
            var integrationActionRequired = status.IntegrationState == RtssIntegrationState.NotInstalled
                || status.IntegrationState == RtssIntegrationState.UpdateRequired
                || status.IntegrationState == RtssIntegrationState.Incompatible;
            RtssActionButton.IsEnabled = status.Installed
                && !integrationActionRequired
                && (!status.Running || controllable);

            switch (status.IntegrationState)
            {
                case RtssIntegrationState.NotInstalled:
                    IntegrationActionButton.Content = "Install";
                    IntegrationActionButton.IsEnabled = true;
                    break;
                case RtssIntegrationState.UpdateRequired:
                case RtssIntegrationState.Incompatible:
                    IntegrationActionButton.Content = "Update";
                    IntegrationActionButton.IsEnabled = true;
                    break;
                case RtssIntegrationState.Connected:
                case RtssIntegrationState.Disabled:
                case RtssIntegrationState.RtssStopped:
                case RtssIntegrationState.Error:
                    IntegrationActionButton.Content = "Remove";
                    IntegrationActionButton.IsEnabled = status.PluginInstalled;
                    break;
                default:
                    IntegrationActionButton.Content = "Unavailable";
                    IntegrationActionButton.IsEnabled = false;
                    break;
            }

            UpdateFocusGraph();
            TryApplyEntryFocus();
        }

        private static int PresetIndexForFrameLimit(double value)
        {
            var rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
            // A fractional limit (for example 59.997) does not match an integer preset.
            if (Math.Abs(value - rounded) > 0.0005)
                return -1;

            switch (rounded)
            {
                case 0: return 0;
                case 30: return 1;
                case 40: return 2;
                case 60: return 3;
                case 90: return 4;
                case 120: return 5;
                case 144: return 6;
                case 165: return 7;
                case 240: return 8;
                case 360: return 9;
                default: return -1;
            }
        }

        private static int FrameLimitToMilli(double fps)
        {
            return (int)Math.Round(
                Math.Max(0, Math.Min(1000, fps)) * 1000,
                MidpointRounding.AwayFromZero);
        }

        private static int NormalizeWholeFrameLimitMilli(double newValue, int currentMilli)
        {
            // With the fine step off the slider snaps to whole FPS (SnapsTo=StepValues).
            // A fractional current value (for example 59.997 loaded from RTSS) would therefore
            // jump to 61 on the first Right press: 59.997 + 1 snaps to 61. A single step must
            // instead move to the adjacent whole FPS in the direction of the move (59.997 -> 60).
            // Larger jumps, such as a mouse drag, keep the value the user picked.
            var current = currentMilli / 1000.0;
            var delta = newValue - current;
            if (Math.Abs(delta) < 0.0005)
                return currentMilli;

            var whole = Math.Round(newValue, MidpointRounding.AwayFromZero);
            if (currentMilli % 1000 != 0 && Math.Abs(delta) < 1.5)
                whole = delta > 0 ? Math.Ceiling(current) : Math.Floor(current);
            whole = Math.Max(0, Math.Min(1000, whole));
            return (int)whole * 1000;
        }

        private string FormatFrameLimit(double fps)
        {
            if (fps <= 0)
                return "Unlimited";

            var format = FrameLimitFineToggle.IsOn ? "0.000" : "0.###";
            return fps.ToString(format, CultureInfo.InvariantCulture) + " FPS";
        }

        private string BuildRenderStatusKey(RtssStatus status)
        {
            if (status == null)
                return "<null>";

            return string.Join("|",
                status.Installed,
                status.Running,
                status.PluginInstalled,
                status.PluginConnected,
                status.PluginUpdateAvailable,
                status.IntegrationState,
                status.FrameLimit.HasValue ? FrameLimitToMilli(status.FrameLimit.Value) : -1,
                status.LimiterType,
                status.LimiterEnabled,
                status.OverlayVisible,
                status.OsdZoom,
                status.OsdPosition,
                status.PluginVersion ?? string.Empty,
                status.BundledPluginVersion ?? string.Empty,
                status.Detail ?? string.Empty,
                status.Profile ?? string.Empty,
                status.ActiveProfileHint ?? string.Empty,
                status.ProfileMissing ?? string.Empty,
                _selectedProfile ?? string.Empty,
                status.AvailableProfiles == null ? string.Empty : string.Join(",", status.AvailableProfiles));
        }

        private void SetControlAvailability(bool controllable)
        {
            ProfileComboBox.IsEnabled = controllable;
            FrameLimitSlider.IsEnabled = controllable;
            FrameLimitFineToggle.IsEnabled = controllable;
            FrameLimitPresetComboBox.IsEnabled = controllable;
            LimiterTypeComboBox.IsEnabled = controllable;
            LimiterEnabledToggle.IsEnabled = controllable;
            OverlayToggle.IsEnabled = controllable;
            OsdZoomSlider.IsEnabled = controllable;
            OsdPositionComboBox.IsEnabled = controllable;
        }

        private static int PositionComboIndex(RtssOsdPosition? position)
        {
            if (!position.HasValue)
                return -1;

            switch (position.Value)
            {
                case RtssOsdPosition.TopLeft: return 0;
                case RtssOsdPosition.TopCenter: return 1;
                case RtssOsdPosition.TopRight: return 2;
                case RtssOsdPosition.MiddleLeft: return 3;
                case RtssOsdPosition.MiddleRight: return 4;
                case RtssOsdPosition.BottomLeft: return 5;
                case RtssOsdPosition.BottomCenter: return 6;
                case RtssOsdPosition.BottomRight: return 7;
                default: return -1;
            }
        }

        private static string DisplayProfile(string profile)
        {
            return string.IsNullOrEmpty(profile) ? "Global" : profile;
        }

        private void SyncProfileComboBox(RtssStatus status)
        {
            var profiles = new List<string> { ProtocolConstants.GlobalProfile };
            if (status.AvailableProfiles != null)
            {
                foreach (var profile in status.AvailableProfiles)
                {
                    if (string.IsNullOrWhiteSpace(profile))
                        continue;
                    if (string.Equals(profile, "Global", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (ProfileExists(profiles, profile))
                        continue;
                    profiles.Add(profile);
                }
            }

            if (!ProfileExists(profiles, _selectedProfile))
            {
                _selectedProfile = ProtocolConstants.GlobalProfile;
                _manualProfileSelection = false;
            }

            var listChanged = profiles.Count != _profileList.Count;
            if (!listChanged)
            {
                for (var i = 0; i < profiles.Count; i++)
                {
                    if (!string.Equals(profiles[i], _profileList[i], StringComparison.Ordinal))
                    {
                        listChanged = true;
                        break;
                    }
                }
            }

            _syncingControls = true;
            try
            {
                if (listChanged)
                {
                    ProfileComboBox.Items.Clear();
                    foreach (var profile in profiles)
                    {
                        ProfileComboBox.Items.Add(new ComboBoxItem
                        {
                            Content = DisplayProfile(profile),
                            Tag = profile
                        });
                    }
                    _profileList = profiles;
                }

                var index = ProfileIndexOf(_selectedProfile);
                if (ProfileComboBox.SelectedIndex != index)
                    ProfileComboBox.SelectedIndex = index;
            }
            finally
            {
                _syncingControls = false;
            }
        }

        private int ProfileIndexOf(string profile)
        {
            for (var i = 0; i < ProfileComboBox.Items.Count; i++)
            {
                var item = ProfileComboBox.Items[i] as ComboBoxItem;
                var value = item?.Tag as string ?? string.Empty;
                if (string.Equals(value, profile, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private void UpdateProfileHintText(RtssStatus status)
        {
            if (status.ActiveProfileHint != null)
                _activeProfileHint = status.ActiveProfileHint;
            if (status.ProfileMissing != null)
                _profileMissing = status.ProfileMissing;

            if (!string.IsNullOrEmpty(_profileMissing))
            {
                ProfileHintText.Text = "Profile \"" + _profileMissing + "\" was not found in RTSS. Showing Global values.";
                return;
            }

            if (!status.Running || !status.PluginConnected)
            {
                ProfileHintText.Text = "The profile list is available once RTSS and the integration plugin are connected.";
                return;
            }

            var hint = _activeProfileHint ?? string.Empty;

            // Always state the scope and why it was chosen: "Auto" means the widget derived
            // it from the running game, "Manual" means the user overrode that choice.
            if (_manualProfileSelection)
            {
                ProfileHintText.Text = string.IsNullOrEmpty(hint)
                    ? "Manual · editing " + DisplayProfile(_selectedProfile) + ". No game detected."
                    : "Manual · editing " + DisplayProfile(_selectedProfile) + ". Detected: " + hint + ".";
                return;
            }

            if (string.IsNullOrEmpty(hint))
            {
                ProfileHintText.Text = "Auto · no game detected. Editing " + DisplayProfile(_selectedProfile) + ".";
                return;
            }

            ProfileHintText.Text = string.Equals(_selectedProfile, hint, StringComparison.OrdinalIgnoreCase)
                ? "Auto · detected game profile: " + hint + "."
                : "Auto · detected game profile: " + hint + ". Editing " + DisplayProfile(_selectedProfile) + ".";
        }

        private void CancelPendingProfileWrites()
        {
            ++_frameCommitGeneration;
            _frameCommitPending = false;
            ++_zoomCommitGeneration;
            _zoomCommitPending = false;
        }

        private async void ProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls)
                return;

            var item = ProfileComboBox.SelectedItem as ComboBoxItem;
            if (item == null)
                return;

            var profile = item.Tag as string ?? ProtocolConstants.GlobalProfile;
            if (string.Equals(profile, _selectedProfile, StringComparison.OrdinalIgnoreCase))
                return;

            _manualProfileSelection = true;
            _manualHintSnapshot = _activeProfileHint ?? string.Empty;
            CancelPendingProfileWrites();
            _selectedProfile = profile;

            if (_status != null)
            {
                // Do not leave values from the previous profile on screen while the new profile
                // is being read back.
                _status.FrameLimit = null;
                _status.OsdZoom = null;
                _status.OsdPosition = null;
                _status.LimiterType = null;
                ApplyStatus(_status);
            }

            for (var attempt = 0; attempt < 10
                && (_frameWriterRunning || _zoomWriterRunning || _pendingCommands > 0); attempt++)
            {
                await Task.Delay(150);
            }

            // RefreshStatusAsync refuses while a debounced/in-flight write is still running.
            // Retry a few times so the values of the newly selected profile are always loaded.
            var refreshed = await RefreshStatusAsync();
            for (var attempt = 0; !refreshed && attempt < 10 && IsSameProfile(profile, _selectedProfile); attempt++)
            {
                await Task.Delay(200);
                refreshed = await RefreshStatusAsync();
            }
        }

        private void UpdateFocusGraph()
        {
            // Only XYFocus neighbors are updated when status changes. The single programmatic
            // focus call in this page is the controller entry target, set once per show by
            // TryApplyEntryFocus; navigation itself is never redirected from input handlers.
            // When Install/Update is the blocking action, Refresh stays mouse/touch-clickable but is
            // removed from controller/tab focus. Down is anchored on Integration to neutralize a
            // duplicate ingress Down; Up stays native so the user can exit the widget normally.
            var integrationActionBlocking = _status != null
                && IntegrationActionButton.IsEnabled
                && (_status.IntegrationState == RtssIntegrationState.NotInstalled
                    || _status.IntegrationState == RtssIntegrationState.UpdateRequired
                    || _status.IntegrationState == RtssIntegrationState.Incompatible);

            RefreshButton.IsTabStop = !integrationActionBlocking;

            var ordered = new Control[]
            {
                ProfileComboBox,
                FrameLimitSlider,
                FrameLimitFineToggle,
                FrameLimitPresetComboBox,
                LimiterTypeComboBox,
                LimiterEnabledToggle,
                OverlayToggle,
                OsdZoomSlider,
                OsdPositionComboBox,
                RtssActionButton,
                IntegrationActionButton,
                RefreshButton
            };

            var enabled = new List<Control>();
            foreach (var control in ordered)
            {
                control.XYFocusUp = null;
                control.XYFocusDown = null;
                if (control.IsEnabled && control.Visibility == Visibility.Visible
                    && (!integrationActionBlocking || control != RefreshButton))
                {
                    enabled.Add(control);
                }
            }

            if (integrationActionBlocking)
            {
                // Keep Down anchored on the blocking action so a duplicate ingress Down cannot
                // advance to Refresh. Leave Up unset so native Game Bar navigation can exit the
                // widget normally instead of trapping focus on Install/Update.
                IntegrationActionButton.XYFocusDown = IntegrationActionButton;
                return;
            }

            for (var i = 0; i < enabled.Count; i++)
            {
                enabled[i].XYFocusUp = i > 0 ? enabled[i - 1] : null;
                enabled[i].XYFocusDown = i + 1 < enabled.Count ? enabled[i + 1] : null;
            }
        }

        // Game Bar's own ingress target is not reproducible across widget shows, so the widget
        // sets it explicitly once per show instead of relying on spatial placement.
        private void QueueEntryFocus()
        {
            _entryFocusPending = true;
            TryApplyEntryFocus();
        }

        private void TryApplyEntryFocus()
        {
            if (!_entryFocusPending || !_isLoaded || !IsCurrentlyVisible())
                return;

            var target = ResolveEntryFocusTarget();
            if (target == null)
            {
                // Controls are still disabled (helper starting or RTSS not running). ApplyStatus
                // calls this again after the next render enables them.
                return;
            }

            _entryFocusPending = false;
            var generation = _lifecycleGeneration;
            _ = DispatchLifecycleAsync("Widget.EntryFocus", generation, () =>
            {
                if (!_isLoaded || !IsCurrentlyVisible() || !target.IsEnabled)
                    return;
                target.Focus(FocusState.Programmatic);
            });
        }

        private Control ResolveEntryFocusTarget()
        {
            // The frame limiter is the practical first action because the profile is detected
            // automatically; the profile selector stays one Up away in the XY chain. When RTSS
            // controls are disabled, fall back to the action that unblocks the widget.
            if (FrameLimitSlider.IsEnabled && FrameLimitSlider.Visibility == Visibility.Visible)
                return FrameLimitSlider;

            foreach (var control in new[] { RtssActionButton, IntegrationActionButton, RefreshButton })
            {
                if (control.IsEnabled && control.Visibility == Visibility.Visible)
                    return control;
            }

            return null;
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshStatusAsync();
        }

        private async void RtssActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_status?.Installed != true)
                return;

            if (_status.Running)
            {
                await ExecuteCommandAsync(new RtssRequest { Command = RtssCommand.StopRtss }, null, "Closing RTSS…", false);
                await Task.Delay(350);
                await RefreshStatusAsync(false);
                return;
            }

            var minimized = await TryMinimizeWidgetAsync();
            try
            {
                await ExecuteCommandAsync(new RtssRequest { Command = RtssCommand.StartRtss }, null, "Starting RTSS…", false, 15000);
                await Task.Delay(900);
            }
            finally
            {
                if (minimized)
                    await TryRestoreWidgetAsync();
                await RefreshStatusAsync(false);
            }
        }

        private async void IntegrationActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_status == null)
                return;

            RtssCommand command;
            string title;
            string primary;
            string operation;
            string content;

            if (_status.IntegrationState == RtssIntegrationState.NotInstalled)
            {
                command = RtssCommand.InstallIntegration;
                title = "Install RTSS integration?";
                primary = "Continue";
                operation = "Waiting for Windows approval to install the RTSS integration…";
                content = "Windows will ask for administrator approval while this widget remains open. The setup copies only RTSSGameBarPlugin.dll into RTSS\\Plugins\\Client. RTSS is closed for the file operation; if another application immediately respawns RTSS during UAC, that raced instance may be terminated so the approved install can finish. No ACL, service or scheduled task is created.";
            }
            else if (_status.IntegrationState == RtssIntegrationState.UpdateRequired || _status.IntegrationState == RtssIntegrationState.Incompatible)
            {
                command = RtssCommand.UpdateIntegration;
                title = "Update RTSS integration?";
                primary = "Continue";
                operation = "Waiting for Windows approval to update the RTSS integration…";
                content = "Windows will ask for administrator approval while this widget remains open. The setup replaces only RTSSGameBarPlugin.dll. RTSS is closed for the file operation; if another application immediately respawns RTSS during UAC, that raced instance may be terminated so the approved update can finish.";
            }
            else if (_status.PluginInstalled)
            {
                command = RtssCommand.RemoveIntegration;
                title = "Remove RTSS integration?";
                primary = "Continue";
                operation = "Waiting for Windows approval to remove the RTSS integration…";
                content = "Windows will ask for administrator approval while this widget remains open. The setup removes only RTSSGameBarPlugin.dll. RTSS is closed for the file operation; if another application immediately respawns RTSS during UAC, that raced instance may be terminated so removal can finish. It does not modify RTSS profiles, ACLs, services or scheduled tasks.";
            }
            else
            {
                return;
            }

            var dialog = new ContentDialog
            {
                Title = title,
                Content = content,
                PrimaryButtonText = primary,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary
            };
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                return;

            var wasRunning = _status.Running;

            // When the integration plugin is connected, close RTSS gracefully before elevation.
            // If the plugin is unavailable (clean install, removed integration, incompatible/update
            // state), do not spend ~6 seconds on the non-elevated window-close fallback: the
            // approved elevated maintenance phase already re-checks and closes/race-proofs RTSS.
            if (wasRunning && _status.PluginConnected)
            {
                OperationText.Text = "Preparing RTSS…";
                try
                {
                    var prepare = await _pipeClient.SendAsync(new RtssRequest { Command = RtssCommand.StopRtss }, 5000);
                    if (prepare.Success)
                        await Task.Delay(250);
                }
                catch
                {
                    // Continue to elevation. The elevated maintenance phase re-checks RTSS
                    // after UAC and handles an Afterburner/race respawn before touching the DLL.
                }
                SetError(null);
            }

            var success = false;
            string operationError = null;
            try
            {
                // Keep the widget open. The helper captures Game Bar's foreground HWND and
                // supplies it to ShellExecuteEx so Windows can correctly own/position UAC.
                success = await ExecuteCommandAsync(new RtssRequest { Command = command }, null, operation, false, 95000);
                if (!success)
                    operationError = ErrorText.Text;
            }
            finally
            {
                // Restore the pre-operation RTSS state even when UAC is cancelled or the setup
                // reports a failure. Stopping RTSS is preparatory work and must never leave a
                // previously-running RTSS instance off merely because the file operation failed.
                if (wasRunning)
                {
                    OperationText.Text = "Restoring RTSS…";
                    try
                    {
                        await Task.Delay(220);
                        var restart = await _pipeClient.SendAsync(new RtssRequest { Command = RtssCommand.StartRtss }, 15000);
                        if (!restart.Success)
                        {
                            var restartError = restart.ErrorMessage ?? restart.ErrorCode ?? "RTSS restart failed.";
                            SetError(string.IsNullOrWhiteSpace(operationError)
                                ? restartError
                                : operationError + Environment.NewLine + "RTSS restore also failed: " + restartError);
                        }
                        else if (!success && !string.IsNullOrWhiteSpace(operationError))
                        {
                            SetError(operationError);
                        }
                        await Task.Delay(900);
                    }
                    catch (Exception ex)
                    {
                        SetError(string.IsNullOrWhiteSpace(operationError)
                            ? "RTSS restore failed: " + ex.Message
                            : operationError + Environment.NewLine + "RTSS restore also failed: " + ex.Message);
                    }
                }

                await Task.Delay(180);
                await RefreshStatusAsync(false);
                if (_pendingCommands == 0)
                    OperationText.Text = string.Empty;
            }
        }

        private async Task<bool> TryMinimizeWidgetAsync()
        {
            if (_widget == null)
                return false;

            try
            {
                await _widget.MinimizeAsync();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task TryRestoreWidgetAsync()
        {
            if (_widget == null)
                return;

            try
            {
                await _widget.RestoreAsync();
                await Task.Delay(220);
            }
            catch { }
        }

        private async void FrameLimitSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_syncingControls || _status?.FrameLimit == null || !FrameLimitSlider.IsEnabled)
                return;

            var value = Math.Max(0, Math.Min(1000, e.NewValue));
            // Normal mode snaps to whole FPS; the fine-step toggle enables thousandths.
            var currentMilli = (_frameCommitPending || _frameWriterRunning)
                ? _desiredFrameLimitMilli
                : FrameLimitToMilli(_status.FrameLimit.Value);
            var milli = FrameLimitFineToggle.IsOn
                ? (int)Math.Round(value * 1000, MidpointRounding.AwayFromZero)
                : NormalizeWholeFrameLimitMilli(value, currentMilli);
            await QueueFrameLimitAsync(milli);
        }

        private void FrameLimitFineToggle_Toggled(object sender, RoutedEventArgs e)
        {
            ApplyFrameLimitStep();
        }

        private void ApplyFrameLimitStep()
        {
            var fine = FrameLimitFineToggle.IsOn;
            FrameLimitSlider.StepFrequency = fine ? 0.001 : 1;
            FrameLimitSlider.SmallChange = fine ? 0.001 : 1;
            FrameLimitSlider.LargeChange = fine ? 0.01 : 10;

            if (_status?.FrameLimit == null)
                return;

            // Re-apply the exact value so switching modes does not snap or write anything.
            _syncingControls = true;
            try
            {
                FrameLimitSlider.Value = Math.Max(0, Math.Min(1000, _status.FrameLimit.Value));
            }
            finally
            {
                _syncingControls = false;
            }
            FrameLimitValueText.Text = FormatFrameLimit(_status.FrameLimit.Value);
        }

        private async void FrameLimitPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls || _status?.FrameLimit == null || !FrameLimitPresetComboBox.IsEnabled)
                return;

            var item = FrameLimitPresetComboBox.SelectedItem as ComboBoxItem;
            int fps;
            if (item != null && int.TryParse(item.Tag?.ToString(), out fps))
                await CommitFrameLimitImmediateAsync(fps * 1000);
        }

        private async void LimiterTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls || _status?.LimiterType == null || !LimiterTypeComboBox.IsEnabled)
                return;

            var selected = LimiterTypeComboBox.SelectedIndex;
            if (selected < 0 || selected > 3 || selected == (int)_status.LimiterType.Value)
                return;

            await SetLimiterTypeAsync((RtssLimiterType)selected);
        }

        private async void LimiterEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls || _status?.LimiterEnabled == null || !LimiterEnabledToggle.IsEnabled)
                return;
            if (LimiterEnabledToggle.IsOn == _status.LimiterEnabled.Value)
                return;

            await SetLimiterEnabledAsync(LimiterEnabledToggle.IsOn);
        }

        private async void OverlayToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls || _status?.OverlayVisible == null || !OverlayToggle.IsEnabled)
                return;
            if (OverlayToggle.IsOn == _status.OverlayVisible.Value)
                return;

            await SetOsdVisibleAsync(OverlayToggle.IsOn);
        }

        private async void OsdZoomSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_syncingControls || _status?.OsdZoom == null || !OsdZoomSlider.IsEnabled)
                return;

            var value = Math.Max(1, Math.Min(8, (int)Math.Round(e.NewValue)));
            await SetOsdZoomFromUiAsync(value);
        }

        private async void OsdPositionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls || _status == null || !OsdPositionComboBox.IsEnabled)
                return;

            var item = OsdPositionComboBox.SelectedItem as ComboBoxItem;
            int value;
            if (item == null || !int.TryParse(item.Tag?.ToString(), out value) || value < 0 || value > 7)
                return;

            var position = (RtssOsdPosition)value;
            if (_status.OsdPosition == position)
                return;

            await SetOsdPositionAsync(position);
        }

        private async Task QueueFrameLimitAsync(int milliFps)
        {
            if (_status?.FrameLimit == null || !FrameLimitSlider.IsEnabled)
                return;

            // While a write is pending/in flight, the UI's desired value is authoritative.
            // Never base a repeated Slider move on an older read-back that can arrive meanwhile.
            var current = (_frameCommitPending || _frameWriterRunning)
                ? _desiredFrameLimitMilli
                : FrameLimitToMilli(_status.FrameLimit.Value);
            var next = Math.Max(0, Math.Min(1000000, milliFps));
            if (next == current)
                return;

            _desiredFrameLimitMilli = next;
            _status.FrameLimit = next / 1000.0;
            ApplyStatus(_status);

            // Debounce physical repeat/drag bursts. UI changes immediately, but RTSS only gets
            // the latest requested value after the user pauses. A single writer serializes IPC.
            var generation = ++_frameCommitGeneration;
            _frameCommitPending = true;
            await Task.Delay(320);
            if (generation != _frameCommitGeneration)
                return;

            _frameCommitPending = false;
            await FlushFrameLimitAsync();
        }

        private async Task CommitFrameLimitImmediateAsync(int milliFps)
        {
            ++_frameCommitGeneration;
            _frameCommitPending = false;
            _desiredFrameLimitMilli = milliFps;
            if (_status != null)
            {
                _status.FrameLimit = milliFps / 1000.0;
                ApplyStatus(_status);
            }
            await FlushFrameLimitAsync();
        }

        private async Task FlushFrameLimitAsync()
        {
            if (_frameWriterRunning)
                return;

            _frameWriterRunning = true;
            try
            {
                var profile = _selectedProfile;
                // Latest-wins writer: at most one SetFrameLimit is in flight. If the user changes
                // the value during a write, keep showing the desired value and send the newest
                // value next (after its debounce has expired). Older responses never overwrite it.
                // The profile guard stops the loop if the user switches profile mid-write.
                while (!_frameCommitPending && IsSameProfile(profile, _selectedProfile) && _desiredFrameLimitMilli != _committedFrameLimitMilli)
                {
                    var target = _desiredFrameLimitMilli;
                    var success = await ExecuteCommandAsync(
                        new RtssRequest { Command = RtssCommand.SetFrameLimit, DoubleValue = target / 1000.0 },
                        null,
                        "Applying frame limit…",
                        false,
                        3000,
                        () => { });

                    if (!success)
                    {
                        ++_frameCommitGeneration;
                        _frameCommitPending = false;
                        _desiredFrameLimitMilli = _committedFrameLimitMilli;
                        if (_status != null)
                        {
                            _status.FrameLimit = _committedFrameLimitMilli / 1000.0;
                            ApplyStatus(_status);
                        }
                        break;
                    }

                    if (!IsSameProfile(profile, _selectedProfile))
                        break;

                    _committedFrameLimitMilli = target;
                    if (_status != null)
                    {
                        // A newer Slider value may have arrived while this target was being written.
                        _status.FrameLimit = _desiredFrameLimitMilli / 1000.0;
                        ApplyStatus(_status);
                    }
                }
            }
            finally
            {
                _frameWriterRunning = false;
            }
        }

        private async Task SetOsdZoomFromUiAsync(int value)
        {
            if (_status?.OsdZoom == null || !OsdZoomSlider.IsEnabled)
                return;

            var current = (_zoomCommitPending || _zoomWriterRunning)
                ? _desiredOsdZoom
                : _status.OsdZoom.Value;
            var next = Math.Max(1, Math.Min(8, value));
            if (next == current)
                return;

            _desiredOsdZoom = next;
            _status.OsdZoom = next;
            ApplyStatus(_status);

            var generation = ++_zoomCommitGeneration;
            _zoomCommitPending = true;
            await Task.Delay(180);
            if (generation != _zoomCommitGeneration)
                return;

            _zoomCommitPending = false;
            await FlushOsdZoomAsync();
        }

        private async Task FlushOsdZoomAsync()
        {
            if (_zoomWriterRunning)
                return;

            _zoomWriterRunning = true;
            try
            {
                var profile = _selectedProfile;
                while (!_zoomCommitPending && IsSameProfile(profile, _selectedProfile) && _desiredOsdZoom != _committedOsdZoom)
                {
                    var target = _desiredOsdZoom;
                    var success = await ExecuteCommandAsync(
                        new RtssRequest { Command = RtssCommand.SetOsdZoom, IntValue = target },
                        null,
                        "Applying OSD size…",
                        false,
                        3000,
                        () => { });

                    if (!success)
                    {
                        ++_zoomCommitGeneration;
                        _zoomCommitPending = false;
                        _desiredOsdZoom = _committedOsdZoom;
                        if (_status != null)
                        {
                            _status.OsdZoom = _committedOsdZoom;
                            ApplyStatus(_status);
                        }
                        break;
                    }

                    if (!IsSameProfile(profile, _selectedProfile))
                        break;

                    _committedOsdZoom = target;
                    if (_status != null)
                    {
                        _status.OsdZoom = _desiredOsdZoom;
                        ApplyStatus(_status);
                    }
                }
            }
            finally
            {
                _zoomWriterRunning = false;
            }
        }

        private async Task SetLimiterTypeAsync(RtssLimiterType limiterType)
        {
            if (_status?.LimiterType == null || !LimiterTypeComboBox.IsEnabled)
                return;
            if (_status.LimiterType.Value == limiterType)
                return;

            await ExecuteCommandAsync(
                new RtssRequest { Command = RtssCommand.SetLimiterType, IntValue = (int)limiterType },
                status => status.LimiterType = limiterType,
                "Applying limiter type…");
        }

        private async Task SetLimiterEnabledAsync(bool enabled)
        {
            await ExecuteCommandAsync(
                new RtssRequest { Command = RtssCommand.SetLimiterEnabled, BoolValue = enabled },
                status => status.LimiterEnabled = enabled,
                "Applying limiter state…");
        }

        private async Task SetOsdVisibleAsync(bool visible)
        {
            await ExecuteCommandAsync(
                new RtssRequest { Command = RtssCommand.SetOverlayVisible, BoolValue = visible },
                status => status.OverlayVisible = visible,
                "Applying OSD state…");
        }

        private async Task SetOsdPositionAsync(RtssOsdPosition position)
        {
            await ExecuteCommandAsync(
                new RtssRequest { Command = RtssCommand.SetOsdPosition, IntValue = (int)position },
                status => status.OsdPosition = position,
                "Applying OSD position…");
        }

        private async Task<bool> ExecuteCommandAsync(
            RtssRequest request,
            Action<RtssStatus> optimisticMutation,
            string operationText,
            bool applyReturnedStatus = true,
            int timeoutMs = 3500,
            Action rollbackOverride = null)
        {
            var profileAtSend = _selectedProfile;
            request.Profile = profileAtSend;

            var previous = CloneStatus(_status);
            if (_status != null && optimisticMutation != null)
            {
                optimisticMutation(_status);
                ApplyStatus(_status);
            }

            _pendingCommands++;
            OperationText.Text = operationText ?? string.Empty;
            SetError(null);
            try
            {
                var response = await _pipeClient.SendAsync(request, timeoutMs);
                if (!response.Success)
                    throw new InvalidOperationException(response.ErrorMessage ?? response.ErrorCode ?? "RTSS command failed.");

                if (applyReturnedStatus && response.Status != null)
                {
                    if (IsSameProfile(profileAtSend, _selectedProfile))
                    {
                        _status = response.Status;
                        CaptureCommittedValues(_status);
                        ApplyStatus(_status);
                    }
                    else
                    {
                        // The user switched profile while this write was in flight, so the
                        // values belong to the profile that was written and must be dropped.
                        // The profile list and the hint are not profile values, though, and
                        // would otherwise stay stale until the next explicit refresh.
                        MergeProfileIndependentStatus(response.Status);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                if (IsSameProfile(profileAtSend, _selectedProfile))
                {
                    if (rollbackOverride != null)
                        rollbackOverride();
                    else if (previous != null)
                    {
                        _status = previous;
                        ApplyStatus(_status);
                    }
                }
                SetError(ex.Message);
                return false;
            }
            finally
            {
                _pendingCommands = Math.Max(0, _pendingCommands - 1);
                if (_pendingCommands == 0)
                    OperationText.Text = string.Empty;
            }
        }

        private static bool IsSameProfile(string left, string right)
        {
            return string.Equals(left ?? ProtocolConstants.GlobalProfile, right ?? ProtocolConstants.GlobalProfile,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Copies the status fields that describe the RTSS plugin and its profile list rather
        /// than the values of one profile. Used when a write completed for a profile that is no
        /// longer selected: those values are discarded, but the profile list and the hint belong
        /// to the current view. ProfileMissing is deliberately not copied because it refers to
        /// the profile that was written, which is no longer the selected one.
        /// </summary>
        private void MergeProfileIndependentStatus(RtssStatus written)
        {
            if (_status == null || written == null)
                return;

            _status.AvailableProfiles = written.AvailableProfiles;
            _status.ActiveProfileHint = written.ActiveProfileHint;
            _status.PluginVersion = written.PluginVersion;
            _status.BundledPluginVersion = written.BundledPluginVersion;
            ApplyStatus(_status);
        }

        private void ResetScrollToTop()
        {
            if (WidgetScrollViewer == null)
                return;

            try
            {
                WidgetScrollViewer.ChangeView(null, 0.0, null, true);
            }
            catch
            {
                // Returning to the top is a convenience only; never fail activation for it.
            }
        }

        private void ApplyRequestedWidgetAppearance()
        {
            if (_widget == null || WidgetBackground == null)
                return;

            try
            {
                // The actual surface color comes from the same Game Bar/UWP theme resource used
                // by the other widget panels. RequestedTheme lets that resource resolve correctly.
                RequestedTheme = _widget.RequestedTheme;
            }
            catch
            {
                // Keep the current app theme if Game Bar does not expose a requested theme.
            }

            try
            {
                var opacity = _widget.RequestedOpacity;
                WidgetBackground.Opacity = Math.Max(0.0, Math.Min(1.0, opacity));
            }
            catch
            {
                WidgetBackground.Opacity = 1.0;
            }
        }

        private void HookWidgetAppearance()
        {
            if (_widget == null)
                return;

            if (!_widgetOpacityHooked)
            {
                try
                {
                    _widget.RequestedOpacityChanged += Widget_RequestedOpacityChanged;
                    _widgetOpacityHooked = true;
                }
                catch { }
            }

            if (!_widgetThemeHooked)
            {
                try
                {
                    _widget.RequestedThemeChanged += Widget_RequestedThemeChanged;
                    _widgetThemeHooked = true;
                }
                catch { }
            }

            ApplyRequestedWidgetAppearance();
        }

        private void UnhookWidgetAppearance()
        {
            if (_widget == null)
                return;

            if (_widgetOpacityHooked)
            {
                try
                {
                    _widget.RequestedOpacityChanged -= Widget_RequestedOpacityChanged;
                }
                catch { }
                _widgetOpacityHooked = false;
            }

            if (_widgetThemeHooked)
            {
                try
                {
                    _widget.RequestedThemeChanged -= Widget_RequestedThemeChanged;
                }
                catch { }
                _widgetThemeHooked = false;
            }
        }

        private void Widget_RequestedOpacityChanged(XboxGameBarWidget sender, object args)
        {
            var generation = _lifecycleGeneration;
            _ = DispatchLifecycleAsync("Widget.RequestedOpacityChanged", generation, ApplyRequestedWidgetAppearance);
        }

        private void Widget_RequestedThemeChanged(XboxGameBarWidget sender, object args)
        {
            var generation = _lifecycleGeneration;
            _ = DispatchLifecycleAsync("Widget.RequestedThemeChanged", generation, ApplyRequestedWidgetAppearance);
        }

        private void HookWindowVisibility()
        {
            // XboxGameBarWidget.Visible is the most precise signal for "the user can see this
            // widget now" because it combines Game Bar display mode, widget window state and
            // pinning. Use CoreWindow visibility only as a fallback if the Game Bar object is
            // unavailable for some reason.
            if (_widget != null)
            {
                if (!_widgetVisibilityHooked)
                {
                    try
                    {
                        _widget.VisibleChanged += Widget_VisibleChanged;
                        _widgetVisibilityHooked = true;
                    }
                    catch { }
                }

                if (_widgetVisibilityHooked)
                    return;
            }

            if (_coreWindowVisibilityHooked)
                return;
            try
            {
                Window.Current.CoreWindow.VisibilityChanged += CoreWindow_VisibilityChanged;
                _coreWindowVisibilityHooked = true;
            }
            catch { }
        }

        private void UnhookWindowVisibility()
        {
            if (_widgetVisibilityHooked && _widget != null)
            {
                try
                {
                    _widget.VisibleChanged -= Widget_VisibleChanged;
                }
                catch { }
            }
            _widgetVisibilityHooked = false;

            if (_coreWindowVisibilityHooked)
            {
                try
                {
                    Window.Current.CoreWindow.VisibilityChanged -= CoreWindow_VisibilityChanged;
                }
                catch { }
            }
            _coreWindowVisibilityHooked = false;
        }

        private void Widget_VisibleChanged(XboxGameBarWidget sender, object args)
        {
            // Do not retain or dereference the WinRT event sender after an asynchronous hop.
            // Game Bar can invalidate the COM wrapper while a low-priority dispatcher callback
            // is queued. Re-read the current state through the guarded widget accessor instead.
            var generation = _lifecycleGeneration;
            _ = DispatchLifecycleAsync("Widget.VisibleChanged", generation, () =>
            {
                HandleVisibilityChanged(IsCurrentlyVisible(), generation, "Widget.VisibleChanged");
            });
        }

        private void CoreWindow_VisibilityChanged(CoreWindow sender, VisibilityChangedEventArgs args)
        {
            bool visible;
            try
            {
                // VisibilityChangedEventArgs is a WinRT object too. Snapshot the primitive value
                // synchronously so the object never crosses the dispatcher boundary.
                visible = args != null && args.Visible;
            }
            catch (Exception ex)
            {
                LogLifecycleException("CoreWindow.VisibilityChanged.ReadVisible", ex);
                return;
            }

            var generation = _lifecycleGeneration;
            _ = DispatchLifecycleAsync("CoreWindow.VisibilityChanged", generation, () =>
            {
                HandleVisibilityChanged(visible, generation, "CoreWindow.VisibilityChanged");
            });
        }

        private void HandleVisibilityChanged(bool visible, int generation, string source)
        {
            var becameVisible = visible && !_visibleState;
            _visibleState = visible;

            ConfigureRefreshTimer(visible);
            if (!visible)
                return;

            if (becameVisible)
                QueueEntryFocus();

            ResetScrollToTop();
            _ = ObserveLifecycleTaskAsync(source + ".Refresh", generation, RefreshStatusAsync(false));
        }

        private void ConfigureRefreshTimerForCurrentVisibility()
        {
            ConfigureRefreshTimer(IsCurrentlyVisible());
        }

        private void ConfigureRefreshTimer(bool visible)
        {
            if (!visible)
            {
                _refreshTimer.Stop();
                return;
            }

            _refreshTimer.Interval = VisibleRefreshInterval;
            _refreshTimer.Start();
        }

        private bool IsLifecycleCurrent(int generation)
        {
            return _isLoaded && generation == _lifecycleGeneration;
        }

        private async Task DispatchLifecycleAsync(string source, int generation, Action action)
        {
            if (!IsLifecycleCurrent(generation))
                return;

            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    if (!IsLifecycleCurrent(generation))
                        return;

                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        LogLifecycleException(source + ".Callback", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                LogLifecycleException(source + ".Dispatch", ex);
            }
        }

        private async Task ObserveLifecycleTaskAsync(string source, int generation, Task task)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                LogLifecycleException(source, ex);
                if (IsLifecycleCurrent(generation))
                {
                    try { _refreshTimer.Stop(); }
                    catch { }
                }
            }
        }

        private void LogLifecycleException(string source, Exception ex)
        {
            try
            {
                var entry = string.Format(
                    "{0:O} [ERROR] {1} generation={2} loaded={3} hresult=0x{4:X8} type={5} message={6}{7}{8}{7}",
                    DateTimeOffset.Now,
                    source ?? "Lifecycle",
                    _lifecycleGeneration,
                    _isLoaded,
                    ex?.HResult ?? 0,
                    ex?.GetType().FullName ?? "<null>",
                    ex?.Message ?? string.Empty,
                    Environment.NewLine,
                    ex?.ToString() ?? string.Empty);

                lock (LifecycleLogLock)
                {
                    var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, LifecycleLogFileName);
                    File.AppendAllText(path, entry);
                }
            }
            catch
            {
                // Diagnostics must never become another failure path during Game Bar teardown.
            }
        }

        private bool IsCurrentlyVisible()
        {
            if (_widget != null)
            {
                try { return _widget.Visible; }
                catch (Exception ex)
                {
                    // If Game Bar invalidates the WinRT wrapper while the Page is still alive,
                    // record the first failure for this lifecycle generation and fall back to
                    // CoreWindow visibility instead of allowing the COM error to escape.
                    if (_loggedVisibilityReadErrorGeneration != _lifecycleGeneration)
                    {
                        _loggedVisibilityReadErrorGeneration = _lifecycleGeneration;
                        LogLifecycleException("IsCurrentlyVisible.WidgetVisible", ex);
                    }
                }
            }

            try
            {
                var coreWindow = Window.Current?.CoreWindow;
                return coreWindow != null && coreWindow.Visible;
            }
            catch
            {
                return false;
            }
        }

        private static Color IntegrationLedColor(RtssIntegrationState state)
        {
            switch (state)
            {
                case RtssIntegrationState.Connected:
                    return LedGreenColor;
                case RtssIntegrationState.UpdateRequired:
                case RtssIntegrationState.Disabled:
                case RtssIntegrationState.Incompatible:
                    return LedAmberColor;
                case RtssIntegrationState.Error:
                case RtssIntegrationState.RtssNotInstalled:
                    return LedRedColor;
                default:
                    return LedGrayColor;
            }
        }

        private static RtssStatus CloneStatus(RtssStatus source)
        {
            if (source == null)
                return null;
            return new RtssStatus
            {
                Installed = source.Installed,
                Running = source.Running,
                FrameLimit = source.FrameLimit,
                LimiterEnabled = source.LimiterEnabled,
                OverlayVisible = source.OverlayVisible,
                Detail = source.Detail,
                LimiterType = source.LimiterType,
                PluginInstalled = source.PluginInstalled,
                PluginConnected = source.PluginConnected,
                OsdZoom = source.OsdZoom,
                OsdPosition = source.OsdPosition,
                PluginUpdateAvailable = source.PluginUpdateAvailable,
                IntegrationState = source.IntegrationState,
                PluginVersion = source.PluginVersion,
                BundledPluginVersion = source.BundledPluginVersion,
                // The profile fields must survive a rollback. Without them ApplyStatus would
                // rebuild the selector from a null list and silently fall back to Global.
                Profile = source.Profile,
                AvailableProfiles = source.AvailableProfiles == null ? null : (string[])source.AvailableProfiles.Clone(),
                ActiveProfileHint = source.ActiveProfileHint,
                ProfileMissing = source.ProfileMissing
            };
        }

        private static string IntegrationStateDisplayName(RtssIntegrationState state)
        {
            switch (state)
            {
                case RtssIntegrationState.RtssNotInstalled: return "RTSS missing";
                case RtssIntegrationState.NotInstalled: return "Not installed";
                case RtssIntegrationState.UpdateRequired: return "Update required";
                case RtssIntegrationState.RtssStopped: return "Ready";
                case RtssIntegrationState.Disabled: return "Disabled";
                case RtssIntegrationState.Incompatible: return "Incompatible";
                case RtssIntegrationState.Connected: return "Connected";
                case RtssIntegrationState.Error: return "Error";
                default: return "Unknown";
            }
        }

        private void SetError(string message)
        {
            ErrorText.Text = message ?? string.Empty;
        }
    }
}
