// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Core.Native.Shell32;
using Awake.Core.Native.User32;
using Awake.Properties;
using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library;

namespace Awake.Core
{
    /// <summary>
    /// Helper class used to manage the system tray.
    /// </summary>
    /// <remarks>
    /// <para>Because Awake is a console application, there is no built-in way to embed UI
    /// components so we have to heavily rely on the native Windows API.</para>
    /// <para>The hidden window created here is where everything Awake reacts to arrives: the tray
    /// icon, its menu, timers, power and session events, and the messages that tell that the
    /// PowerToys runner, the process Awake is bound to or the settings file want attention. One
    /// thread, the main thread, takes them one at a time.</para>
    /// </remarks>
    internal static unsafe class TrayHelper
    {
        /// <summary>Posted when the PowerToys runner signals Awake to exit.</summary>
        internal const uint ExitSignalMessage = Native.Constants.WM_APP + 1;

        /// <summary>Posted when the process Awake is bound to has ended.</summary>
        internal const uint BoundProcessExitedMessage = Native.Constants.WM_APP + 2;

        /// <summary>Posted when the settings file changed.</summary>
        internal const uint SettingsChangedMessage = Native.Constants.WM_APP + 3;

        /// <summary>Posted when the console window is closed or Ctrl+C is pressed in it.</summary>
        internal const uint ConsoleControlMessage = Native.Constants.WM_APP + 4;

        internal static readonly Icon DefaultAwakeIcon = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets/Awake/awake.ico"));
        internal static readonly Icon TimedIcon = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets/Awake/timed.ico"));
        internal static readonly Icon ExpirableIcon = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets/Awake/expirable.ico"));
        internal static readonly Icon IndefiniteIcon = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets/Awake/indefinite.ico"));
        internal static readonly Icon DisabledIcon = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets/Awake/disabled.ico"));

        private const uint FirstApplicationMessage = ExitSignalMessage;
        private const uint LastApplicationMessage = ConsoleControlMessage;

        private const int TrayIconId = 1000;

        // Showing the icon can fail while Explorer is starting or restarting. It is tried again
        // after 500 ms, then 1000 ms, then every 2000 ms.
        private const int MaximumAddAttempts = 10;
        private const int AddRetryBaseMilliseconds = 500;
        private const int AddRetryMaximumMilliseconds = 2000;

        private static nint _window;
        private static uint _taskbarCreatedMessage;

        // What the messages Awake posts to itself carry, for the window to know them by.
        private static nint _messageKey;

        // What the icon is to show, whether the shell was asked for it and whether it has it.
        private static string _text = Constants.FullAppName;
        private static Icon _icon = DefaultAwakeIcon;
        private static bool _iconAnnounced;
        private static bool _iconAdded;
        private static int _addAttempts;

        private static bool _sessionTracked;

        private static IntPtr TrayMenu { get; set; }

        /// <summary>
        /// Disposes of all icon resources to prevent GDI handle leaks.
        /// </summary>
        internal static void DisposeIcons()
        {
            DefaultAwakeIcon?.Dispose();
            TimedIcon?.Dispose();
            ExpirableIcon?.Dispose();
            IndefiniteIcon?.Dispose();
            DisabledIcon?.Dispose();
        }

