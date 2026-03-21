using LegionGo;
using LegionGoLibrary;
using Microsoft.Win32;
using NLog;
using Shared.Enums;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.AppService;
using Windows.Foundation.Collections;
using XboxGamingBarHelper.Core;

namespace XboxGamingBarHelper.Legion
{
    /// <summary>
    /// Manager for Legion Go hardware features including controller RGB, touchpad, and performance modes.
    /// </summary>
    internal class LegionManager : Manager
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // Legion Go services
        private LegionControllerService controllerService;
        private LenovoWMIService wmiService;

        // Device detection
        private bool isLegionGoDetected = false;
        private bool isControllerConnected = false;

        // Current settings state (cached)
        private bool touchpadEnabled = true;
        private int lightMode = 1; // Solid
        private string lightColor = "#FFFFFF";
        private int lightBrightness = 100;
        private int lightSpeed = 50; // 0-100, default 50%
        private int performanceMode = 2; // Balanced

        /// <summary>
        /// Gets the current performance mode (Quiet=1, Balanced=2, Performance=3, Custom=255).
        /// </summary>
        public int CurrentPerformanceMode => performanceMode;

        /// <summary>
        /// Gets the display name for a performance mode value.
        /// </summary>
        public static string GetPerformanceModeName(int mode)
        {
            return mode switch
            {
                1 => "Quiet Mode",
                2 => "Balanced Mode",
                3 => "Performance Mode",
                255 => "Custom",
                _ => $"Mode {mode}"
            };
        }
        private int customTDPSlow = 15;
        private int customTDPFast = 25;
        private int customTDPPeak = 35;
        private bool fanFullSpeed = false;
        private bool gyroEnabled = true;
        private int vibrationLevel = 2; // Medium
        private bool powerLightEnabled = true;
        private bool chargeLimitEnabled = false;

        // Controller remapping state (cached)
        private bool nintendoLayoutEnabled = false;
        private int vibrationMode = 1; // FPS

        // Fan speed (RPM)
        private int cpuFanSpeed = 0;

        // TDP reapply timer (used when switching to Custom mode)
        private System.Timers.Timer tdpReapplyTimer;
        private int pendingTdpSlow;
        private int pendingTdpFast;
        private int pendingTdpPeak;

        // Cooldown to prevent RefreshTDPValuesFromDevice from overwriting recently-set values
        private DateTime lastTdpSetTime = DateTime.MinValue;
        private const int TDP_REFRESH_COOLDOWN_MS = 3000; // 3 seconds cooldown after setting TDP

        // Rate-limiting for fan speed refresh (WMI calls are CPU-expensive)
        private DateTime lastFanSpeedRefresh = DateTime.MinValue;
        private const int FAN_SPEED_REFRESH_INTERVAL_MS = 2000; // Refresh fan speed every 2 seconds
        private DateTime lastTdpRefresh = DateTime.MinValue;
        private const int TDP_REFRESH_INTERVAL_MS = 2000; // Refresh Legion custom TDP readback every 2 seconds
        private DateTime lastConflictRefresh = DateTime.MinValue;
        private const int CONFLICT_REFRESH_INTERVAL_MS = 3000;
        private DateTime lastConflictSuppressionAttempt = DateTime.MinValue;
        private const int CONFLICT_SUPPRESSION_INTERVAL_MS = 1500;
        private string legionConflictProcesses = "";
        private bool suppressLegionConflicts = false;
        private int controllerStateReapplyGeneration = 0;
        private static readonly int[] ControllerStateReapplyDelaysMs = { 0, 750, 2000, 5000 };
        private static readonly string[] KnownLegionConflictServiceNames =
        {
            "ImControllerService",
            "LSService",
            "LegionService",
            "UDCService",
            "UDClientService",
            "LenovoVantageService"
        };
        private LegionGoController specialButtonMonitorController;
        private CancellationTokenSource specialButtonMonitorCancellation;
        private Task specialButtonMonitorTask;
        private readonly object specialButtonMonitorLock = new object();
        private readonly HashSet<LegionSpecialButton> specialButtonsDown = new HashSet<LegionSpecialButton>();
        private readonly Dictionary<LegionSpecialButton, DateTime> specialButtonLastTriggered = new Dictionary<LegionSpecialButton, DateTime>();
        private static readonly TimeSpan SpecialButtonDebounce = TimeSpan.FromMilliseconds(600);
        private static readonly TimeSpan SpecialButtonActionCoalesceWindow = TimeSpan.FromMilliseconds(140);
        private static readonly int[] SpecialButtonConflictCleanupDelaysMs = { 0, 600, 1800, 4500 };
        private static readonly int[] CommonTweaksRestoreDelaysMs = { 500, 1500 };
        private static readonly int[] GameBarOpenDelaysMs = { 0 };
        private readonly object specialButtonActionLock = new object();
        private CancellationTokenSource specialButtonActionCts;
        private LegionSpecialButton? pendingSpecialButtonAction = null;
        private static readonly string[] KnownLegionConflictImagePatterns =
        {
            "Legion*.exe",
            "LS*.exe",
            "Space*.exe",
            "LenovoLegion*.exe",
            "Lenovo*.exe"
        };
        private static readonly string[] KnownLegionStartupTokens =
        {
            "legion",
            "legion space",
            "lslauncher",
            "lsdaemon",
            "spaceagent",
            "lenovo"
        };

        // Startup grace period to ignore LegionCustomTDP slider sync during widget startup
        // The main TDP slider calls SetCustomTDP which syncs all 3 values, so we don't want
        // the widget's stale cached values to override them
        private DateTime startupTime;
        private const int STARTUP_GRACE_PERIOD_MS = 5000; // 5 seconds after manager init

        private enum LegionSpecialButton
        {
            QuickMenu,
            LegionSpace,
            ShowDesktop,
            AppSwitch
        }

        private enum LegionSpecialButtonAction
        {
            Disabled = 0,
            OpenCommonTweaks = 1,
            OpenGameBar = 2,
            ShowDesktop = 3,
            AppSwitch = 4
        }

        // Performance mode debouncing to prevent queue buildup from rapid mode changes
        private System.Threading.Timer performanceModeDebounceTimer;
        private int pendingPerformanceMode = -1; // -1 means no pending mode
        private readonly object performanceModeDebounceLock = new object();
        private const int PERFORMANCE_MODE_DEBOUNCE_MS = 150;

        // Properties
        public readonly LegionGoDetectedProperty LegionGoDetected;
        public readonly LegionTouchpadEnabledProperty LegionTouchpadEnabled;
        public readonly LegionLightModeProperty LegionLightMode;
        public readonly LegionLightColorProperty LegionLightColor;
        public readonly LegionLightBrightnessProperty LegionLightBrightness;
        public readonly LegionLightSpeedProperty LegionLightSpeed;
        public readonly LegionPerformanceModeProperty LegionPerformanceMode;
        public readonly LegionCustomTDPSlowProperty LegionCustomTDPSlow;
        public readonly LegionCustomTDPFastProperty LegionCustomTDPFast;
        public readonly LegionCustomTDPPeakProperty LegionCustomTDPPeak;
        public readonly LegionFanFullSpeedProperty LegionFanFullSpeed;
        public readonly LegionGyroEnabledProperty LegionGyroEnabled;
        public readonly LegionVibrationProperty LegionVibration;
        public readonly LegionPowerLightProperty LegionPowerLight;
        public readonly LegionChargeLimitProperty LegionChargeLimit;

        // Controller remapping properties
        public readonly LegionButtonY1Property LegionButtonY1;
        public readonly LegionButtonY2Property LegionButtonY2;
        public readonly LegionButtonY3Property LegionButtonY3;
        public readonly LegionButtonM1Property LegionButtonM1;
        public readonly LegionButtonM2Property LegionButtonM2;
        public readonly LegionButtonM3Property LegionButtonM3;
        public readonly LegionNintendoLayoutProperty LegionNintendoLayout;
        public readonly LegionVibrationModeProperty LegionVibrationMode;
        public readonly LegionControllerProfileEnabledProperty LegionControllerProfileEnabled;

        // Gyro settings properties (per-game profile)
        public readonly LegionGyroTargetProperty LegionGyroTarget;
        public readonly LegionGyroSensitivityXProperty LegionGyroSensitivityX;
        public readonly LegionGyroSensitivityYProperty LegionGyroSensitivityY;
        public readonly LegionGyroInvertXProperty LegionGyroInvertX;
        public readonly LegionGyroInvertYProperty LegionGyroInvertY;
        public readonly LegionGyroMappingTypeProperty LegionGyroMappingType;
        public readonly LegionGyroActivationModeProperty LegionGyroActivationMode;
        public readonly LegionGyroActivationButtonProperty LegionGyroActivationButton;

        // Advanced gyro properties (per-game profile)
        public readonly LegionGyroDeadzoneProperty LegionGyroDeadzone;

        // Stick deadzone properties (per-game profile)
        public readonly LegionLeftStickDeadzoneProperty LegionLeftStickDeadzone;
        public readonly LegionRightStickDeadzoneProperty LegionRightStickDeadzone;

        // Touchpad vibration property (GLOBAL setting)
        public readonly LegionTouchpadVibrationProperty LegionTouchpadVibration;

        // Joystick as mouse properties (per-game profile)
        public readonly LegionJoystickAsMouseModeProperty LegionJoystickAsMouseMode;
        public readonly LegionJoystickMouseSensProperty LegionJoystickMouseSens;

        // Gamepad button mapping (per-game profile)
        public readonly LegionGamepadMappingProperty LegionGamepadMapping;

        // Desktop controls preset (per-game profile state tracking)
        public readonly LegionDesktopControlsProperty LegionDesktopControls;
        public readonly LegionConflictProcessesProperty LegionConflictProcesses;
        public readonly LegionTerminateConflictingSoftwareProperty LegionTerminateConflictingSoftware;

