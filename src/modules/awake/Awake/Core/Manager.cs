// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Properties;
using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.PowerToys.Telemetry;
using Microsoft.Win32;

namespace Awake.Core
{
    /// <summary>
    /// Keeps the computer awake: holds the mode Awake is in, asks Windows for what that mode
    /// needs, and ends timed and expirable keep-awakes when they are due.
    /// </summary>
    /// <remarks>
    /// Everything here runs on the main thread, the thread that owns the message window. The
    /// timers are timers of that window, so while Awake waits for one, none of its threads runs.
    /// </remarks>
    internal static class Manager
    {
        // A timer is never set for longer than this. When it fires early the remaining time is
        // looked at again, which also covers everything that can make a clock jump.
        private const long LongestTimerMilliseconds = 60 * 60 * 1000;

        // A wait longer than this ends a little early and may be batched with other wake-ups of
        // the system; what is left is then waited out precisely.
        private const long PreciseTimerMilliseconds = 60_000;

        private static readonly CompositeFormat AwakeMinute = CompositeFormat.Parse(Resources.AWAKE_MINUTE);
        private static readonly CompositeFormat AwakeMinutes = CompositeFormat.Parse(Resources.AWAKE_MINUTES);
        private static readonly CompositeFormat AwakeHour = CompositeFormat.Parse(Resources.AWAKE_HOUR);
        private static readonly CompositeFormat AwakeHours = CompositeFormat.Parse(Resources.AWAKE_HOURS);

        private static bool _isDisplayOn;
        private static bool _isScreenLocked;
        private static bool _allowDisplayOffWhileLocked = true;
        private static uint _processId;
        private static DateTimeOffset _expireAt;

        // When a timed keep-awake ends, on the clock of Environment.TickCount64. That clock keeps
        // counting while the computer sleeps and is not affected by the time being set.
        private static long _timedDeadline;

        // Whether the tooltip of a timed keep-awake has started to show the remaining time.
        private static bool _countdownShown;

        private static bool _sessionTracked;
        private static bool _exiting;

        internal static bool IsUsingPowerToysConfig { get; set; }

        internal static SettingsUtils? ModuleSettings { get; set; } = SettingsUtils.Default;

        internal static AwakeMode CurrentOperatingMode { get; private set; }

        /// <summary>
        /// Gets a value indicating whether it makes a difference to what Awake asks of Windows
        /// that the session is locked. Only then does Awake need to know.
        /// </summary>
        private static bool NeedsSessionState => CurrentOperatingMode != AwakeMode.PASSIVE && _isDisplayOn && _allowDisplayOffWhileLocked;

        internal static void SetAllowDisplayOffWhileLocked(bool value)
        {
            _allowDisplayOffWhileLocked = value;
        }