        /// <summary>
        /// Creates the hidden window that receives Awake's messages.
        /// </summary>
        internal static bool CreateWindow()
        {
            nint instance = Bridge.GetModuleHandleW(null);

            // Something no other program comes up with: the time, to the tick, and this process.
            long now;
            Bridge.GetSystemTimePreciseAsFileTime(&now);
            _messageKey = (nint)(now ^ ((long)Bridge.GetCurrentProcessId() << 32)) | 1;

            fixed (char* className = Constants.TrayWindowId, title = Constants.FullAppName, taskbarCreated = "TaskbarCreated")
            {
                _taskbarCreatedMessage = Bridge.RegisterWindowMessageW(taskbarCreated);

                WndClassEx windowClass = default;
                windowClass.CbSize = (uint)sizeof(WndClassEx);
                windowClass.LpfnWndProc = &WindowProcedure;
                windowClass.HInstance = instance;
                windowClass.LpszClassName = className;

                Bridge.RegisterClassExW(&windowClass);

                // A popup window that is never shown: no caption, no frame, nothing to draw.
                _window = Bridge.CreateWindowExW(0, className, title, Native.Constants.WS_POPUP, 0, 0, 0, 0, 0, 0, instance, null);

                if (_window == 0)
                {
                    int error = Marshal.GetLastSystemError();
                    Logger.LogError("Failed to properly initialize the tray. Failed to create the window. Error code: " + error);
                    return false;
                }
            }

            Logger.LogInfo("Created HWND for the window: " + _window);

            NativeWait.Initialize(_window, _messageKey);
            return true;
        }

        /// <summary>
        /// Posts one of Awake's own messages to its window. May be called from any thread.
        /// </summary>
        /// <returns>false when there is no window, or the message could not be posted.</returns>
        internal static bool PostToSelf(uint message, nuint wParam = 0)
        {
            nint window = _window;
            return window != 0 && Bridge.PostMessageW(window, message, wParam, _messageKey) != 0;
        }

        internal static void RunMessageLoop()
        {
            Msg message;
            while (Bridge.GetMessageW(&message, 0, 0, 0) > 0)
            {
                Bridge.DispatchMessageW(&message);
            }

            Logger.LogInfo("Message loop terminated.");
        }

        /// <summary>
        /// Sets a timer of the message window; setting a timer that is already set starts it
        /// anew. The timers go on until they are stopped.
        /// </summary>
        /// <param name="timer">The timer.</param>
        /// <param name="milliseconds">How long from now, and from then on how often.</param>
        /// <param name="tolerance">How many milliseconds late the system may be in order to do
        /// several things in one go, or zero for the usual precision of a timer.</param>
        internal static void SetTimer(TimerId timer, uint milliseconds, uint tolerance)
        {
            if (_window != 0)
            {
                Bridge.SetCoalescableTimer(_window, (nuint)timer, milliseconds, null, tolerance);
            }
        }

        internal static void KillTimer(TimerId timer)
        {
            if (_window != 0)
            {
                _ = Bridge.KillTimer(_window, (nuint)timer);
            }
        }

        /// <summary>
        /// Sets what the tray icon shows.
        /// </summary>
        internal static void SetShellIcon(string text, Icon icon, bool forceAdd = false)
        {
            _text = text;
            _icon = icon;

            if (_window == 0)
            {
                return;
            }

            if (forceAdd)
            {
                // Explorer started anew and knows nothing of the icon it had.
                _iconAdded = false;
                _addAttempts = 0;
            }

            UpdateShellIcon();
        }

        /// <summary>
        /// Asks to be told when the session is locked and unlocked.
        /// </summary>
        internal static bool TrackSession()
        {
            if (_window == 0)
            {
                return false;
            }

            if (!_sessionTracked)
            {
                _sessionTracked = Bridge.WTSRegisterSessionNotification(_window, Native.Constants.NOTIFY_FOR_THIS_SESSION) != 0;
            }

            return _sessionTracked;
        }

        /// <summary>
        /// Removes the tray icon and closes the window.
        /// </summary>
        internal static void Close()
        {
            nint window = _window;
            if (window == 0)
            {
                return;
            }

            if (_iconAnnounced)
            {
                // Also when the shell never said that it has the icon: an answer that did not
                // come in time is not a no.
                NotifyIconData data = new()
                {
                    CbSize = Marshal.SizeOf<NotifyIconData>(),
                    HWnd = window,
                    UId = TrayIconId,
                };
                Bridge.Shell_NotifyIcon(Native.Constants.NIM_DELETE, ref data);
                _iconAnnounced = false;
                _iconAdded = false;
            }

            if (_sessionTracked)
            {
                _ = Bridge.WTSUnRegisterSessionNotification(window);
                _sessionTracked = false;
            }

            // From here on timers and icon updates have nowhere to go.
            _window = 0;
            _ = Bridge.DestroyWindow(window);
        }