        public LegionManager(AppServiceConnection connection) : base(connection)
        {
            Logger.Info("Initializing Legion Manager...");

            // Record startup time for grace period
            startupTime = DateTime.Now;

            // Try to detect Legion Go device
            DetectLegionGo();

            // Initialize properties (pass this as manager)
            LegionGoDetected = new LegionGoDetectedProperty(isLegionGoDetected, this);
            LegionTouchpadEnabled = new LegionTouchpadEnabledProperty(touchpadEnabled, this);
            LegionLightMode = new LegionLightModeProperty(lightMode, this);
            LegionLightColor = new LegionLightColorProperty(lightColor, this);
            LegionLightBrightness = new LegionLightBrightnessProperty(lightBrightness, this);
            LegionLightSpeed = new LegionLightSpeedProperty(lightSpeed, this);
            LegionPerformanceMode = new LegionPerformanceModeProperty(performanceMode, this);
            LegionCustomTDPSlow = new LegionCustomTDPSlowProperty(customTDPSlow, this);
            LegionCustomTDPFast = new LegionCustomTDPFastProperty(customTDPFast, this);
            LegionCustomTDPPeak = new LegionCustomTDPPeakProperty(customTDPPeak, this);
            LegionFanFullSpeed = new LegionFanFullSpeedProperty(fanFullSpeed, this);
            LegionGyroEnabled = new LegionGyroEnabledProperty(gyroEnabled, this);
            LegionVibration = new LegionVibrationProperty(vibrationLevel, this);
            LegionPowerLight = new LegionPowerLightProperty(powerLightEnabled, this);
            LegionChargeLimit = new LegionChargeLimitProperty(chargeLimitEnabled, this);
            LegionConflictProcesses = new LegionConflictProcessesProperty(legionConflictProcesses, this);
            LegionTerminateConflictingSoftware = new LegionTerminateConflictingSoftwareProperty("", this);

            // Initialize controller remapping properties (JSON ButtonMapping format)
            LegionButtonY1 = new LegionButtonY1Property("", this);
            LegionButtonY2 = new LegionButtonY2Property("", this);
            LegionButtonY3 = new LegionButtonY3Property("", this);
            LegionButtonM1 = new LegionButtonM1Property("", this);
            LegionButtonM2 = new LegionButtonM2Property("", this);
            LegionButtonM3 = new LegionButtonM3Property("", this);
            LegionNintendoLayout = new LegionNintendoLayoutProperty(nintendoLayoutEnabled, this);
            LegionVibrationMode = new LegionVibrationModeProperty(vibrationMode, this);
            LegionControllerProfileEnabled = new LegionControllerProfileEnabledProperty(false, this);

            // Initialize gyro settings properties
            LegionGyroTarget = new LegionGyroTargetProperty(gyroTarget, this);
            LegionGyroSensitivityX = new LegionGyroSensitivityXProperty(gyroSensitivityX, this);
            LegionGyroSensitivityY = new LegionGyroSensitivityYProperty(gyroSensitivityY, this);
            LegionGyroInvertX = new LegionGyroInvertXProperty(gyroInvertX, this);
            LegionGyroInvertY = new LegionGyroInvertYProperty(gyroInvertY, this);
            LegionGyroMappingType = new LegionGyroMappingTypeProperty(gyroMappingType, this);
            LegionGyroActivationMode = new LegionGyroActivationModeProperty(gyroActivationMode, this);
            LegionGyroActivationButton = new LegionGyroActivationButtonProperty(gyroActivationButton, this);

            // Initialize advanced gyro properties
            LegionGyroDeadzone = new LegionGyroDeadzoneProperty(gyroDeadzone, this);

            // Initialize stick deadzone properties
            LegionLeftStickDeadzone = new LegionLeftStickDeadzoneProperty(leftStickDeadzone, this);
            LegionRightStickDeadzone = new LegionRightStickDeadzoneProperty(rightStickDeadzone, this);

            // Initialize touchpad vibration property (GLOBAL setting)
            LegionTouchpadVibration = new LegionTouchpadVibrationProperty(touchpadVibration, this);

            // Initialize joystick as mouse properties (per-game profile)
            LegionJoystickAsMouseMode = new LegionJoystickAsMouseModeProperty(joystickAsMouseMode, this);
            LegionJoystickMouseSens = new LegionJoystickMouseSensProperty(joystickMouseSens, this);

            // Initialize gamepad button mapping property (per-game profile)
            LegionGamepadMapping = new LegionGamepadMappingProperty("", this);

            // Initialize desktop controls property (per-game profile state tracking)
            LegionDesktopControls = new LegionDesktopControlsProperty(false, this);

            if (isLegionGoDetected)
            {
                // Read current performance mode and TDP values
                ReadCurrentPerformanceMode();
                ReadCurrentTDPValues();

                // Update properties with the values read from device
                // Use silent update to avoid triggering WMI calls back
                LegionPerformanceMode.SetValueSilent(performanceMode);
                LegionCustomTDPSlow.SetValueSilent(customTDPSlow);
                LegionCustomTDPFast.SetValueSilent(customTDPFast);
                LegionCustomTDPPeak.SetValueSilent(customTDPPeak);
                LegionFanFullSpeed.SetValueSilent(fanFullSpeed);
            }

            Logger.Info($"Legion Manager initialized. Legion Go detected: {isLegionGoDetected}");
            StartSpecialButtonMonitorIfNeeded();
        }