        internal static void AllocateConsole()
        {
            Bridge.AllocConsole();

            nint outputFilePointer = Bridge.CreateFile("CONOUT$", Native.Constants.GENERIC_READ | Native.Constants.GENERIC_WRITE, FileShare.Write, IntPtr.Zero, FileMode.OpenOrCreate, 0, IntPtr.Zero);

            Bridge.SetStdHandle(Native.Constants.STD_OUTPUT_HANDLE, outputFilePointer);

            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), Console.OutputEncoding) { AutoFlush = true });
        }

        internal static void SetIndefiniteKeepAwake(bool keepDisplayOn = false, uint processId = 0, [CallerMemberName] string callerName = "")
        {
            PowerToysTelemetry.Log.WriteEvent(new Telemetry.AwakeIndefinitelyKeepAwakeEvent());

            CancelKeepAwake();

            if (IsUsingPowerToysConfig)
            {
                try
                {
                    AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                    bool settingsChanged = currentSettings.Properties.Mode != AwakeMode.INDEFINITE ||
                                          currentSettings.Properties.KeepDisplayOn != keepDisplayOn;

                    if (settingsChanged)
                    {
                        currentSettings.Properties.Mode = AwakeMode.INDEFINITE;
                        currentSettings.Properties.KeepDisplayOn = keepDisplayOn;
                        ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);

                        // We return here because when the settings are saved, they will be automatically
                        // processed. That means that when they are processed, the indefinite keep-awake will kick-in properly
                        // and we avoid double execution.
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to handle indefinite keep awake command invoked by {callerName}: {ex.Message}");
                }
            }

            Logger.LogInfo($"Indefinite keep-awake starting, invoked by {callerName}...");

            _isDisplayOn = keepDisplayOn;
            _processId = processId;
            CurrentOperatingMode = AwakeMode.INDEFINITE;

            ApplyAwakeState();
            SetModeShellIcon();
        }

        internal static void SetExpirableKeepAwake(DateTimeOffset expireAt, bool keepDisplayOn = true, [CallerMemberName] string callerName = "")
        {
            Logger.LogInfo($"Expirable keep-awake invoked by {callerName}. Expected expiration date/time: {expireAt} with display on setting set to {keepDisplayOn}.");
            PowerToysTelemetry.Log.WriteEvent(new Telemetry.AwakeExpirableKeepAwakeEvent());

            CancelKeepAwake();

            if (IsUsingPowerToysConfig)
            {
                try
                {
                    AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                    bool settingsChanged = currentSettings.Properties.Mode != AwakeMode.EXPIRABLE ||
                                          currentSettings.Properties.ExpirationDateTime != expireAt ||
                                          currentSettings.Properties.KeepDisplayOn != keepDisplayOn;

                    if (settingsChanged)
                    {
                        currentSettings.Properties.Mode = AwakeMode.EXPIRABLE;
                        currentSettings.Properties.KeepDisplayOn = keepDisplayOn;
                        currentSettings.Properties.ExpirationDateTime = expireAt;
                        ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);

                        // We return here because when the settings are saved, they will be automatically
                        // processed. That means that when they are processed, the expirable keep-awake will kick-in properly
                        // and we avoid double execution.
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to handle indefinite keep awake command: {ex.Message}");
                }
            }

            Logger.LogInfo($"Expirable keep-awake starting...");

            if (expireAt <= DateTimeOffset.Now)
            {
                Logger.LogError($"The specified target date and time is not in the future. Current time: {DateTimeOffset.Now}, Target time: {expireAt}");
                return;
            }

            Logger.LogInfo($"Starting expirable log for {expireAt}");

            _isDisplayOn = keepDisplayOn;
            _expireAt = expireAt;
            CurrentOperatingMode = AwakeMode.EXPIRABLE;

            ApplyAwakeState();
            SetModeShellIcon();
            ScheduleExpiry();
        }

        internal static void SetTimedKeepAwake(uint seconds, bool keepDisplayOn = true, [CallerMemberName] string callerName = "")
        {
            Logger.LogInfo($"Timed keep-awake invoked by {callerName}. Expected runtime: {seconds} seconds with display on setting set to {keepDisplayOn}.");
            PowerToysTelemetry.Log.WriteEvent(new Telemetry.AwakeTimedKeepAwakeEvent());

            CancelKeepAwake();

            if (IsUsingPowerToysConfig)
            {
                try
                {
                    AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                    TrayText.ToIntervalHoursAndMinutes(seconds, out uint totalHours, out uint remainingMinutes);

                    bool settingsChanged = currentSettings.Properties.Mode != AwakeMode.TIMED ||
                                          currentSettings.Properties.IntervalHours != totalHours ||
                                          currentSettings.Properties.IntervalMinutes != remainingMinutes;

                    if (settingsChanged)
                    {
                        currentSettings.Properties.Mode = AwakeMode.TIMED;
                        currentSettings.Properties.IntervalHours = totalHours;
                        currentSettings.Properties.IntervalMinutes = remainingMinutes;
                        ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);

                        // We return here because when the settings are saved, they will be automatically
                        // processed. That means that when they are processed, the timed keep-awake will kick-in properly
                        // and we avoid double execution.
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to handle timed keep awake command: {ex.Message}");
                }
            }

            Logger.LogInfo($"Timed keep-awake starting...");

            _isDisplayOn = keepDisplayOn;
            _timedDeadline = Environment.TickCount64 + (seconds * 1000L);
            _countdownShown = false;
            CurrentOperatingMode = AwakeMode.TIMED;

            ApplyAwakeState();
            SetModeShellIcon();
            ScheduleExpiry();

            // For the first second the tooltip says that a timed keep-awake is on; from then on it
            // shows the time that remains.
            TrayHelper.SetTimer(TimerId.Tooltip, 1000, Native.Constants.TIMERV_DEFAULT_COALESCING);
        }

        /// <summary>
        /// Resets the computer to standard power settings.
        /// </summary>
        /// <param name="updateSettings">In certain cases, such as exits, we want to make sure that settings are not reset for the passive mode but rather retained based on previous execution. Default is to save settings, but otherwise it can be overridden.</param>
        internal static void SetPassiveKeepAwake(bool updateSettings = true, [CallerMemberName] string callerName = "")
        {
            Logger.LogInfo($"Operating in passive mode (computer's standard power plan). Invoked by {callerName}. No custom keep awake settings enabled.");
            PowerToysTelemetry.Log.WriteEvent(new Telemetry.AwakeNoKeepAwakeEvent());

            CancelKeepAwake();

            if (IsUsingPowerToysConfig && updateSettings)
            {
                try
                {
                    AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();

                    if (currentSettings.Properties.Mode != AwakeMode.PASSIVE)
                    {
                        currentSettings.Properties.Mode = AwakeMode.PASSIVE;
                        ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);

                        // We return here because when the settings are saved, they will be automatically
                        // processed. That means that when they are processed, the passive keep-awake will kick-in properly
                        // and we avoid double execution.
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to reset Awake mode: {ex.Message}");
                }
            }

            Logger.LogInfo("Passive keep-awake starting...");

            CurrentOperatingMode = AwakeMode.PASSIVE;

            ApplyAwakeState();
            SetModeShellIcon();
        }

        /// <summary>
        /// Sets the display settings.
        /// </summary>
        internal static void SetDisplay([CallerMemberName] string callerName = "")
        {
            Logger.LogInfo($"Setting display configuration from settings. Invoked by {callerName}.");
            if (IsUsingPowerToysConfig)
            {
                try
                {
                    AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                    currentSettings.Properties.KeepDisplayOn = !currentSettings.Properties.KeepDisplayOn;

                    // For TIMED mode: update state directly without restarting timer
                    if (CurrentOperatingMode == AwakeMode.TIMED && GetTimedRemainingMilliseconds() > 0)
                    {
                        // Update internal state
                        _isDisplayOn = currentSettings.Properties.KeepDisplayOn;

                        // Update the power request without canceling timer
                        ApplyAwakeState();

                        // Save settings - ProcessSettings will skip reinitialization
                        // since we're already in TIMED mode
                        ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);

                        return;
                    }

                    ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to handle display setting command: {ex.Message}");
                }
            }
        }

        internal static void ToggleAllowDisplayOffWhileLocked([CallerMemberName] string callerName = "")
        {
            Logger.LogInfo($"Toggling lock display policy. Invoked by {callerName}.");
            if (!IsUsingPowerToysConfig)
            {
                return;
            }

            try
            {
                AwakeSettings currentSettings = ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                currentSettings.Properties.AllowDisplayOffWhileLocked = !currentSettings.Properties.AllowDisplayOffWhileLocked;
                ModuleSettings!.SaveSettings(JsonSerializer.Serialize(currentSettings), Constants.AppName);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed to toggle lock display policy: {ex.Message}");
            }
        }

        /// <summary>
        /// Re-applies the current awake state after a power event.
        /// Called when WM_POWERBROADCAST indicates system wake or power source change: Windows
        /// ends power requests when the user puts the computer to sleep, and on battery power
        /// after a while.
        /// </summary>
        internal static void ReapplyAwakeState()
        {
            if (CurrentOperatingMode == AwakeMode.PASSIVE)
            {
                // No need to reapply in passive mode
                return;
            }

            Logger.LogInfo("Power event received. Reapplying awake state for mode: " + CurrentOperatingMode);
            ApplyAwakeState();

            // The computer may have slept through the end of the keep-awake.
            RescheduleTimers();
        }

        /// <summary>
        /// The clock was set. A keep-awake that lasts until a date and time has to look at it again.
        /// </summary>
        internal static void OnTimeChanged()
        {
            if (CurrentOperatingMode == AwakeMode.EXPIRABLE)
            {
                ScheduleExpiry();
            }
        }

        /// <summary>
        /// The session was locked or unlocked, or changed in another way (WM_WTSSESSION_CHANGE).
        /// </summary>
        internal static void OnSessionChange(int reason)
        {
            _isScreenLocked = SessionStateController.ApplySessionSwitch(reason, _isScreenLocked);
            ReapplyAwakeState();
        }

        /// <summary>
        /// Starts following whether the session is locked, once that makes a difference. Awake
        /// then finds out how things stand and is told about every change.
        /// </summary>
        internal static void TrackSessionStateIfNeeded()
        {
            if (_sessionTracked || !NeedsSessionState || !TrayHelper.TrackSession())
            {
                return;
            }

            _sessionTracked = true;

            // Asked after the notifications are on, so that no change can slip through between
            // the two.
            _isScreenLocked = SessionStateController.InitializeLockState(SessionStateDetector.IsWorkstationLocked);
            if (_isScreenLocked)
            {
                ApplyAwakeState();
            }
        }

        internal static void OnTimer(TimerId timer)
        {
            if (timer == TimerId.Expiry)
            {
                OnExpiryTimer();
            }
            else
            {
                OnTooltipTimer();
            }
        }

        internal static void SetModeShellIcon(bool forceAdd = false)
        {
            if (_exiting)
            {
                // The icon is about to be removed.
                return;
            }

            Icon icon = TrayHelper.DefaultAwakeIcon;
            string text = Constants.FullAppName;

            switch (CurrentOperatingMode)
            {
                case AwakeMode.INDEFINITE:
                    text = TrayText.Indefinite(Resources.AWAKE_TRAY_TEXT_INDEFINITE, Resources.AWAKE_TRAY_DISPLAY, GetScreenStateString(), _processId);
                    icon = TrayHelper.IndefiniteIcon;
                    break;

                case AwakeMode.PASSIVE:
                    text = TrayText.Passive(Resources.AWAKE_SCREEN_OFF);
                    icon = TrayHelper.DisabledIcon;
                    break;

                case AwakeMode.EXPIRABLE:
                    text = TrayText.Expirable(Resources.AWAKE_TRAY_UNTIL, _expireAt, CultureInfo.CurrentCulture, Resources.AWAKE_TRAY_DISPLAY, GetScreenStateString());
                    icon = TrayHelper.ExpirableIcon;
                    break;

                case AwakeMode.TIMED:
                    text = _countdownShown
                        ? TrayText.TimedRemaining(GetTimedRemainingMilliseconds() / 1000, Resources.AWAKE_TRAY_REMAINING, Resources.AWAKE_TRAY_DISPLAY, GetScreenStateString())
                        : TrayText.Timed(Resources.AWAKE_TRAY_TEXT_TIMED, Resources.AWAKE_TRAY_DISPLAY, GetScreenStateString());
                    icon = TrayHelper.TimedIcon;
                    break;
            }

            TrayHelper.SetShellIcon(text, icon, forceAdd);
        }

        /// <summary>
        /// Performs a clean exit from Awake.
        /// </summary>
        /// <param name="exitCode">Exit code to exit with.</param>
        [DoesNotReturn]
        internal static void CompleteExit(int exitCode)
        {
            if (!_exiting)
            {
                _exiting = true;

                // Whatever goes wrong on the way out, Awake still exits.
                try
                {
                    // First of all: an Awake that is started while this one leaves finds the
                    // session free.
                    Program.ReleaseInstanceMutex();

                    SetPassiveKeepAwake(updateSettings: false);
                    TrayHelper.Close();
                    TrayHelper.DisposeIcons();
                }
                catch (Exception e)
                {
                    Logger.LogError("Error while exiting: " + e);
                }
            }

            Environment.Exit(exitCode);
        }

        /// <summary>
        /// Gets the operating system for logging purposes.
        /// </summary>
        /// <returns>Returns the string representing the current OS build.</returns>
        internal static string GetOperatingSystemBuild()
        {
            try
            {
                RegistryKey? registryKey = Registry.LocalMachine.OpenSubKey(Constants.BuildRegistryLocation);

                if (registryKey != null)
                {
                    string versionString = $"{registryKey.GetValue("ProductName")} {registryKey.GetValue("DisplayVersion")} {registryKey.GetValue("BuildLabEx")}";
                    return versionString;
                }
                else
                {
                    Logger.LogError("Registry key acquisition for OS failed.");
                    return string.Empty;
                }
            }
            catch (Exception ex)
            {
                Logger.LogError($"Could not get registry key for the build number. Error: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// Generates the default system tray options in situations where no custom options are provided.
        /// </summary>
        /// <returns>Returns a dictionary of default Awake timed interval options.</returns>
        internal static Dictionary<string, uint> GetDefaultTrayOptions()
        {
            Dictionary<string, uint> optionsList = new()
            {
                { string.Format(CultureInfo.InvariantCulture, AwakeMinutes, 30), 1800 },
                { string.Format(CultureInfo.InvariantCulture, AwakeHour, 1), 3600 },
                { string.Format(CultureInfo.InvariantCulture, AwakeHours, 2), 7200 },
            };
            return optionsList;
        }

        private static string GetScreenStateString()
        {
            return _isDisplayOn ? Resources.AWAKE_SCREEN_ON : Resources.AWAKE_SCREEN_OFF;
        }

        // Asks Windows for what the current mode needs, and for nothing in the passive mode.
        private static void ApplyAwakeState()
        {
            bool passive = CurrentOperatingMode == AwakeMode.PASSIVE;

            PowerRequestTypes types = passive
                ? PowerRequestTypes.None
                : AwakeStateCalculator.ComputeAwakeState(_isDisplayOn, _isScreenLocked, _allowDisplayOffWhileLocked);

            if (!PowerRequest.Set(types, passive ? string.Empty : GetPowerRequestReason()))
            {
                Logger.LogError("Failed to set the power request to " + PowerRequest.Describe(types) + ". Reverting to passive mode.");

                StopTimers();
                CurrentOperatingMode = AwakeMode.PASSIVE;
                PowerRequest.Set(PowerRequestTypes.None, string.Empty);

                if (!IsUsingPowerToysConfig && !_exiting)
                {
                    // Started on its own, Awake is there to keep the computer awake in the one
                    // way it was asked to. It cannot, and says so by how it exits: it would
                    // otherwise sit in the notification area for good, doing nothing. With the
                    // settings of PowerToys it stays, shows that it is off, and can be asked again.
                    Program.Exit(Resources.AWAKE_EXIT_MESSAGE, 1);
                }

                SetModeShellIcon();
                return;
            }

            TrackSessionStateIfNeeded();
        }

        // Why Awake keeps the computer awake, for whoever looks at the power requests of the
        // system: the name of the mode as the tray menu has it.
        private static string GetPowerRequestReason()
        {
            string mode = CurrentOperatingMode switch
            {
                AwakeMode.TIMED => Resources.AWAKE_KEEP_ON_INTERVAL,
                AwakeMode.EXPIRABLE => Resources.AWAKE_KEEP_UNTIL_EXPIRATION,
                _ => Resources.AWAKE_KEEP_INDEFINITELY,
            };

            string reason = Constants.FullAppName + ": " + mode;

            // As in the tooltip: the process an indefinite keep-awake lasts for.
            return CurrentOperatingMode == AwakeMode.INDEFINITE && _processId != 0
                ? reason + " (PID: " + _processId + ")"
                : reason;
        }

        // Ends the keep-awake that is under way. What comes next starts from there, or is written
        // to the settings file first and starts when that change is read.
        private static void CancelKeepAwake()
        {
            Logger.LogInfo("Canceling existing timer and resetting state...");

            StopTimers();
            PowerRequest.Set(PowerRequestTypes.None, string.Empty);
        }

        private static void StopTimers()
        {
            TrayHelper.KillTimer(TimerId.Expiry);
            TrayHelper.KillTimer(TimerId.Tooltip);
        }

        private static void RescheduleTimers()
        {
            if (CurrentOperatingMode is AwakeMode.TIMED or AwakeMode.EXPIRABLE)
            {
                ScheduleExpiry();
            }

            if (CurrentOperatingMode == AwakeMode.TIMED && _countdownShown)
            {
                RefreshCountdown();
            }
        }

        private static long GetTimedRemainingMilliseconds()
        {
            return _timedDeadline - Environment.TickCount64;
        }

        private static long GetRemainingMilliseconds()
        {
            return CurrentOperatingMode == AwakeMode.TIMED
                ? GetTimedRemainingMilliseconds()
                : (_expireAt.UtcTicks - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerMillisecond;
        }

        private static void ScheduleExpiry()
        {
            long remaining = GetRemainingMilliseconds();

            if (remaining <= 0)
            {
                // Due already. It still ends from the timer, which keeps whoever asked for this
                // out of the middle of it.
                TrayHelper.SetTimer(TimerId.Expiry, 1, Native.Constants.TIMERV_DEFAULT_COALESCING);
            }
            else if (remaining > PreciseTimerMilliseconds)
            {
                long wait = Math.Min(remaining - (PreciseTimerMilliseconds / 2), LongestTimerMilliseconds);
                TrayHelper.SetTimer(TimerId.Expiry, (uint)wait, (uint)(PreciseTimerMilliseconds / 4));
            }
            else
            {
                TrayHelper.SetTimer(TimerId.Expiry, (uint)remaining + 1, Native.Constants.TIMERV_DEFAULT_COALESCING);
            }
        }

        private static void OnExpiryTimer()
        {
            if (CurrentOperatingMode is not (AwakeMode.TIMED or AwakeMode.EXPIRABLE))
            {
                TrayHelper.KillTimer(TimerId.Expiry);
                return;
            }

            if (GetRemainingMilliseconds() > 0)
            {
                ScheduleExpiry();
                return;
            }

            HandleTimerCompletion(CurrentOperatingMode == AwakeMode.TIMED ? "timed" : "expirable");
        }

        /// <summary>
        /// Handles the common logic that should execute when a keep-awake timer completes. Resets
        /// the application state to Passive if configured; otherwise it exits.
        /// </summary>
        private static void HandleTimerCompletion(string timerType)
        {
            Logger.LogInfo("Completed " + timerType + " keep-awake.");
            StopTimers();

            if (IsUsingPowerToysConfig)
            {
                // If running under PowerToys settings, just revert to the default Passive state.
                SetPassiveKeepAwake();
            }
            else
            {
                // If running as a standalone process, exit cleanly.
                Logger.LogInfo("Exiting after " + timerType + " keep-awake.");
                CompleteExit(Environment.ExitCode);
            }
        }

        private static void OnTooltipTimer()
        {
            if (CurrentOperatingMode != AwakeMode.TIMED)
            {
                TrayHelper.KillTimer(TimerId.Tooltip);
                return;
            }

            _countdownShown = true;
            RefreshCountdown();
        }

        // Shows the remaining time and sets the timer for the next time the text has to change.
        private static void RefreshCountdown()
        {
            long remaining = GetTimedRemainingMilliseconds();
            if (remaining <= 0)
            {
                // The keep-awake is over; the expiry timer is about to end it.
                TrayHelper.KillTimer(TimerId.Tooltip);
                return;
            }

            SetModeShellIcon();

            // The moment the number of seconds changes.
            TrayHelper.SetTimer(TimerId.Tooltip, (uint)(remaining % 1000) + 1, Native.Constants.TIMERV_DEFAULT_COALESCING);
        }
    }
}