        [UnmanagedCallersOnly]
        private static nint WindowProcedure(nint hWnd, uint message, nuint wParam, nint lParam)
        {
            nint result;

            try
            {
                result = WndProc(hWnd, message, wParam, lParam);
            }
            catch (Exception e)
            {
                Logger.LogError("Error in tray thread execution: " + e);
                result = 0;
            }

            return result;
        }

        private static nint WndProc(nint hWnd, uint message, nuint wParam, nint lParam)
        {
            switch (message)
            {
                case Native.Constants.WM_USER:
                    if ((uint)lParam is Native.Constants.WM_LBUTTONDOWN or Native.Constants.WM_RBUTTONDOWN)
                    {
                        // Show the context menu associated with the tray icon
                        ShowContextMenu(hWnd);
                    }

                    return 0;

                case Native.Constants.WM_TIMER:
                    OnTimer((TimerId)(uint)wParam);
                    return 0;

                case Native.Constants.WM_COMMAND:
                    OnCommand((uint)wParam & 0xFFFF);
                    return 0;

                case Native.Constants.WM_POWERBROADCAST:
                    int eventType = (int)wParam;
                    if (eventType == Native.Constants.PBT_APMRESUMEAUTOMATIC ||
                        eventType == Native.Constants.PBT_APMRESUMESUSPEND ||
                        eventType == Native.Constants.PBT_APMPOWERSTATUSCHANGE)
                    {
                        Manager.ReapplyAwakeState();
                    }

                    break;

                case Native.Constants.WM_WTSSESSION_CHANGE:
                    Manager.OnSessionChange((int)wParam);
                    return 0;

                case Native.Constants.WM_TIMECHANGE:
                    Manager.OnTimeChanged();
                    break;

                case Native.Constants.WM_SYSCOMMAND:
                    if (((uint)wParam & 0xFFF0) == Native.Constants.SC_CLOSE)
                    {
                        // Alt+F4 while the window still has the focus the tray menu gave it. That
                        // is not a request to quit Awake.
                        return 0;
                    }

                    break;

                case Native.Constants.WM_CLOSE:
                    // Something asks Awake to close, the polite way.
                    Program.Exit(Resources.AWAKE_EXIT_MESSAGE, Environment.ExitCode);
                    return 0;

                case Native.Constants.WM_ENDSESSION:
                    if (wParam != 0)
                    {
                        if (((ulong)lParam & Native.Constants.ENDSESSION_CLOSEAPP) == 0)
                        {
                            // The user signs out, or Windows shuts down. Explorer and the session
                            // go as well and take the icon and the session notifications with
                            // them; asking for either to be taken back would only make everybody
                            // wait for an Explorer that is busy leaving. When it is just Awake
                            // that is asked to close, for an update, both are taken back as always.
                            _iconAnnounced = false;
                            _sessionTracked = false;
                        }

                        // Leave in good order while there is time: what is in the log gets written.
                        Program.Exit(Resources.AWAKE_EXIT_MESSAGE, Environment.ExitCode);
                    }

                    break;

                case Native.Constants.WM_DESTROY:
                    if (hWnd == _window)
                    {
                        // Not Awake's doing. Without the window there is nothing left to do.
                        _window = 0;
                        Bridge.PostQuitMessage(0);
                    }

                    break;

                default:
                    if (message >= FirstApplicationMessage && message <= LastApplicationMessage)
                    {
                        // Awake's messages to itself carry its key. A message with one of these
                        // numbers and without the key comes from a program that sends its own
                        // messages to every window there is, and means nothing here.
                        if (lParam == _messageKey)
                        {
                            Program.OnApplicationMessage(message, wParam);
                        }

                        return 0;
                    }

                    if (message == _taskbarCreatedMessage && message != 0)
                    {
                        Logger.LogInfo("Taskbar re-created");
                        Manager.SetModeShellIcon(forceAdd: true);
                    }

                    break;
            }

            return Bridge.DefWindowProcW(hWnd, message, wParam, lParam);
        }