        private void DetectLegionGo()
        {
            try
            {
                // Try WMI detection first (works even without controllers attached)
                wmiService = new LenovoWMIService();
                var classes = wmiService.ListWMIClasses();

                if (classes.Success && classes.Classes != null)
                {
                    // Check for Legion Go specific WMI classes
                    foreach (var className in classes.Classes)
                    {
                        if (className.Contains("GAMEZONE") || className.Contains("LEGION"))
                        {
                            Logger.Info($"Found Lenovo WMI class: {className}");
                            isLegionGoDetected = true;
                        }
                    }
                }

                // Try to connect to controller service
                controllerService = new LegionControllerService();
                var connectResult = controllerService.Connect();

                if (connectResult.Success)
                {
                    isControllerConnected = true;
                    isLegionGoDetected = true;
                    Logger.Info($"Legion Go controller connected: {connectResult.Message}");
                }
                else
                {
                    Logger.Info($"Legion Go controller not connected: {connectResult.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error detecting Legion Go: {ex.Message}");
                isLegionGoDetected = false;
            }
        }

        private void ReadCurrentPerformanceMode()
        {
            try
            {
                if (wmiService != null)
                {
                    var result = wmiService.GetSmartFanMode();
                    if (result.Success && result.Result.HasValue)
                    {
                        performanceMode = (int)result.Result.Value;
                        Logger.Info($"Current performance mode: {result.Result.Value}");
                    }

                    var fanFullResult = wmiService.GetFanFullSpeed();
                    if (fanFullResult.Success && fanFullResult.Result.HasValue)
                    {
                        fanFullSpeed = fanFullResult.Result.Value == 1;
                        Logger.Info($"Fan full speed: {fanFullSpeed}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error reading performance mode: {ex.Message}");
            }
        }

        private void ReadCurrentTDPValues()
        {
            try
            {
                if (wmiService != null)
                {
                    var slowResult = wmiService.GetCPUShortTermPowerLimit();
                    if (slowResult.Success && slowResult.Result.HasValue)
                    {
                        customTDPSlow = slowResult.Result.Value;
                        Logger.Info($"Current Slow TDP (SPL): {customTDPSlow}W");
                    }

                    var fastResult = wmiService.GetCPULongTermPowerLimit();
                    if (fastResult.Success && fastResult.Result.HasValue)
                    {
                        customTDPFast = fastResult.Result.Value;
                        Logger.Info($"Current Fast TDP (SPPL): {customTDPFast}W");
                    }

                    var peakResult = wmiService.GetCPUPeakPowerLimit();
                    if (peakResult.Success && peakResult.Result.HasValue)
                    {
                        customTDPPeak = peakResult.Result.Value;
                        Logger.Info($"Current Peak TDP (FPPT): {customTDPPeak}W");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error reading TDP values: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets the current TDP values.
        /// In Custom mode, refreshes cached values from device before returning them.
        /// Returns (slow/SPL, fast/SPPL, peak/FPPT) or null values if not available.
        /// </summary>
        public (int? slow, int? fast, int? peak) GetCurrentTDPValues()
        {
            if (performanceMode == 255)
            {
                RefreshTDPValuesFromDevice();
                return (customTDPSlow, customTDPFast, customTDPPeak);
            }

            int? slow = null, fast = null, peak = null;

            try
            {
                if (wmiService != null)
                {
                    var slowResult = wmiService.GetCPUShortTermPowerLimit();
                    if (slowResult.Success && slowResult.Result.HasValue)
                    {
                        slow = slowResult.Result.Value;
                    }

                    var fastResult = wmiService.GetCPULongTermPowerLimit();
                    if (fastResult.Success && fastResult.Result.HasValue)
                    {
                        fast = fastResult.Result.Value;
                    }

                    var peakResult = wmiService.GetCPUPeakPowerLimit();
                    if (peakResult.Success && peakResult.Result.HasValue)
                    {
                        peak = peakResult.Result.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error getting TDP values: {ex.Message}");
            }

            return (slow, fast, peak);
        }

        public void SetTouchpadEnabled(bool enabled)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set touchpad: controller not connected");
                return;
            }

            try
            {
                var result = controllerService.SetTouchpadEnabled(enabled);
                if (result.Success)
                {
                    touchpadEnabled = enabled;
                    Logger.Info($"Touchpad {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error($"Failed to set touchpad: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting touchpad: {ex.Message}");
            }
        }

        public void SetLightMode(int mode)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set light mode: controller not connected");
                return;
            }

            try
            {
                // Parse current color
                ParseHexColor(lightColor, out byte r, out byte g, out byte b);

                RgbMode rgbMode = (RgbMode)mode;
                var result = controllerService.SetStickLightMode(rgbMode, r, g, b, lightBrightness / 100f, lightSpeed / 100f);
                if (result.Success)
                {
                    lightMode = mode;
                    Logger.Info($"Light mode set to {rgbMode}");
                }
                else
                {
                    Logger.Error($"Failed to set light mode: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting light mode: {ex.Message}");
            }
        }

        public void SetLightColor(string hexColor)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set light color: controller not connected");
                return;
            }

            try
            {
                ParseHexColor(hexColor, out byte r, out byte g, out byte b);

                RgbMode rgbMode = (RgbMode)lightMode;
                var result = controllerService.SetStickLightMode(rgbMode, r, g, b, lightBrightness / 100f, lightSpeed / 100f);
                if (result.Success)
                {
                    lightColor = hexColor;
                    Logger.Info($"Light color set to {hexColor}");
                }
                else
                {
                    Logger.Error($"Failed to set light color: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting light color: {ex.Message}");
            }
        }

        private void ParseHexColor(string hexColor, out byte r, out byte g, out byte b)
        {
            // Default to white
            r = 255; g = 255; b = 255;

            if (string.IsNullOrEmpty(hexColor)) return;

            // Remove # if present
            string hex = hexColor.TrimStart('#');

            if (hex.Length == 6)
            {
                r = Convert.ToByte(hex.Substring(0, 2), 16);
                g = Convert.ToByte(hex.Substring(2, 2), 16);
                b = Convert.ToByte(hex.Substring(4, 2), 16);
            }
        }

        public void SetLightBrightness(int brightness)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set light brightness: controller not connected");
                return;
            }

            try
            {
                brightness = Math.Max(0, Math.Min(100, brightness));
                ParseHexColor(lightColor, out byte r, out byte g, out byte b);

                RgbMode rgbMode = (RgbMode)lightMode;
                var result = controllerService.SetStickLightMode(rgbMode, r, g, b, brightness / 100f, lightSpeed / 100f);
                if (result.Success)
                {
                    lightBrightness = brightness;
                    Logger.Info($"Light brightness set to {brightness}%");
                }
                else
                {
                    Logger.Error($"Failed to set light brightness: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting light brightness: {ex.Message}");
            }
        }

        public void SetLightSpeed(int speed)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set light speed: controller not connected");
                return;
            }

            try
            {
                speed = Math.Max(0, Math.Min(100, speed));
                ParseHexColor(lightColor, out byte r, out byte g, out byte b);

                RgbMode rgbMode = (RgbMode)lightMode;
                var result = controllerService.SetStickLightMode(rgbMode, r, g, b, lightBrightness / 100f, speed / 100f);
                if (result.Success)
                {
                    lightSpeed = speed;
                    Logger.Info($"Light speed set to {speed}%");
                }
                else
                {
                    Logger.Error($"Failed to set light speed: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting light speed: {ex.Message}");
            }
        }

        public void SetPerformanceMode(int mode)
        {
            // Debounce rapid mode changes to prevent queue buildup
            lock (performanceModeDebounceLock)
            {
                pendingPerformanceMode = mode;

                // Update cached mode immediately so SetCustomTDP knows our intended mode
                // This prevents race conditions where TDP is skipped because mode hasn't changed yet
                performanceMode = mode;

                // Cancel existing timer and start a new one
                performanceModeDebounceTimer?.Dispose();
                performanceModeDebounceTimer = new System.Threading.Timer(
                    _ => ApplyPendingPerformanceMode(),
                    null,
                    PERFORMANCE_MODE_DEBOUNCE_MS,
                    System.Threading.Timeout.Infinite // Don't repeat
                );

                Logger.Debug($"SetPerformanceMode: Debouncing mode change to {mode} (will apply in {PERFORMANCE_MODE_DEBOUNCE_MS}ms if no new changes)");
            }
        }

        /// <summary>
        /// Called by the debounce timer to apply the pending performance mode.
        /// </summary>
        private void ApplyPendingPerformanceMode()
        {
            int modeToApply;
            lock (performanceModeDebounceLock)
            {
                if (pendingPerformanceMode < 0)
                {
                    return; // No pending mode
                }
                modeToApply = pendingPerformanceMode;
                pendingPerformanceMode = -1; // Clear pending
            }

            ApplyPerformanceModeInternal(modeToApply);
        }

        /// <summary>
        /// Internal method that actually applies the performance mode via WMI.
        /// Called after debouncing completes.
        /// Note: performanceMode is already set optimistically in SetPerformanceMode.
        /// We only need to revert it here if the WMI call fails.
        /// </summary>
        private void ApplyPerformanceModeInternal(int mode)
        {
            if (wmiService == null)
            {
                Logger.Warn("Cannot set performance mode: WMI service not available");
                return;
            }

            try
            {
                TdpMode tdpMode = (TdpMode)mode;
                var result = wmiService.SetSmartFanMode(tdpMode);
                if (result.Success)
                {
                    // Mode was already set optimistically, just log success
                    Logger.Info($"Performance mode set to {tdpMode}");
                }
                else
                {
                    Logger.Error($"Failed to set performance mode: {result.Message}");
                    // Note: We don't revert performanceMode here because rapid toggling
                    // means the cached value might be for a different pending change
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting performance mode: {ex.Message}");
            }
        }

        public void SetCustomTDP(int slow, int fast, int peak)
        {
            if (wmiService == null)
            {
                Logger.Warn("Cannot set custom TDP: WMI service not available");
                return;
            }

            try
            {
                // Only apply TDP if in Custom mode (255)
                // Don't automatically switch modes - preset modes manage TDP via hardware
                // The widget should explicitly switch to Custom mode first if needed
                if (performanceMode != 255)
                {
                    Logger.Info($"Skipping SetCustomTDP({slow}, {fast}, {peak}) - not in Custom mode (current mode: {performanceMode})");
                    return;
                }

                // If there's a pending Custom mode change waiting on debounce, apply it immediately
                // This ensures the hardware is in Custom mode before we try to set TDP values
                bool flushedModeChange = false;
                lock (performanceModeDebounceLock)
                {
                    if (pendingPerformanceMode == 255)
                    {
                        Logger.Info("Flushing pending Custom mode change before applying TDP");
                        performanceModeDebounceTimer?.Dispose();
                        performanceModeDebounceTimer = null;
                        pendingPerformanceMode = -1;

                        // Apply mode change synchronously
                        TdpMode tdpMode = (TdpMode)255;
                        var modeResult = wmiService.SetSmartFanMode(tdpMode);
                        if (modeResult.Success)
                        {
                            Logger.Info($"Performance mode set to {tdpMode}");
                            flushedModeChange = true;
                        }
                        else
                        {
                            Logger.Error($"Failed to set performance mode: {modeResult.Message}");
                            return; // Don't try to set TDP if mode change failed
                        }
                    }
                }

                // If we just flushed a mode change, wait for hardware to confirm it's in Custom mode
                // The WMI call returns quickly but hardware takes ~400ms to actually switch modes
                if (flushedModeChange)
                {
                    const int maxAttempts = 10; // ~500ms max wait
                    const int delayMs = 50;
                    bool hardwareInCustomMode = false;

                    for (int i = 0; i < maxAttempts; i++)
                    {
                        var result = wmiService.GetSmartFanMode();
                        if (result.Success && result.Result == TdpMode.Custom)
                        {
                            hardwareInCustomMode = true;
                            Logger.Info($"Hardware confirmed Custom mode after {(i + 1) * delayMs}ms");
                            break;
                        }
                        System.Threading.Thread.Sleep(delayMs);
                    }

                    if (!hardwareInCustomMode)
                    {
                        Logger.Warn("Hardware did not confirm Custom mode within 500ms, applying TDP anyway and scheduling reapply");
                        // Apply TDP values now and schedule a reapply to ensure they stick
                        ApplyTDPValues(slow, fast, peak);
                        ScheduleTDPReapply(slow, fast, peak);
                        return;
                    }
                }

                // Apply TDP values
                ApplyTDPValues(slow, fast, peak);

                // Set cooldown to prevent RefreshTDPValuesFromDevice from overwriting these values
                lastTdpSetTime = DateTime.Now;

                // Sync the Legion Custom TDP sliders to match the applied values
                // This ensures the Legion tab sliders reflect what was set (especially when using main TDP slider)
                LegionCustomTDPSlow.SetValueSilent(slow);
                LegionCustomTDPSlow.SyncToRemote();
                LegionCustomTDPFast.SetValueSilent(fast);
                LegionCustomTDPFast.SyncToRemote();
                LegionCustomTDPPeak.SetValueSilent(peak);
                LegionCustomTDPPeak.SyncToRemote();
                Logger.Info($"Synced Legion Custom TDP sliders: Slow={slow}W, Fast={fast}W, Peak={peak}W");
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting custom TDP: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies TDP values via WMI with rollback on partial failure.
        /// All three values are applied atomically - if any fails, previous values are restored.
        /// </summary>
        private void ApplyTDPValues(int slow, int fast, int peak)
        {
            // Store previous values for rollback on partial failure
            int previousSlow = customTDPSlow;
            int previousFast = customTDPFast;
            int previousPeak = customTDPPeak;

            // Step 1: Set Slow TDP (SPL)
            var slowResult = wmiService.SetCPUShortTermPowerLimit(slow);
            if (!slowResult.Success)
            {
                Logger.Error($"Failed to set Slow TDP: {slowResult.Message}");
                return; // Nothing to rollback yet
            }
            Logger.Info($"Slow TDP (SPL) set to {slow}W");

            // Step 2: Set Fast TDP (SPPL)
            var fastResult = wmiService.SetCPULongTermPowerLimit(fast);
            if (!fastResult.Success)
            {
                Logger.Error($"Failed to set Fast TDP: {fastResult.Message}");
                // Rollback Slow TDP
                Logger.Warn($"Rolling back Slow TDP to {previousSlow}W due to Fast TDP failure");
                wmiService.SetCPUShortTermPowerLimit(previousSlow);
                return;
            }
            Logger.Info($"Fast TDP (SPPL) set to {fast}W");

            // Step 3: Set Peak TDP (FPPT)
            var peakResult = wmiService.SetCPUPeakPowerLimit(peak);
            if (!peakResult.Success)
            {
                Logger.Error($"Failed to set Peak TDP: {peakResult.Message}");
                // Rollback both Slow and Fast TDP
                Logger.Warn($"Rolling back Slow TDP to {previousSlow}W and Fast TDP to {previousFast}W due to Peak TDP failure");
                wmiService.SetCPUShortTermPowerLimit(previousSlow);
                wmiService.SetCPULongTermPowerLimit(previousFast);
                return;
            }
            Logger.Info($"Peak TDP (FPPT) set to {peak}W");

            // All succeeded - update cached values
            customTDPSlow = slow;
            customTDPFast = fast;
            customTDPPeak = peak;
            Logger.Info($"All TDP values applied successfully: SPL={slow}W, SPPL={fast}W, FPPT={peak}W");
        }

        /// <summary>
        /// Schedules a TDP reapply after 5 seconds (used when switching to Custom mode)
        /// </summary>
        private void ScheduleTDPReapply(int slow, int fast, int peak)
        {
            // Store pending values
            pendingTdpSlow = slow;
            pendingTdpFast = fast;
            pendingTdpPeak = peak;

            // Cancel any existing timer
            if (tdpReapplyTimer != null)
            {
                tdpReapplyTimer.Stop();
                tdpReapplyTimer.Dispose();
            }

            // Create new timer for 5 seconds
            tdpReapplyTimer = new System.Timers.Timer(5000);
            tdpReapplyTimer.AutoReset = false;
            tdpReapplyTimer.Elapsed += (sender, e) =>
            {
                try
                {
                    Logger.Info($"Reapplying TDP after mode change: SPL={pendingTdpSlow}W, SPPL={pendingTdpFast}W, FPPT={pendingTdpPeak}W");
                    ApplyTDPValues(pendingTdpSlow, pendingTdpFast, pendingTdpPeak);
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error reapplying TDP: {ex.Message}");
                }
                finally
                {
                    tdpReapplyTimer?.Dispose();
                    tdpReapplyTimer = null;
                }
            };
            tdpReapplyTimer.Start();
            Logger.Info("Scheduled TDP reapply in 5 seconds");
        }

        /// <summary>
        /// Apply individual Slow TDP (SPL) value
        /// </summary>
        public void ApplyCustomTDPSlow(int slow)
        {
            // Skip during startup grace period to prevent widget sync from overriding main TDP slider
            if ((DateTime.Now - startupTime).TotalMilliseconds < STARTUP_GRACE_PERIOD_MS)
            {
                Logger.Info($"Skipping ApplyCustomTDPSlow({slow}W) - still in startup grace period");
                return;
            }

            if (wmiService == null)
            {
                Logger.Warn("Cannot set custom TDP Slow: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetCPUShortTermPowerLimit(slow);
                if (result.Success)
                {
                    customTDPSlow = slow;
                    Logger.Info($"Slow TDP (SPL) set to {slow}W");
                }
                else
                {
                    Logger.Error($"Failed to set Slow TDP: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting Slow TDP: {ex.Message}");
            }
        }

        /// <summary>
        /// Apply individual Fast TDP (SPPL) value
        /// </summary>
        public void ApplyCustomTDPFast(int fast)
        {
            // Skip during startup grace period to prevent widget sync from overriding main TDP slider
            if ((DateTime.Now - startupTime).TotalMilliseconds < STARTUP_GRACE_PERIOD_MS)
            {
                Logger.Info($"Skipping ApplyCustomTDPFast({fast}W) - still in startup grace period");
                return;
            }

            if (wmiService == null)
            {
                Logger.Warn("Cannot set custom TDP Fast: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetCPULongTermPowerLimit(fast);
                if (result.Success)
                {
                    customTDPFast = fast;
                    Logger.Info($"Fast TDP (SPPL) set to {fast}W");
                }
                else
                {
                    Logger.Error($"Failed to set Fast TDP: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting Fast TDP: {ex.Message}");
            }
        }

        /// <summary>
        /// Apply individual Peak TDP (FPPT) value
        /// </summary>
        public void ApplyCustomTDPPeak(int peak)
        {
            // Skip during startup grace period to prevent widget sync from overriding main TDP slider
            if ((DateTime.Now - startupTime).TotalMilliseconds < STARTUP_GRACE_PERIOD_MS)
            {
                Logger.Info($"Skipping ApplyCustomTDPPeak({peak}W) - still in startup grace period");
                return;
            }

            if (wmiService == null)
            {
                Logger.Warn("Cannot set custom TDP Peak: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetCPUPeakPowerLimit(peak);
                if (result.Success)
                {
                    customTDPPeak = peak;
                    Logger.Info($"Peak TDP (FPPT) set to {peak}W");
                }
                else
                {
                    Logger.Error($"Failed to set Peak TDP: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting Peak TDP: {ex.Message}");
            }
        }

        public void SetFanFullSpeed(bool enabled)
        {
            if (wmiService == null)
            {
                Logger.Warn("Cannot set fan full speed: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetFanFullSpeed(enabled);
                if (result.Success)
                {
                    fanFullSpeed = enabled;
                    Logger.Info($"Fan full speed {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error($"Failed to set fan full speed: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting fan full speed: {ex.Message}");
            }
        }

        public void SetGyroEnabled(bool enabled)
        {
            // WIP - Gyro control not working currently
            Logger.Warn("Gyro control is WIP - not implemented");
            gyroEnabled = enabled;
        }

        public void SetVibration(int level)
        {
            if (!isControllerConnected || controllerService == null)
            {
                Logger.Warn("Cannot set vibration: controller not connected");
                return;
            }

            try
            {
                var vibLevel = (LegionGoLibrary.ControllerVibrationLevel)level;
                var result = controllerService.SetBothControllersVibration(vibLevel);
                if (result.Success)
                {
                    vibrationLevel = level;
                    Logger.Info($"Vibration set to level {level} ({result.Message})");
                }
                else
                {
                    Logger.Error($"Failed to set vibration: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting vibration: {ex.Message}");
            }
        }

        public void SetPowerLight(bool enabled)
        {
            if (wmiService == null)
            {
                Logger.Warn("Cannot set power light: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetPowerLight(enabled);
                if (result.Success)
                {
                    powerLightEnabled = enabled;
                    Logger.Info($"Power light {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error($"Failed to set power light: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting power light: {ex.Message}");
            }
        }

        public void SetChargeLimit(bool enabled)
        {
            if (wmiService == null)
            {
                Logger.Warn("Cannot set charge limit: WMI service not available");
                return;
            }

            try
            {
                var result = wmiService.SetBatteryChargeLimit(enabled);
                if (result.Success)
                {
                    chargeLimitEnabled = enabled;
                    Logger.Info($"Battery charge limit (80%) {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error($"Failed to set charge limit: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting charge limit: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the button mapping for a remappable button (legacy gamepad-only method).
        /// </summary>
        /// <param name="buttonIndex">Button index: 0=Y1, 1=Y2, 2=Y3, 3=M1, 4=M2, 5=M3</param>
        /// <param name="actionIndex">Action index matching RemapAction enum (0-28)</param>
        public void SetButtonMapping(int buttonIndex, int actionIndex)
        {
            // Forward to advanced method with gamepad type
            SetButtonMappingAdvanced(buttonIndex, 0, new int[] { actionIndex });
        }

        /// <summary>
        /// Sets the button mapping with type support (Gamepad, Keyboard, Mouse).
        /// </summary>
        /// <param name="buttonIndex">Button index: 0=Y1, 1=Y2, 2=Y3, 3=M1, 4=M2, 5=M3</param>
        /// <param name="mappingType">0=Gamepad, 1=Keyboard, 2=Mouse</param>
        /// <param name="values">Mapping values (gamepad action, keyboard keys[], or mouse button)</param>
        public void SetButtonMappingAdvanced(int buttonIndex, int mappingType, int[] values)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set button mapping: controller not connected");
                    return;
                }

                // Map button index to RemappableButton enum
                LegionGo.RemappableButton remapButton = buttonIndex switch
                {
                    0 => LegionGo.RemappableButton.Y1,
                    1 => LegionGo.RemappableButton.Y2,
                    2 => LegionGo.RemappableButton.Y3,
                    3 => LegionGo.RemappableButton.M1,
                    4 => LegionGo.RemappableButton.M2,
                    5 => LegionGo.RemappableButton.M3,
                    _ => throw new ArgumentException($"Invalid button index: {buttonIndex}")
                };

                // Log the button details for debugging
                var ctrl = LegionGo.LegionGoController.GetControllerForButton(remapButton);
                Logger.Info($"SetButtonMappingAdvanced: buttonIndex={buttonIndex}, button={remapButton}(0x{(byte)remapButton:X2}), controller={ctrl}(0x{(byte)ctrl:X2}), mappingType={mappingType}, values=[{string.Join(",", values ?? Array.Empty<int>())}]");

                bool success;
                if (mappingType == 0 && (values == null || values.Length == 0 || values[0] == 0))
                {
                    // Clear mapping (disabled)
                    success = controller.ClearButtonMapping(remapButton);
                    Logger.Info($"Button {remapButton} mapping cleared (HID: 05 00 12 0A {(byte)ctrl:X2} 01 11 01 {(byte)remapButton:X2} 01)");
                }
                else
                {
                    // Set mapping with type
                    var type = (LegionGo.MappingType)(mappingType + 1);  // 0→1, 1→2, 2→3
                    byte[] mappings;

                    if (mappingType == 0)
                    {
                        // Gamepad: use RemapAction
                        var action = LegionGo.RemapActionHelper.GetByIndex(values[0]);
                        mappings = new byte[] { (byte)action };
                    }
                    else
                    {
                        // Keyboard or Mouse: use raw values
                        mappings = values.Select(v => (byte)v).ToArray();
                    }

                    success = controller.SetButtonMappingAdvanced(remapButton, type, mappings);
                    var hidBytes = $"05 00 12 0A {(byte)ctrl:X2} 01 11 01 {(byte)remapButton:X2} {(byte)type:X2} {string.Join(" ", mappings.Select(b => b.ToString("X2")))}";
                    Logger.Info($"Button {remapButton} mapped to {type} with mappings=[{string.Join(",", mappings.Select(b => $"0x{b:X2}"))}] (HID: {hidBytes})");
                }

                if (!success)
                {
                    Logger.Error($"Failed to set button mapping for {remapButton}");
                }

                // Delay to allow controller firmware to process command before next one
                System.Threading.Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting button mapping: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the Nintendo layout mode (swaps A↔B and X↔Y face buttons).
        /// </summary>
        public void SetNintendoLayout(bool enabled)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set Nintendo layout: controller not connected");
                    return;
                }

                bool success = controller.SetNintendoLayout(enabled);
                if (success)
                {
                    nintendoLayoutEnabled = enabled;
                    Logger.Info($"Nintendo layout {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error("Failed to set Nintendo layout");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting Nintendo layout: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the vibration mode preset (game-specific vibration patterns).
        /// </summary>
        /// <param name="mode">Vibration mode: 1=FPS, 2=Racing, 3=AVG, 4=SPG, 5=RPG</param>
        public void SetVibrationMode(int mode)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set vibration mode: controller not connected");
                    return;
                }

                LegionGo.VibrationMode vibMode = (LegionGo.VibrationMode)mode;
                bool success = controller.SetVibrationMode(vibMode);
                if (success)
                {
                    vibrationMode = mode;
                    Logger.Info($"Vibration mode set to {vibMode}");
                }
                else
                {
                    Logger.Error($"Failed to set vibration mode to {vibMode}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting vibration mode: {ex.Message}");
            }
        }

        #region Gyro Settings

        private int gyroTarget = 0;
        private int gyroSensitivityX = 50;
        private int gyroSensitivityY = 50;
        private bool gyroInvertX = false;
        private bool gyroInvertY = false;
        private int gyroMappingType = 0;
        private int gyroActivationMode = 0;
        private int gyroActivationButton = 0;

        // Advanced gyro settings
        private int gyroDeadzone = 10;         // 1-100

        /// <summary>
        /// Sets the gyro target output (0=Disabled, 1=LeftStick, 2=RightStick, 3=Mouse).
        /// </summary>
        public void SetGyroTarget(int target)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set gyro target: controller not connected");
                    return;
                }

                // Map index to GyroTarget enum (0=Disabled maps to 0x01, etc.)
                LegionGo.GyroTarget gyroTargetValue = target switch
                {
                    0 => LegionGo.GyroTarget.Disabled,
                    1 => LegionGo.GyroTarget.LeftStick,
                    2 => LegionGo.GyroTarget.RightStick,
                    3 => LegionGo.GyroTarget.Mouse,
                    _ => LegionGo.GyroTarget.Disabled
                };

                bool success = controller.SetGyroTarget(gyroTargetValue);
                if (success)
                {
                    gyroTarget = target;
                    Logger.Info($"Gyro target set to {gyroTargetValue}");
                }
                else
                {
                    Logger.Error($"Failed to set gyro target to {gyroTargetValue}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting gyro target: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the gyro X-axis sensitivity (1-100).
        /// </summary>
        public void SetGyroSensitivityX(int sensitivity)
        {
            gyroSensitivityX = sensitivity;
            ApplyGyroSettings();
        }

        /// <summary>
        /// Sets the gyro Y-axis sensitivity (1-100).
        /// </summary>
        public void SetGyroSensitivityY(int sensitivity)
        {
            gyroSensitivityY = sensitivity;
            ApplyGyroSettings();
        }

        /// <summary>
        /// Sets the gyro X-axis inversion.
        /// </summary>
        public void SetGyroInvertX(bool invert)
        {
            gyroInvertX = invert;
            ApplyGyroSettings();
        }

        /// <summary>
        /// Sets the gyro Y-axis inversion.
        /// </summary>
        public void SetGyroInvertY(bool invert)
        {
            gyroInvertY = invert;
            ApplyGyroSettings();
        }

        /// <summary>
        /// Sets the gyro mapping type (0=Instant, 1=Continuous).
        /// </summary>
        public void SetGyroMappingType(int mappingType)
        {
            gyroMappingType = mappingType;
            ApplyGyroSettings();
        }

        /// <summary>
        /// Applies all gyro settings at once.
        /// </summary>
        private void ApplyGyroSettings()
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot apply gyro settings: controller not connected");
                    return;
                }

                LegionGo.GyroMappingType mappingTypeValue = gyroMappingType switch
                {
                    0 => LegionGo.GyroMappingType.Instant,
                    1 => LegionGo.GyroMappingType.Continuous,
                    _ => LegionGo.GyroMappingType.Instant
                };

                bool success = controller.SetGyroSettings(mappingTypeValue, gyroSensitivityX, gyroSensitivityY, gyroInvertX, gyroInvertY);
                if (success)
                {
                    Logger.Info($"Gyro settings applied: MappingType={mappingTypeValue}, SensX={gyroSensitivityX}, SensY={gyroSensitivityY}, InvX={gyroInvertX}, InvY={gyroInvertY}");
                }
                else
                {
                    Logger.Error("Failed to apply gyro settings");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error applying gyro settings: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the gyro activation mode (0=Hold, 1=Toggle).
        /// </summary>
        public void SetGyroActivationMode(int mode)
        {
            gyroActivationMode = mode;
            ApplyGyroActivation();
        }

        /// <summary>
        /// Sets the gyro activation button (0-8: None, LB, LT, RB, RT, Y1, Y2, M2, M3).
        /// </summary>
        public void SetGyroActivationButton(int button)
        {
            gyroActivationButton = button;
            ApplyGyroActivation();
        }

        /// <summary>
        /// Applies gyro activation settings.
        /// </summary>
        private void ApplyGyroActivation()
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot apply gyro activation: controller not connected");
                    return;
                }

                // If button is 0 (None), reset to always-on mode
                if (gyroActivationButton == 0)
                {
                    bool resetSuccess = controller.ResetGyroActivation();
                    if (resetSuccess)
                    {
                        Logger.Info("Gyro activation reset to always-on mode");
                    }
                    else
                    {
                        Logger.Error("Failed to reset gyro activation");
                    }
                    return;
                }

                // Map index to GyroActivationMode
                LegionGo.GyroActivationMode modeValue = gyroActivationMode switch
                {
                    0 => LegionGo.GyroActivationMode.Hold,
                    1 => LegionGo.GyroActivationMode.Toggle,
                    _ => LegionGo.GyroActivationMode.Hold
                };

                // Map index to GyroActivationButton (0=None is handled above)
                // 1=LB, 2=LT, 3=RB, 4=RT, 5=Y1, 6=Y2, 7=M2, 8=M3
                LegionGo.GyroActivationButton buttonValue = gyroActivationButton switch
                {
                    1 => LegionGo.GyroActivationButton.LB,
                    2 => LegionGo.GyroActivationButton.LT,
                    3 => LegionGo.GyroActivationButton.RB,
                    4 => LegionGo.GyroActivationButton.RT,
                    5 => LegionGo.GyroActivationButton.Y1,
                    6 => LegionGo.GyroActivationButton.Y2,
                    7 => LegionGo.GyroActivationButton.M2,
                    8 => LegionGo.GyroActivationButton.M3,
                    _ => LegionGo.GyroActivationButton.None
                };

                bool success = controller.SetGyroActivationButtons(modeValue, buttonValue);
                if (success)
                {
                    Logger.Info($"Gyro activation set: Mode={modeValue}, Button={buttonValue}");
                }
                else
                {
                    Logger.Error($"Failed to set gyro activation");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error applying gyro activation: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the gyro deadzone (1-100, suppresses small motions near center).
        /// </summary>
        public void SetGyroDeadzone(int deadzone)
        {
            gyroDeadzone = deadzone;
            ApplyAdvancedGyroSetting("Deadzone", deadzone, controller => controller.SetGyroDeadzone(deadzone));
        }

        /// <summary>
        /// Helper to apply advanced gyro settings with common logging/error handling.
        /// </summary>
        private void ApplyAdvancedGyroSetting(string settingName, int value, Func<LegionGo.LegionGoController, bool> applyAction)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn($"Cannot apply gyro {settingName}: controller not connected");
                    return;
                }

                bool success = applyAction(controller);
                if (success)
                {
                    Logger.Info($"Gyro {settingName} set to {value}");
                }
                else
                {
                    Logger.Error($"Failed to set gyro {settingName} to {value}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error applying gyro {settingName}: {ex.Message}");
            }
        }

        #endregion

        #region Stick Deadzone

        private int leftStickDeadzone = 4;
        private int rightStickDeadzone = 4;

        /// <summary>
        /// Sets the left stick deadzone (0-50%).
        /// </summary>
        public void SetLeftStickDeadzone(int percent)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set left stick deadzone: controller not connected");
                    return;
                }

                bool success = controller.SetStickDeadzone(LegionGo.Controller.Left, percent);
                if (success)
                {
                    leftStickDeadzone = percent;
                    Logger.Info($"Left stick deadzone set to {percent}%");
                }
                else
                {
                    Logger.Error($"Failed to set left stick deadzone to {percent}%");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting left stick deadzone: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets the right stick deadzone (0-50%).
        /// </summary>
        public void SetRightStickDeadzone(int percent)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set right stick deadzone: controller not connected");
                    return;
                }

                bool success = controller.SetStickDeadzone(LegionGo.Controller.Right, percent);
                if (success)
                {
                    rightStickDeadzone = percent;
                    Logger.Info($"Right stick deadzone set to {percent}%");
                }
                else
                {
                    Logger.Error($"Failed to set right stick deadzone to {percent}%");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting right stick deadzone: {ex.Message}");
            }
        }

        #endregion

        #region Touchpad Vibration

        private bool touchpadVibration = true;

        /// <summary>
        /// Sets the touchpad vibration (haptic feedback) on/off.
        /// This is a GLOBAL setting, not per-game.
        /// </summary>
        public void SetTouchpadVibration(bool enabled)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set touchpad vibration: controller not connected");
                    return;
                }

                bool success = controller.SetTouchpadVibration(enabled);
                if (success)
                {
                    touchpadVibration = enabled;
                    Logger.Info($"Touchpad vibration {(enabled ? "enabled" : "disabled")}");
                }
                else
                {
                    Logger.Error($"Failed to set touchpad vibration to {enabled}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting touchpad vibration: {ex.Message}");
            }
        }

        #endregion

        #region Joystick as Mouse

        private int joystickAsMouseMode = 0;  // 0=Disabled, 1=Left Stick, 2=Right Stick
        private int joystickMouseSens = 50;   // 10-100

        /// <summary>
        /// Sets joystick as mouse mode (0=Disabled, 1=Left Stick, 2=Right Stick).
        /// </summary>
        public void SetJoystickAsMouseMode(int mode)
        {
            int previousMode = joystickAsMouseMode;
            joystickAsMouseMode = mode;

            // Disable previous stick if it was enabled
            if (previousMode == 1)
            {
                ApplyJoystickAsMouse(true, false, joystickMouseSens);
            }
            else if (previousMode == 2)
            {
                ApplyJoystickAsMouse(false, false, joystickMouseSens);
            }

            // Enable new stick if not disabled
            if (mode == 1)
            {
                ApplyJoystickAsMouse(true, true, joystickMouseSens);
            }
            else if (mode == 2)
            {
                ApplyJoystickAsMouse(false, true, joystickMouseSens);
            }
        }

        /// <summary>
        /// Sets joystick mouse sensitivity (10-100).
        /// </summary>
        public void SetJoystickMouseSens(int sensitivity)
        {
            joystickMouseSens = sensitivity;
            // Only apply if a joystick is active
            if (joystickAsMouseMode == 1)
            {
                ApplyJoystickAsMouse(true, true, sensitivity);
            }
            else if (joystickAsMouseMode == 2)
            {
                ApplyJoystickAsMouse(false, true, sensitivity);
            }
        }

        /// <summary>
        /// Applies joystick as mouse setting via HID command.
        /// </summary>
        private void ApplyJoystickAsMouse(bool isLeft, bool enabled, int sensitivity)
        {
            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot set joystick as mouse: controller not connected");
                    return;
                }

                var ctrl = isLeft ? LegionGo.Controller.Left : LegionGo.Controller.Right;
                bool success = controller.SetJoystickAsMouse(ctrl, enabled, sensitivity);
                if (success)
                {
                    Logger.Info($"{(isLeft ? "Left" : "Right")} joystick as mouse: enabled={enabled}, sensitivity={sensitivity}");
                }
                else
                {
                    Logger.Error($"Failed to set {(isLeft ? "left" : "right")} joystick as mouse");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Error setting joystick as mouse: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies gamepad button mappings from JSON.
        /// JSON format: {"LSClick":{"Type":1,"GamepadAction":3,"KeyboardKeys":[],"MouseButton":0},...}
        /// </summary>
        public void ApplyGamepadButtonMappings(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                Logger.Debug("No gamepad button mappings to apply");
                return;
            }

            try
            {
                using var controller = new LegionGo.LegionGoController();
                if (!controller.Connect())
                {
                    Logger.Warn("Cannot apply gamepad button mappings: controller not connected");
                    return;
                }

                // Parse the outer JSON to get button->mapping entries
                // Format: {"LSClick":{...},"A":{...},...}
                var buttonMatches = System.Text.RegularExpressions.Regex.Matches(json, "\"(\\w+)\"\\s*:\\s*(\\{[^}]+\\})");

                foreach (System.Text.RegularExpressions.Match match in buttonMatches)
                {
                    string buttonName = match.Groups[1].Value;
                    string mappingJson = match.Groups[2].Value;

                    // Try to parse the button name to GamepadButton enum
                    if (!Enum.TryParse<LegionGo.GamepadButton>(buttonName, out var button))
                    {
                        Logger.Warn($"Unknown gamepad button: {buttonName}");
                        continue;
                    }

                    // Parse the mapping using existing ButtonMappingParser
                    var (type, gamepadAction, keyboardKeys, mouseButton) = ButtonMappingParser.Parse(mappingJson);

                    // Apply the mapping
                    if (type == 0 && gamepadAction == 0)
                    {
                        // Reset button to default: first clear, then remap to itself
                        // Step 1: Clear the existing mapping
                        controller.ClearGamepadButtonMapping(button);
                        System.Threading.Thread.Sleep(50); // Delay between clear and remap

                        // Step 2: Map button to itself (default behavior)
                        // This is needed for all buttons including sticks to restore axis properly
                        controller.SetGamepadButtonMappingAdvanced(button, LegionGo.MappingType.Gamepad, new byte[] { (byte)button });
                        System.Threading.Thread.Sleep(50); // Delay after remap before next button (fixes stick range issues)
                        Logger.Info($"Reset gamepad button {buttonName} to default (cleared then mapped to self: 0x{(byte)button:X2})");
                    }
                    else
                    {
                        var mappingType = (LegionGo.MappingType)(type + 1); // 0->Gamepad(1), 1->Keyboard(2), 2->Mouse(3)
                        byte[] mappings;

                        if (type == 0)
                        {
                            // Gamepad: use RemapActionHelper to convert dropdown index to HID button code
                            var action = LegionGo.RemapActionHelper.GetByIndex(gamepadAction);
                            mappings = new byte[] { (byte)action };
                        }
                        else if (type == 1)
                        {
                            // Keyboard: use raw key codes
                            mappings = keyboardKeys?.Select(k => (byte)k).ToArray() ?? Array.Empty<byte>();
                        }
                        else
                        {
                            // Mouse: convert dropdown index (0=Left, 1=Right, 2=Middle) to HID code (0x01, 0x02, 0x03)
                            mappings = new byte[] { (byte)(mouseButton + 1) };
                        }

                        if (mappings.Length > 0)
                        {
                            controller.SetGamepadButtonMappingAdvanced(button, mappingType, mappings);
                            System.Threading.Thread.Sleep(50); // Delay after each mapping for firmware to process
                            Logger.Info($"Applied gamepad button {buttonName} mapping: type={mappingType}, values=[{string.Join(",", mappings.Select(b => $"0x{b:X2}"))}]");
                        }
                    }
                }

                Logger.Info($"Applied gamepad button mappings successfully");
            }
            catch (Exception ex)
            {
                Logger.Error($"Error applying gamepad button mappings: {ex.Message}");
            }
        }

        #endregion

        public override void Update()
        {
            // Periodically check for controller connection if not connected
            if (!isControllerConnected && controllerService != null)
            {
                try
                {
                    var connectResult = controllerService.Connect();
                    if (connectResult.Success)
                    {
                        isControllerConnected = true;
                        isLegionGoDetected = true;
                        LegionGoDetected.SetDetected(true);
                        Logger.Info($"Legion Go controller reconnected: {connectResult.Message}");
                        StartSpecialButtonMonitorIfNeeded();
                        ScheduleControllerStateReapplyAfterReconnect("controller reconnect");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Controller reconnection attempt failed: {ex.Message}");
                }
            }

            // Rate-limit WMI refreshes to reduce call overhead and avoid fighting recent writes.
            if (isLegionGoDetected && wmiService != null)
            {
                var now = DateTime.Now;
                if ((now - lastFanSpeedRefresh).TotalMilliseconds >= FAN_SPEED_REFRESH_INTERVAL_MS)
                {
                    RefreshFanSpeed();
                    lastFanSpeedRefresh = now;
                }

                if ((now - lastTdpRefresh).TotalMilliseconds >= TDP_REFRESH_INTERVAL_MS)
                {
                    RefreshTDPValuesFromDevice();
                    lastTdpRefresh = now;
                }

                if ((now - lastConflictRefresh).TotalMilliseconds >= CONFLICT_REFRESH_INTERVAL_MS)
                {
                    RefreshLegionConflictProcesses();
                    lastConflictRefresh = now;
                }

                if (suppressLegionConflicts &&
                    (now - lastConflictSuppressionAttempt).TotalMilliseconds >= CONFLICT_SUPPRESSION_INTERVAL_MS)
                {
                    lastConflictSuppressionAttempt = now;
                    if (!string.IsNullOrWhiteSpace(legionConflictProcesses))
                    {
                        PerformConflictTermination(disableStartupHooks: false, scheduleControllerReapply: false, reason: "continuous Legion suppression");
                    }
                }
            }

            if (isControllerConnected)
            {
                StartSpecialButtonMonitorIfNeeded();
            }
        }

        private void StartSpecialButtonMonitorIfNeeded()
        {
            if (!isLegionGoDetected)
            {
                return;
            }

            lock (specialButtonMonitorLock)
            {
                if (specialButtonMonitorTask != null && !specialButtonMonitorTask.IsCompleted)
                {
                    return;
                }

                specialButtonMonitorCancellation?.Cancel();
                specialButtonMonitorCancellation?.Dispose();
                ResetSpecialButtonState();
                specialButtonMonitorCancellation = new CancellationTokenSource();
                specialButtonMonitorTask = Task.Run(() => SpecialButtonMonitorLoopAsync(specialButtonMonitorCancellation.Token));
                Logger.Info("Started Legion special-button monitor.");
            }
        }

        private async Task SpecialButtonMonitorLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (specialButtonMonitorController == null)
                    {
                        specialButtonMonitorController = new LegionGoController();
                    }

                    if (!specialButtonMonitorController.IsConnected && !specialButtonMonitorController.Connect())
                    {
                        await Task.Delay(1000, cancellationToken);
                        continue;
                    }

                    var report = specialButtonMonitorController.ReadResponse(250);
                    foreach (var button in GetNewlyPressedSpecialButtons(report))
                    {
                        if (ShouldHandleSpecialButton(button))
                        {
                            await HandleSpecialButtonAsync(button);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    ResetSpecialButtonState();
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Legion special-button monitor error: {ex.Message}");

                    try
                    {
                        specialButtonMonitorController?.Disconnect();
                    }
                    catch
                    {
                    }

                    ResetSpecialButtonState();

                    await Task.Delay(1000, cancellationToken);
                }
            }
        }

        private List<LegionSpecialButton> DecodePressedSpecialButtons(byte[] report)
        {
            var pressedButtons = new List<LegionSpecialButton>();
            if (report == null || report.Length < 6)
            {
                return pressedButtons;
            }

            // Earlier captures on other firmware builds exposed short probe signatures:
            // 04 00 02 06 [03|04] 02 => top OEM button pair
            // 04 00 04 10 [03|04] 00 => lower OEM button pair
            if (report[0] == 0x04 && report[1] == 0x00)
            {
                if (report[2] == 0x02 && report[3] == 0x06 && report[5] == 0x02)
                {
                    if (report[4] == 0x04)
                    {
                        pressedButtons.Add(LegionSpecialButton.LegionSpace);
                    }
                    else if (report[4] == 0x03)
                    {
                        pressedButtons.Add(LegionSpecialButton.QuickMenu);
                    }
                }

                if (report[2] == 0x04 && report[3] == 0x10)
                {
                    if (report[4] == 0x04)
                    {
                        pressedButtons.Add(LegionSpecialButton.AppSwitch);
                    }
                    else if (report[4] == 0x03)
                    {
                        pressedButtons.Add(LegionSpecialButton.ShowDesktop);
                    }
                }
            }

            // Legion Go 2 evidence from legion-input-probe-20260321-122946.log:
            // base report:
            // 04 3C 74 01 00 64 04 64 04 01 01 01 02 02 ...
            // top OEM buttons toggle byte 18:
            //   0x80 => Legion Space
            //   0x40 => Quick Menu
            // lower OEM buttons toggle byte 21:
            //   0x40 => Show Desktop
            //   0x20 => App Switch
            if (report.Length >= 22 &&
                report[0] == 0x04 &&
                report[1] == 0x3C &&
                report[2] == 0x74 &&
                report[3] == 0x01)
            {
                switch (report[18])
                {
                    case 0x80:
                        pressedButtons.Add(LegionSpecialButton.LegionSpace);
                        break;
                    case 0x40:
                        pressedButtons.Add(LegionSpecialButton.QuickMenu);
                        break;
                }

                switch (report[21])
                {
                    case 0x40:
                        pressedButtons.Add(LegionSpecialButton.ShowDesktop);
                        break;
                    case 0x20:
                        pressedButtons.Add(LegionSpecialButton.AppSwitch);
                        break;
                }
            }

            return pressedButtons;
        }

        private List<LegionSpecialButton> GetNewlyPressedSpecialButtons(byte[] report)
        {
            var pressedButtons = DecodePressedSpecialButtons(report);
            var newlyPressedButtons = new List<LegionSpecialButton>();

            foreach (var releasedButton in specialButtonsDown.Where(button => !pressedButtons.Contains(button)).ToList())
            {
                specialButtonsDown.Remove(releasedButton);
                Logger.Debug($"Legion special button released: {releasedButton}.");
            }

            foreach (var pressedButton in pressedButtons)
            {
                if (specialButtonsDown.Add(pressedButton))
                {
                    Logger.Info($"Detected Legion special button press edge: {pressedButton}.");
                    newlyPressedButtons.Add(pressedButton);
                }
            }

            return newlyPressedButtons;
        }

        private void ResetSpecialButtonState()
        {
            if (specialButtonsDown.Count == 0)
            {
                return;
            }

            specialButtonsDown.Clear();
            Logger.Debug("Reset Legion special-button edge state.");
        }

        private bool ShouldHandleSpecialButton(LegionSpecialButton button)
        {
            var now = DateTime.UtcNow;
            if (specialButtonLastTriggered.TryGetValue(button, out var lastTriggered) &&
                (now - lastTriggered) < SpecialButtonDebounce)
            {
                return false;
            }

            specialButtonLastTriggered[button] = now;
            return true;
        }

        private async Task HandleSpecialButtonAsync(LegionSpecialButton button)
        {
            var action = GetDefaultSpecialButtonAction(button);
            Logger.Info($"Handling Legion special button {button} with action {action}. Connection null={Connection == null}.");

            if (button == LegionSpecialButton.LegionSpace || button == LegionSpecialButton.QuickMenu)
            {
                QueueSpecialButtonAction(button);
                return;
            }

            await ExecuteSpecialButtonActionAsync(button);
        }

        private void QueueSpecialButtonAction(LegionSpecialButton button)
        {
            CancellationTokenSource cancellationSource;
            LegionSpecialButton pendingButton;

            lock (specialButtonActionLock)
            {
                pendingSpecialButtonAction = ChoosePreferredSpecialButton(pendingSpecialButtonAction, button);
                specialButtonActionCts?.Cancel();
                specialButtonActionCts?.Dispose();
                specialButtonActionCts = new CancellationTokenSource();
                cancellationSource = specialButtonActionCts;
                pendingButton = pendingSpecialButtonAction ?? button;
            }

            Logger.Info($"Queued Legion special button {button} for coalesced handling. Pending action={pendingButton}.");

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(SpecialButtonActionCoalesceWindow, cancellationSource.Token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }

                LegionSpecialButton resolvedButton;
                lock (specialButtonActionLock)
                {
                    if (!ReferenceEquals(cancellationSource, specialButtonActionCts))
                    {
                        return;
                    }

                    resolvedButton = pendingSpecialButtonAction ?? button;
                    pendingSpecialButtonAction = null;
                    specialButtonActionCts = null;
                }

                Logger.Info($"Dispatching coalesced Legion special button action: {resolvedButton}.");
                await ExecuteSpecialButtonActionAsync(resolvedButton);
            });
        }

        private LegionSpecialButton ChoosePreferredSpecialButton(LegionSpecialButton? existingButton, LegionSpecialButton incomingButton)
        {
            if (!existingButton.HasValue)
            {
                return incomingButton;
            }

            if (existingButton == LegionSpecialButton.LegionSpace || incomingButton == LegionSpecialButton.LegionSpace)
            {
                return LegionSpecialButton.LegionSpace;
            }

            return incomingButton;
        }

        private async Task ExecuteSpecialButtonActionAsync(LegionSpecialButton button)
        {
            var action = GetDefaultSpecialButtonAction(button);
            bool hasKnownConflictProcess = HasKnownLegionConflictProcess();

            if ((button == LegionSpecialButton.LegionSpace || button == LegionSpecialButton.QuickMenu) && hasKnownConflictProcess)
            {
                suppressLegionConflicts = true;
                ScheduleConflictCleanupBurst($"{button} special button");
            }

            switch (action)
            {
                case LegionSpecialButtonAction.Disabled:
                    return;
                case LegionSpecialButtonAction.OpenCommonTweaks:
                    await OpenCommonTweaksFromSpecialButtonAsync(button);
                    return;
                case LegionSpecialButtonAction.OpenGameBar:
                    OpenGameBarFromSpecialButton(button);
                    return;
                case LegionSpecialButtonAction.ShowDesktop:
                    XboxGamingBarHelper.Windows.User32.SendKeyboardShortcut("Win+D");
                    return;
                case LegionSpecialButtonAction.AppSwitch:
                    XboxGamingBarHelper.Windows.User32.SendKeyboardShortcut("Alt+Tab");
                    return;
            }
        }

        private bool HasKnownLegionConflictProcess()
        {
            try
            {
                return Process.GetProcesses().Any(IsLegionConflictProcess);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Failed checking for Legion conflict processes: {ex.Message}");
                return false;
            }
        }

        private LegionSpecialButtonAction GetDefaultSpecialButtonAction(LegionSpecialButton button)
        {
            switch (button)
            {
                case LegionSpecialButton.LegionSpace:
                    return LegionSpecialButtonAction.OpenCommonTweaks;
                case LegionSpecialButton.QuickMenu:
                    return LegionSpecialButtonAction.OpenGameBar;
                case LegionSpecialButton.ShowDesktop:
                    return LegionSpecialButtonAction.ShowDesktop;
                case LegionSpecialButton.AppSwitch:
                    return LegionSpecialButtonAction.AppSwitch;
                default:
                    return LegionSpecialButtonAction.Disabled;
            }
        }

        private async Task OpenCommonTweaksFromSpecialButtonAsync(LegionSpecialButton button)
        {
            OpenGameBarFromSpecialButton(button);

            // Let Game Bar begin its own state transition before we request widget restore.
            await Task.Delay(350);
            await RequestOpenCommonTweaksAsync();
        }

        private void OpenGameBarFromSpecialButton(LegionSpecialButton button)
        {
            bool sent = XboxGamingBarHelper.Windows.User32.SendKeyboardShortcut("Win+G");
            Logger.Info($"Direct Game Bar open request ({button} special button) sent Win+G: {sent}");
        }

        private async Task RequestOpenCommonTweaksAsync()
        {
            try
            {
                Logger.Info("RequestOpenCommonTweaksAsync invoked.");
                if (Connection == null)
                {
                    Logger.Warn("Cannot request CommonTweaks widget restore because the app service connection is null.");
                    return;
                }

                Logger.Info("Sending OpenCommonTweaks request over AppService.");
                var response = await Connection.SendMessageAsync(new ValueSet
                {
                    { "OpenCommonTweaks", true }
                });

                Logger.Info($"Requested CommonTweaks widget restore. AppService response: {response.Status}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to request CommonTweaks widget restore: {ex.Message}");
            }
        }

        private void ScheduleConflictCleanupBurst(string reason)
        {
            foreach (var delayMs in SpecialButtonConflictCleanupDelaysMs)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (delayMs > 0)
                        {
                            await Task.Delay(delayMs);
                        }

                        PerformConflictTermination(disableStartupHooks: delayMs == 0, scheduleControllerReapply: delayMs == 0, reason: $"{reason} +{delayMs}ms");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Failed Legion conflict cleanup burst ({reason}, delay {delayMs}ms): {ex.Message}");
                    }
                });
            }
        }

        private void ScheduleCommonTweaksRestoreBurst(string reason)
        {
            foreach (var delayMs in CommonTweaksRestoreDelaysMs)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (delayMs > 0)
                        {
                            await Task.Delay(delayMs);
                        }

                        Logger.Info($"CommonTweaks restore burst ({reason}, delay {delayMs}ms) requesting widget restore.");
                        await RequestOpenCommonTweaksAsync();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Failed CommonTweaks restore burst ({reason}, delay {delayMs}ms): {ex.Message}");
                    }
                });
            }
        }

        private void ScheduleGameBarOpenBurst(string reason)
        {
            foreach (var delayMs in GameBarOpenDelaysMs)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (delayMs > 0)
                        {
                            await Task.Delay(delayMs);
                        }

                        bool sent = XboxGamingBarHelper.Windows.User32.SendKeyboardShortcut("Win+G");
                        Logger.Info($"Game Bar open burst ({reason}, delay {delayMs}ms) sent Win+G: {sent}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Failed Game Bar open burst ({reason}, delay {delayMs}ms): {ex.Message}");
                    }
                });
            }
        }

        private void ScheduleControllerStateReapplyAfterReconnect(string reason)
        {
            var generation = System.Threading.Interlocked.Increment(ref controllerStateReapplyGeneration);
            Logger.Info($"Scheduling Legion controller state reapply sequence ({reason}, generation {generation}).");

            foreach (var delayMs in ControllerStateReapplyDelaysMs)
            {
                ScheduleControllerStateReapplyAttempt(delayMs, generation, reason);
            }
        }

        private void ScheduleControllerStateReapplyAttempt(int delayMs, int generation, string reason)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs);
                    }

                    if (generation != controllerStateReapplyGeneration)
                    {
                        Logger.Debug($"Skipping stale Legion controller state reapply ({reason}, generation {generation}, delay {delayMs}ms).");
                        return;
                    }

                    if (!isControllerConnected)
                    {
                        Logger.Debug($"Skipping Legion controller state reapply because controller is disconnected ({reason}, delay {delayMs}ms).");
                        return;
                    }

                    var conflicts = legionConflictProcesses?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(conflicts))
                    {
                        Logger.Warn($"Reapplying controller state while Legion conflicts are still detected ({reason}, delay {delayMs}ms): {conflicts}");
                    }

                    ReapplyControllerStateAfterReconnect($"{reason} +{delayMs}ms");
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error scheduling Legion controller state reapply ({reason}, delay {delayMs}ms): {ex.Message}");
                }
            });
        }

        private void ReapplyControllerStateAfterReconnect(string attempt)
        {
            try
            {
                Logger.Info($"Reapplying cached Legion controller settings after reconnect ({attempt}).");

                SetTouchpadEnabled(LegionTouchpadEnabled.Value);
                SetNintendoLayout(LegionNintendoLayout.Value);
                SetVibrationMode(LegionVibrationMode.Value);
                SetTouchpadVibration(LegionTouchpadVibration.Value);
                SetLeftStickDeadzone(LegionLeftStickDeadzone.Value);
                SetRightStickDeadzone(LegionRightStickDeadzone.Value);

                SetButtonMappingAdvanced(0, ButtonMappingParser.Parse(LegionButtonY1.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonY1.Value).type, ButtonMappingParser.Parse(LegionButtonY1.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonY1.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonY1.Value).mouseButton));
                SetButtonMappingAdvanced(1, ButtonMappingParser.Parse(LegionButtonY2.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonY2.Value).type, ButtonMappingParser.Parse(LegionButtonY2.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonY2.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonY2.Value).mouseButton));
                SetButtonMappingAdvanced(2, ButtonMappingParser.Parse(LegionButtonY3.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonY3.Value).type, ButtonMappingParser.Parse(LegionButtonY3.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonY3.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonY3.Value).mouseButton));
                SetButtonMappingAdvanced(3, ButtonMappingParser.Parse(LegionButtonM1.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonM1.Value).type, ButtonMappingParser.Parse(LegionButtonM1.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonM1.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonM1.Value).mouseButton));
                SetButtonMappingAdvanced(4, ButtonMappingParser.Parse(LegionButtonM2.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonM2.Value).type, ButtonMappingParser.Parse(LegionButtonM2.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonM2.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonM2.Value).mouseButton));
                SetButtonMappingAdvanced(5, ButtonMappingParser.Parse(LegionButtonM3.Value).type, ButtonMappingParser.GetMappingValues(ButtonMappingParser.Parse(LegionButtonM3.Value).type, ButtonMappingParser.Parse(LegionButtonM3.Value).gamepadAction, ButtonMappingParser.Parse(LegionButtonM3.Value).keyboardKeys, ButtonMappingParser.Parse(LegionButtonM3.Value).mouseButton));

                SetJoystickAsMouseMode(LegionJoystickAsMouseMode.Value);
                SetJoystickMouseSens(LegionJoystickMouseSens.Value);
                ApplyGamepadButtonMappings(LegionGamepadMapping.Value);
                Logger.Info($"Finished reapplying Legion controller settings after reconnect ({attempt}).");
            }
            catch (Exception ex)
            {
                Logger.Error($"Error reapplying Legion controller settings after reconnect ({attempt}): {ex.Message}");
            }
        }

        private void RefreshLegionConflictProcesses()
        {
            try
            {
                var detected = string.Join(", ", GetConflictingLegionProcesses());
                if (string.Equals(detected, legionConflictProcesses, StringComparison.Ordinal))
                {
                    return;
                }

                legionConflictProcesses = detected;
                LegionConflictProcesses.SetValueSilent(legionConflictProcesses);
                LegionConflictProcesses.SyncToRemote();
                Logger.Info($"Legion conflict processes updated: {(string.IsNullOrWhiteSpace(legionConflictProcesses) ? "none" : legionConflictProcesses)}");
            }
            catch (Exception ex)
            {
                Logger.Debug($"Error refreshing Legion conflict processes: {ex.Message}");
            }
        }

        public void TerminateConflictingSoftware()
        {
            suppressLegionConflicts = true;
            PerformConflictTermination(disableStartupHooks: true, scheduleControllerReapply: true, reason: "manual conflict termination");
        }

        private void PerformConflictTermination(bool disableStartupHooks, bool scheduleControllerReapply, string reason)
        {
            var candidateProcesses = Process.GetProcesses()
                .Where(IsLegionConflictProcess)
                .ToList();

            var terminated = new List<string>();

            foreach (var process in candidateProcesses)
            {
                try
                {
                    TerminateProcessTree(process);
                    if (!string.IsNullOrWhiteSpace(process.ProcessName))
                    {
                        terminated.Add(process.ProcessName);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Failed to terminate suspected Legion conflict process {process.ProcessName}: {ex.Message}");
                }
            }

            terminated.AddRange(StopMatchingLegionServices(disableStartupHooks));
            terminated.AddRange(TerminateMatchingProcessNames(KnownLegionConflictImagePatterns));
            System.Threading.Thread.Sleep(750);
            terminated.AddRange(TerminateMatchingProcessNames(KnownLegionConflictImagePatterns));

            if (disableStartupHooks)
            {
                terminated.AddRange(DisableMatchingLegionStartupHooks());
            }

            if (terminated.Count > 0)
            {
                Logger.Info($"Legion conflict cleanup ({reason}) affected: {string.Join(", ", terminated.Distinct(StringComparer.OrdinalIgnoreCase))}");
            }

            RefreshLegionConflictProcesses();

            if (scheduleControllerReapply && isControllerConnected)
            {
                ScheduleControllerStateReapplyAfterReconnect(reason);
            }
        }

        private void TerminateProcessTree(Process process)
        {
            if (process == null)
            {
                return;
            }

            var processName = process.ProcessName ?? string.Empty;
            var pid = -1;

            try
            {
                pid = process.Id;
            }
            catch
            {
                // Ignore and fall back to process.Kill.
            }

            if (pid > 0)
            {
                try
                {
                    using var taskkill = Process.Start(new ProcessStartInfo
                    {
                        FileName = "taskkill",
                        Arguments = $"/PID {pid} /T /F",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });

                    taskkill?.WaitForExit(5000);
                    Logger.Info($"Issued taskkill for Legion conflict process {processName} (PID {pid}).");
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"taskkill failed for Legion conflict process {processName} (PID {pid}): {ex.Message}");
                }
            }

            process.Kill();
            Logger.Info($"Issued direct kill for Legion conflict process {processName}.");
        }

        private IEnumerable<string> StopMatchingLegionServices(bool disableStartup)
        {
            var stopped = new List<string>();

            try
            {
                foreach (var service in ServiceController.GetServices())
                {
                    try
                    {
                        if (!IsLegionConflictService(service))
                        {
                            continue;
                        }

                        if (service.Status == ServiceControllerStatus.Stopped ||
                            service.Status == ServiceControllerStatus.StopPending)
                        {
                            stopped.Add(service.ServiceName);
                            continue;
                        }

                        service.Stop();
                        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                        Logger.Info($"Stopped Legion conflict service {service.ServiceName}.");
                        stopped.Add(service.ServiceName);

                        if (disableStartup)
                        {
                            TryDisableServiceAutoStart(service.ServiceName);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Failed to stop Legion conflict service {service.ServiceName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to enumerate Legion conflict services: {ex.Message}");
            }

            return stopped;
        }

        private void TryDisableServiceAutoStart(string serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                return;
            }

            try
            {
                using var config = Process.Start(new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"config \"{serviceName}\" start= disabled",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                config?.WaitForExit(5000);
                Logger.Info($"Disabled auto-start for Legion conflict service {serviceName}.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to disable auto-start for Legion conflict service {serviceName}: {ex.Message}");
            }
        }

        private bool IsLegionConflictService(ServiceController service)
        {
            if (service == null)
            {
                return false;
            }

            var serviceName = service.ServiceName ?? string.Empty;
            var displayName = service.DisplayName ?? string.Empty;

            if (serviceName.IndexOf("CommonTweaks", StringComparison.OrdinalIgnoreCase) >= 0 ||
                displayName.IndexOf("CommonTweaks", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return serviceName.IndexOf("legion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   displayName.IndexOf("legion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   KnownLegionConflictServiceNames.Any(name => string.Equals(serviceName, name, StringComparison.OrdinalIgnoreCase)) ||
                   serviceName.IndexOf("lsdaemon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   displayName.IndexOf("Legion Space", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   serviceName.IndexOf("spaceagent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (displayName.IndexOf("Lenovo", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    displayName.IndexOf("Space", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private IEnumerable<string> TerminateMatchingProcessNames(params string[] imagePatterns)
        {
            var terminated = new List<string>();

            foreach (var pattern in imagePatterns ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                try
                {
                    using var taskkill = Process.Start(new ProcessStartInfo
                    {
                        FileName = "taskkill",
                        Arguments = $"/IM \"{pattern}\" /T /F",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });

                    taskkill?.WaitForExit(5000);
                    terminated.Add(pattern);
                    Logger.Info($"Issued wildcard taskkill for Legion conflict pattern {pattern}.");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Wildcard taskkill failed for Legion conflict pattern {pattern}: {ex.Message}");
                }
            }

            return terminated;
        }

        private IEnumerable<string> DisableMatchingLegionStartupHooks()
        {
            var disabled = new List<string>();

            disabled.AddRange(DisableMatchingRegistryRunEntries(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU\\Run"));
            disabled.AddRange(DisableMatchingRegistryRunEntries(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKCU\\RunOnce"));
            disabled.AddRange(DisableMatchingRegistryRunEntries(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM\\Run"));
            disabled.AddRange(DisableMatchingRegistryRunEntries(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM\\RunOnce"));
            disabled.AddRange(DisableMatchingScheduledTasks());

            return disabled;
        }

        private IEnumerable<string> DisableMatchingRegistryRunEntries(RegistryKey root, string subKeyPath, string label)
        {
            var disabled = new List<string>();

            try
            {
                using var runKey = root.OpenSubKey(subKeyPath, writable: true);
                if (runKey == null)
                {
                    return disabled;
                }

                using var backupRoot = Registry.CurrentUser.CreateSubKey(@"Software\CommonTweaks\DisabledLegionStartup");
                using var backupKey = backupRoot?.CreateSubKey(label.Replace("\\", "_"));

                foreach (var valueName in runKey.GetValueNames())
                {
                    var valueData = runKey.GetValue(valueName)?.ToString() ?? string.Empty;
                    var haystack = $"{valueName} {valueData}";
                    if (!ContainsKnownLegionStartupToken(haystack))
                    {
                        continue;
                    }

                    backupKey?.SetValue(valueName, valueData, RegistryValueKind.String);
                    runKey.DeleteValue(valueName, throwOnMissingValue: false);
                    disabled.Add($"{label}:{valueName}");
                    Logger.Info($"Disabled Legion startup entry {label}:{valueName} -> {valueData}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to disable Legion startup entries in {label}: {ex.Message}");
            }

            return disabled;
        }

        private IEnumerable<string> DisableMatchingScheduledTasks()
        {
            var disabled = new List<string>();

            try
            {
                var script = "$tasks = Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { " +
                    "$_.TaskName -match 'Legion|LSLauncher|LSDaemon|Space|Lenovo' -or $_.TaskPath -match 'Legion|Space|Lenovo' }; " +
                    "foreach ($task in $tasks) { " +
                    "try { Disable-ScheduledTask -InputObject $task -ErrorAction Stop | Out-Null; " +
                    "Write-Output ($task.TaskPath + $task.TaskName) } catch { } }";

                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                if (process == null)
                {
                    return disabled;
                }

                var output = process.StandardOutput.ReadToEnd();
                var error = process.StandardError.ReadToEnd();
                process.WaitForExit(10000);

                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    disabled.Add($"Task:{line.Trim()}");
                }

                if (!string.IsNullOrWhiteSpace(error))
                {
                    Logger.Warn($"Scheduled task disable stderr: {error.Trim()}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to disable Legion scheduled tasks: {ex.Message}");
            }

            return disabled;
        }

        private bool ContainsKnownLegionStartupToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return KnownLegionStartupTokens.Any(token => value.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private IEnumerable<string> GetConflictingLegionProcesses()
        {
            return Process.GetProcesses()
                .Where(IsLegionConflictProcess)
                .Select(process => process.ProcessName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private bool IsLegionConflictProcess(Process process)
        {
            try
            {
                var processName = process.ProcessName ?? string.Empty;
                if (processName.IndexOf("CommonTweaks", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }

                var lowerProcessName = processName.ToLowerInvariant();
                if (lowerProcessName.Contains("legion"))
                {
                    return true;
                }

                if (lowerProcessName == "lslauncher" ||
                    lowerProcessName == "lsdaemon" ||
                    lowerProcessName == "spaceagent" ||
                    lowerProcessName == "legionspace")
                {
                    return true;
                }

                string fileDescription = string.Empty;
                string productName = string.Empty;
                string companyName = string.Empty;
                string executablePath = string.Empty;

                try
                {
                    executablePath = process.MainModule?.FileName ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
                    {
                        var versionInfo = FileVersionInfo.GetVersionInfo(executablePath);
                        fileDescription = versionInfo.FileDescription ?? string.Empty;
                        productName = versionInfo.ProductName ?? string.Empty;
                        companyName = versionInfo.CompanyName ?? string.Empty;
                    }
                }
                catch
                {
                    // Access to MainModule often fails for packaged/system processes; ignore and fall back to process name only.
                }

                if ((productName.IndexOf("Legion Space", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     fileDescription.IndexOf("Legion Space", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    companyName.IndexOf("Lenovo", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                if (lowerProcessName.Contains("lenovo") &&
                    (productName.IndexOf("Legion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     fileDescription.IndexOf("Legion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     executablePath.IndexOf("Legion", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Error evaluating Legion conflict process candidate {process.ProcessName}: {ex.Message}");
            }

            return false;
        }

        /// <summary>
        /// Reads current CPU fan speed from device
        /// </summary>
        private void RefreshFanSpeed()
        {
            try
            {
                var fanResult = wmiService.GetCpuFanSpeed();
                if (fanResult.Success && fanResult.Result.HasValue)
                {
                    cpuFanSpeed = fanResult.Result.Value;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Error reading fan speed: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets the current CPU fan speed in RPM. Returns 0 if Legion Go is not detected.
        /// </summary>
        public int GetCpuFanSpeed()
        {
            return isLegionGoDetected ? cpuFanSpeed : 0;
        }

        /// <summary>
        /// Reads current TDP values from device and updates properties silently (without triggering WMI set calls)
        /// </summary>
        private void RefreshTDPValuesFromDevice()
        {
            // Skip refresh during cooldown period after TDP was set
            // This prevents stale WMI reads from overwriting recently-set values
            if ((DateTime.Now - lastTdpSetTime).TotalMilliseconds < TDP_REFRESH_COOLDOWN_MS)
            {
                return;
            }

            try
            {
                var slowResult = wmiService.GetCPUShortTermPowerLimit();
                if (slowResult.Success && slowResult.Result.HasValue && slowResult.Result.Value != customTDPSlow)
                {
                    customTDPSlow = slowResult.Result.Value;
                    LegionCustomTDPSlow.SetValueSilent(customTDPSlow);
                    LegionCustomTDPSlow.SyncToRemote();
                    Logger.Debug($"Refreshed Slow TDP (SPL): {customTDPSlow}W");
                }

                var fastResult = wmiService.GetCPULongTermPowerLimit();
                if (fastResult.Success && fastResult.Result.HasValue && fastResult.Result.Value != customTDPFast)
                {
                    customTDPFast = fastResult.Result.Value;
                    LegionCustomTDPFast.SetValueSilent(customTDPFast);
                    LegionCustomTDPFast.SyncToRemote();
                    Logger.Debug($"Refreshed Fast TDP (SPPL): {customTDPFast}W");
                }

                var peakResult = wmiService.GetCPUPeakPowerLimit();
                if (peakResult.Success && peakResult.Result.HasValue && peakResult.Result.Value != customTDPPeak)
                {
                    customTDPPeak = peakResult.Result.Value;
                    LegionCustomTDPPeak.SetValueSilent(customTDPPeak);
                    LegionCustomTDPPeak.SyncToRemote();
                    Logger.Debug($"Refreshed Peak TDP (FPPT): {customTDPPeak}W");
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"Error refreshing TDP values: {ex.Message}");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Logger.Info("Disposing Legion Manager...");

                try
                {
                    // Dispose TDP reapply timer
                    if (tdpReapplyTimer != null)
                    {
                        tdpReapplyTimer.Stop();
                        tdpReapplyTimer.Dispose();
                        tdpReapplyTimer = null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error disposing TDP reapply timer: {ex.Message}");
                }

                try
                {
                    specialButtonMonitorCancellation?.Cancel();
                    specialButtonMonitorCancellation?.Dispose();
                    specialButtonMonitorCancellation = null;
                    ResetSpecialButtonState();
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error disposing Legion special-button cancellation source: {ex.Message}");
                }

                try
                {
                    specialButtonMonitorController?.Dispose();
                    specialButtonMonitorController = null;
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error disposing Legion special-button monitor controller: {ex.Message}");
                }

                try
                {
                    controllerService?.Dispose();
                    controllerService = null;
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error disposing controller service: {ex.Message}");
                }

                wmiService = null;
                Logger.Info("Legion Manager disposed.");
            }

            base.Dispose(disposing);
        }
    }
}