        private static void OnTimer(TimerId timer)
        {
            switch (timer)
            {
                case TimerId.Expiry:
                case TimerId.Tooltip:
                    Manager.OnTimer(timer);
                    break;

                case TimerId.SettingsChange:
                    Program.OnSettingsChangeTimer();
                    break;

                case TimerId.TrayIcon:
                    KillTimer(timer);
                    if (!_iconAdded)
                    {
                        UpdateShellIcon();
                    }

                    break;

                default:
                    KillTimer(timer);
                    break;
            }
        }

        // A command chosen in the tray menu.
        private static void OnCommand(uint command)
        {
            switch (command)
            {
                case (uint)TrayCommands.TC_EXIT:
                    {
                        Manager.CompleteExit(Environment.ExitCode);
                        break;
                    }

                case (uint)TrayCommands.TC_DISPLAY_SETTING:
                    {
                        Manager.SetDisplay();
                        break;
                    }

                case (uint)TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED:
                    {
                        Manager.ToggleAllowDisplayOffWhileLocked();
                        break;
                    }

                case (uint)TrayCommands.TC_MODE_INDEFINITE:
                    {
                        AwakeSettings settings = Manager.ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                        Manager.SetIndefiniteKeepAwake(keepDisplayOn: settings.Properties.KeepDisplayOn);
                        break;
                    }

                case (uint)TrayCommands.TC_MODE_PASSIVE:
                    {
                        Manager.SetPassiveKeepAwake();
                        break;
                    }

                default:
                    {
                        // Custom tray time commands start at TC_TIME and increment by 1 for each entry.
                        // Check if this command falls within the custom time range.
                        if (command >= (uint)TrayCommands.TC_TIME)
                        {
                            AwakeSettings settings = Manager.ModuleSettings!.GetSettings<AwakeSettings>(Constants.AppName) ?? new AwakeSettings();
                            if (settings.Properties.CustomTrayTimes.Count == 0)
                            {
                                settings.Properties.CustomTrayTimes.AddRange(Manager.GetDefaultTrayOptions());
                            }

                            int index = (int)command - (int)TrayCommands.TC_TIME;

                            if (index >= 0 && index < settings.Properties.CustomTrayTimes.Count)
                            {
                                uint targetTime = settings.Properties.CustomTrayTimes.Values.Skip(index).First();
                                Manager.SetTimedKeepAwake(targetTime, keepDisplayOn: settings.Properties.KeepDisplayOn);
                            }
                            else
                            {
                                Logger.LogError($"Custom tray time index {index} is out of range. Available entries: {settings.Properties.CustomTrayTimes.Count}");
                            }
                        }

                        break;
                    }
            }
        }

        private static void ShowContextMenu(nint hWnd)
        {
            if (TrayMenu == IntPtr.Zero)
            {
                Logger.LogError("Tried to create a context menu while the TrayMenu object is a null pointer. Normal when used in standalone mode.");
                return;
            }

            Bridge.SetForegroundWindow(hWnd);

            // Get cursor position in screen coordinates
            Bridge.GetCursorPos(out Native.User32.Point cursorPos);

            // Set menu information
            MenuInfo menuInfo = new()
            {
                CbSize = (uint)Marshal.SizeOf<MenuInfo>(),
                FMask = Native.Constants.MIM_STYLE,
                DwStyle = Native.Constants.MNS_AUTO_DISMISS,
            };
            Bridge.SetMenuInfo(TrayMenu, ref menuInfo);

            // Display the context menu at the cursor position
            Bridge.TrackPopupMenuEx(
                  TrayMenu,
                  Native.Constants.TPM_LEFT_ALIGN | Native.Constants.TPM_BOTTOMALIGN | Native.Constants.TPM_LEFT_BUTTON,
                  cursorPos.X,
                  cursorPos.Y,
                  hWnd,
                  IntPtr.Zero);
        }

        internal static void SetTray(AwakeSettings settings, bool startedFromPowerToys)
        {
            SetTray(
                settings.Properties.KeepDisplayOn,
                settings.Properties.AllowDisplayOffWhileLocked,
                settings.Properties.Mode,
                settings.Properties.CustomTrayTimes,
                startedFromPowerToys);
        }

        public static void SetTray(bool keepDisplayOn, bool allowDisplayOffWhileLocked, AwakeMode mode, Dictionary<string, uint> trayTimeShortcuts, bool startedFromPowerToys)
        {
            ClearExistingTrayMenu();
            CreateNewTrayMenu(startedFromPowerToys, keepDisplayOn, allowDisplayOffWhileLocked, mode);

            InsertAwakeModeMenuItems(mode);

            EnsureDefaultTrayTimeShortcuts(trayTimeShortcuts);
            CreateAwakeTimeSubMenu(trayTimeShortcuts, mode == AwakeMode.TIMED);
        }

        private static void ClearExistingTrayMenu()
        {
            if (TrayMenu != IntPtr.Zero && !Bridge.DestroyMenu(TrayMenu))
            {
                int errorCode = Marshal.GetLastWin32Error();
                Logger.LogError($"Failed to destroy menu: {errorCode}");
            }
        }

        private static void CreateNewTrayMenu(bool startedFromPowerToys, bool keepDisplayOn, bool allowDisplayOffWhileLocked, AwakeMode mode)
        {
            TrayMenu = Bridge.CreatePopupMenu();

            if (TrayMenu == IntPtr.Zero)
            {
                return;
            }

            if (!startedFromPowerToys)
            {
                InsertMenuItem(0, TrayCommands.TC_EXIT, Resources.AWAKE_EXIT);
            }

            InsertMenuItem(0, TrayCommands.TC_DISPLAY_SETTING, Resources.AWAKE_KEEP_SCREEN_ON, keepDisplayOn, mode == AwakeMode.PASSIVE);
            InsertMenuItem(1, TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED, Resources.AWAKE_ALLOW_DISPLAY_OFF_LOCKED, allowDisplayOffWhileLocked, mode == AwakeMode.PASSIVE || !keepDisplayOn);

            if (!startedFromPowerToys)
            {
                InsertSeparator(2);
            }
        }

        private static void InsertMenuItem(int position, TrayCommands command, string text, bool checkedState = false, bool disabled = false)
        {
            uint state = Native.Constants.MF_BYPOSITION | Native.Constants.MF_STRING;
            state |= checkedState ? Native.Constants.MF_CHECKED : Native.Constants.MF_UNCHECKED;
            state |= disabled ? Native.Constants.MF_DISABLED : Native.Constants.MF_ENABLED;

            Bridge.InsertMenu(TrayMenu, (uint)position, state, (uint)command, text);
        }

        private static void InsertSeparator(int position)
        {
            Bridge.InsertMenu(TrayMenu, (uint)position, Native.Constants.MF_BYPOSITION | Native.Constants.MF_SEPARATOR, 0, string.Empty);
        }

        private static void EnsureDefaultTrayTimeShortcuts(Dictionary<string, uint> trayTimeShortcuts)
        {
            if (trayTimeShortcuts.Count == 0)
            {
                trayTimeShortcuts.AddRange(Manager.GetDefaultTrayOptions());
            }
        }

        private static void CreateAwakeTimeSubMenu(Dictionary<string, uint> trayTimeShortcuts, bool isChecked = false)
        {
            nint awakeTimeMenu = Bridge.CreatePopupMenu();
            int i = 0;
            foreach (var shortcut in trayTimeShortcuts)
            {
                Bridge.InsertMenu(awakeTimeMenu, (uint)i, Native.Constants.MF_BYPOSITION | Native.Constants.MF_STRING, (uint)TrayCommands.TC_TIME + (uint)i, shortcut.Key);
                i++;
            }

            Bridge.InsertMenu(TrayMenu, 0, Native.Constants.MF_BYPOSITION | Native.Constants.MF_POPUP | (isChecked ? Native.Constants.MF_CHECKED : Native.Constants.MF_UNCHECKED), (uint)awakeTimeMenu, Resources.AWAKE_KEEP_ON_INTERVAL);
        }

        private static void InsertAwakeModeMenuItems(AwakeMode mode)
        {
            InsertSeparator(0);

            InsertMenuItem(0, TrayCommands.TC_MODE_PASSIVE, Resources.AWAKE_OFF, mode == AwakeMode.PASSIVE);
            InsertMenuItem(0, TrayCommands.TC_MODE_INDEFINITE, Resources.AWAKE_KEEP_INDEFINITELY, mode == AwakeMode.INDEFINITE);
            InsertMenuItem(0, TrayCommands.TC_MODE_EXPIRABLE, Resources.AWAKE_KEEP_UNTIL_EXPIRATION, mode == AwakeMode.EXPIRABLE, true);
        }

        // Tells the shell about the icon: adds it when the shell does not have it, changes it
        // when it does.
        private static void UpdateShellIcon()
        {
            nint window = _window;
            if (window == 0)
            {
                return;
            }

            NotifyIconData data = new()
            {
                CbSize = Marshal.SizeOf<NotifyIconData>(),
                HWnd = window,
                UId = TrayIconId,
                UFlags = Native.Constants.NIF_ICON | Native.Constants.NIF_TIP | Native.Constants.NIF_MESSAGE,
                UCallbackMessage = (int)Native.Constants.WM_USER,
                HIcon = _icon.Handle,
                SzTip = _text,
            };

            if (_iconAdded && Bridge.Shell_NotifyIcon(Native.Constants.NIM_MODIFY, ref data))
            {
                return;
            }

            // Not there yet, or no longer: Explorer may have started anew without Awake hearing
            // of it yet.
            _iconAnnounced = true;

            bool added = Bridge.Shell_NotifyIcon(Native.Constants.NIM_ADD, ref data);
            int errorCode = added ? 0 : Marshal.GetLastWin32Error();

            if (!added && !_iconAdded)
            {
                // An earlier attempt may have got through after all although it was reported
                // as failed. In that case the icon is there and can be changed.
                added = Bridge.Shell_NotifyIcon(Native.Constants.NIM_MODIFY, ref data);
            }

            if (added)
            {
                if (_addAttempts > 0)
                {
                    Logger.LogInfo("Successfully set shell icon on attempt " + (_addAttempts + 1) + ". Action: Add");
                }

                _iconAdded = true;
                _addAttempts = 0;
                KillTimer(TimerId.TrayIcon);
                return;
            }

            _iconAdded = false;
            _addAttempts++;

            Logger.LogInfo("Could not set the shell icon. Action: Add, error code: " + errorCode + ", attempt: " + _addAttempts + "/" + MaximumAddAttempts + ". HIcon handle is " + data.HIcon + " and HWnd is " + window + ".");

            if (_addAttempts >= MaximumAddAttempts)
            {
                // Give up for now. The icon is added when Explorer announces its taskbar, or
                // the next time there is something new to show.
                Logger.LogError("Failed to change tray icon after " + MaximumAddAttempts + " attempts. Action: Add and error code: " + errorCode + ".");
                _addAttempts = 0;
                KillTimer(TimerId.TrayIcon);
                return;
            }

            int delay = Math.Min(AddRetryBaseMilliseconds * (1 << (_addAttempts - 1)), AddRetryMaximumMilliseconds);
            SetTimer(TimerId.TrayIcon, (uint)delay, Native.Constants.TIMERV_DEFAULT_COALESCING);
        }
    }
}
