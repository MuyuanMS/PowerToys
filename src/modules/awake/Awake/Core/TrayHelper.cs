// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Core.Native.Shell32;
using Awake.Core.Native.User32;
using Awake.Core.Settings;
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

        /// <summary>Posted when something changed in the settings folder.</summary>
        internal const uint SettingsChangedMessage = Native.Constants.WM_APP + 3;

        /// <summary>Posted when the console window is closed or Ctrl+C is pressed in it.</summary>
        internal const uint ConsoleControlMessage = Native.Constants.WM_APP + 4;

        private const uint FirstApplicationMessage = ExitSignalMessage;
        private const uint LastApplicationMessage = ConsoleControlMessage;

        private const uint TrayIconId = 1000;
        private const uint TrayCallbackMessage = Native.Constants.WM_USER;

        // Showing the icon can fail while Explorer is starting or restarting. It is tried again
        // after 500 ms, then 1000 ms, then every 2000 ms.
        private const int MaximumAddAttempts = 10;
        private const int AddRetryBaseMilliseconds = 500;
        private const int AddRetryMaximumMilliseconds = 2000;

        // The name tray commands are logged under, as it always has been.
        private const string TrayCommandCallerName = "WndProc";

        private static nint _window;
        private static uint _taskbarCreatedMessage;

        // What the messages Awake posts to itself carry, for the window to know them by.
        private static nint _messageKey;

        // What the icon is to show, whether the shell was asked for it and whether it has it.
        private static string? _text;
        private static TrayIcon _icon;
        private static bool _iconAnnounced;
        private static bool _iconAdded;
        private static int _addAttempts;

        // The icons loaded so far, the scaling of the display they were loaded for, and the icons
        // that could not be loaded, a bit for each.
        private static nint[]? _icons;
        private static uint _iconDpi;
        private static uint _iconsUnavailable;

        private static bool _sessionTracked;

        private static bool _menuOpen;

        private static IntPtr TrayMenu { get; set; }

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
        internal static void SetShellIcon(string text, TrayIcon icon, bool forceAdd = false)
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
                NotifyIconData data = default;
                data.CbSize = (uint)sizeof(NotifyIconData);
                data.HWnd = window;
                data.UId = TrayIconId;
                _ = Bridge.Shell_NotifyIconW(Native.Constants.NIM_DELETE, &data);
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
                case TrayCallbackMessage:
                    OnTrayNotification(hWnd, wParam, lParam);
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

                case Native.Constants.WM_DISPLAYCHANGE:
                    // The resolution or the scaling of a display changed, or the displays were
                    // arranged differently.
                    RefreshIconSize();
                    break;

                case Native.Constants.WM_SETTINGCHANGE:
                    if ((uint)wParam == Native.Constants.SPI_SETWORKAREA)
                    {
                        // The taskbar changed its size or went to another display.
                        RefreshIconSize();
                    }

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

                        // The new taskbar may be on a display with another scaling.
                        if (GetTrayDpi() != _iconDpi)
                        {
                            DiscardIcons();
                        }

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

                case TimerId.SettingsRetry:
                case TimerId.SettingsSave:
                case TimerId.SettingsWatch:
                    SettingsController.OnTimer(timer);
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

        // The shell tells what happens to the icon. With version 4 of that interface, which Awake
        // asks for, the low word of lParam is what happened and the high word is the icon; wParam
        // holds where on the screen. A message that only carries what happened, the older form,
        // is understood as well.
        private static void OnTrayNotification(nint hWnd, nuint wParam, nint lParam)
        {
            // Either form names the icon. A message that does not is not the shell's.
            if ((((ulong)lParam >> 16) & 0xFFFF) != TrayIconId && (ulong)wParam != TrayIconId)
            {
                return;
            }

            switch ((uint)lParam & 0xFFFF)
            {
                case Native.Constants.WM_MOUSEMOVE:
                    Manager.OnTrayHover();
                    break;

                case Native.Constants.NIN_POPUPOPEN:
                    Manager.OnTooltipVisibilityChanged(true);
                    break;

                case Native.Constants.NIN_POPUPCLOSE:
                    Manager.OnTooltipVisibilityChanged(false);
                    break;

                case Native.Constants.WM_LBUTTONDOWN:
                case Native.Constants.WM_RBUTTONDOWN:
                case Native.Constants.NIN_KEYSELECT:
                case Native.Constants.WM_CONTEXTMENU:
                    // Show the context menu associated with the tray icon: at a click with either
                    // mouse button, and at Enter, the space bar, the menu key or Shift+F10 while
                    // the icon has the focus. The taskbar of Windows 11 reports those keys as
                    // clicks; older ones report them as what they are.
                    ShowContextMenu(hWnd, wParam, lParam);
                    break;
            }
        }

        // A command chosen in the tray menu.
        private static void OnCommand(uint command)
        {
            switch ((TrayCommands)command)
            {
                case TrayCommands.TC_EXIT:
                    Manager.CompleteExit(Environment.ExitCode);
                    break;

                case TrayCommands.TC_DISPLAY_SETTING:
                    SettingsController.ToggleDisplay(TrayCommandCallerName);
                    break;

                case TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED:
                    SettingsController.ToggleAllowDisplayOffWhileLocked(TrayCommandCallerName);
                    break;

                case TrayCommands.TC_MODE_INDEFINITE:
                    if (Manager.IsUsingPowerToysConfig)
                    {
                        SettingsController.SetIndefinite(TrayCommandCallerName);
                    }

                    break;

                case TrayCommands.TC_MODE_PASSIVE:
                    if (Manager.IsUsingPowerToysConfig)
                    {
                        SettingsController.SetPassive(TrayCommandCallerName);
                    }
                    else
                    {
                        Manager.SetPassiveKeepAwake(TrayCommandCallerName);
                    }

                    break;

                default:
                    // Custom tray time commands start at TC_TIME and increment by 1 for each entry.
                    // Check if this command falls within the custom time range.
                    if (command >= (uint)TrayCommands.TC_TIME && Manager.IsUsingPowerToysConfig)
                    {
                        SettingsController.SetTimedByIndex((int)(command - (uint)TrayCommands.TC_TIME), TrayCommandCallerName);
                    }

                    break;
            }
        }

        private static void ShowContextMenu(nint hWnd, nuint wParam, nint lParam)
        {
            if (_menuOpen)
            {
                // The shell reports a click in more than one way.
                return;
            }

            _menuOpen = true;

            try
            {
                TrackContextMenu(hWnd, GetPosition(wParam, lParam));
            }
            finally
            {
                _menuOpen = false;
            }
        }

        private static void TrackContextMenu(nint hWnd, Point position)
        {
            if (Manager.IsUsingPowerToysConfig && SettingsController.EnsureCurrent())
            {
                SetTray(SettingsController.Current!, Program.StartedFromPowerToys);
            }

            if (TrayMenu == IntPtr.Zero)
            {
                Logger.LogError("Tried to create a context menu while the TrayMenu object is a null pointer. Normal when used in standalone mode.");
                return;
            }

            Bridge.SetForegroundWindow(hWnd);

            // Set menu information
            MenuInfo menuInfo = new()
            {
                CbSize = (uint)Marshal.SizeOf<MenuInfo>(),
                FMask = Native.Constants.MIM_STYLE,
                DwStyle = Native.Constants.MNS_AUTO_DISMISS,
            };
            Bridge.SetMenuInfo(TrayMenu, ref menuInfo);

            // Display the context menu where the icon was clicked
            Bridge.TrackPopupMenuEx(
                  TrayMenu,
                  Native.Constants.TPM_LEFT_ALIGN | Native.Constants.TPM_BOTTOMALIGN | Native.Constants.TPM_LEFT_BUTTON,
                  position.X,
                  position.Y,
                  hWnd,
                  IntPtr.Zero);
        }

        // Where the click was, or where the icon is when the keyboard was used. A message in the
        // older form does not say; the pointer then stands for it.
        private static Point GetPosition(nuint wParam, nint lParam)
        {
            Point position;
            if ((((ulong)lParam >> 16) & 0xFFFF) == TrayIconId)
            {
                position.X = (short)((ulong)wParam & 0xFFFF);
                position.Y = (short)(((ulong)wParam >> 16) & 0xFFFF);
            }
            else
            {
                _ = Bridge.GetCursorPos(&position);
            }

            return position;
        }

        private static void SetTray(AwakeSettings settings, bool startedFromPowerToys)
        {
            SetTray(
                settings.Properties.KeepDisplayOn,
                settings.Properties.AllowDisplayOffWhileLocked,
                settings.Properties.Mode,
                Manager.GetTrayOptions(settings.Properties),
                startedFromPowerToys);
        }

        private static void SetTray(bool keepDisplayOn, bool allowDisplayOffWhileLocked, AwakeMode mode, Dictionary<string, uint> trayTimeShortcuts, bool startedFromPowerToys)
        {
            ClearExistingTrayMenu();
            CreateNewTrayMenu(startedFromPowerToys, keepDisplayOn, allowDisplayOffWhileLocked, mode);

            InsertAwakeModeMenuItems(mode);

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

            nint icon = GetIcon(_icon);

            NotifyIconData data = default;
            data.CbSize = (uint)sizeof(NotifyIconData);
            data.HWnd = window;
            data.UId = TrayIconId;
            data.UFlags = Native.Constants.NIF_ICON | Native.Constants.NIF_TIP | Native.Constants.NIF_MESSAGE | Native.Constants.NIF_SHOWTIP;
            data.UCallbackMessage = TrayCallbackMessage;
            data.HIcon = icon;

            string text = _text ?? Constants.FullAppName;
            SetTip(&data, text);

            if (_iconAdded && Bridge.Shell_NotifyIconW(Native.Constants.NIM_MODIFY, &data) != 0)
            {
                return;
            }

            // Not there yet, or no longer: Explorer may have started anew without Awake hearing
            // of it yet.
            //
            // The text an icon is added with is the name Windows knows the icon by from then on:
            // the taskbar settings list the icon under it, and a screen reader says it before the
            // tooltip. So the icon is added under the name of Awake and gets its tooltip, which
            // tells the mode of the moment, right after.
            bool named = text != Constants.FullAppName;
            if (named)
            {
                SetTip(&data, Constants.FullAppName);
            }

            _iconAnnounced = true;

            bool added = Bridge.Shell_NotifyIconW(Native.Constants.NIM_ADD, &data) != 0;
            int errorCode = added ? 0 : Marshal.GetLastSystemError();

            if (named)
            {
                SetTip(&data, text);
            }

            if (!added && !_iconAdded)
            {
                // An earlier attempt may have got through after all although it was reported
                // as failed. In that case the icon is there and can be changed.
                added = Bridge.Shell_NotifyIconW(Native.Constants.NIM_MODIFY, &data) != 0;
                named = false;
            }

            if (added)
            {
                // Ask for the current notification interface: where a click happened, keyboard
                // use, and word of the tooltip opening and closing.
                data.UVersion = Native.Constants.NOTIFYICON_VERSION_4;
                _ = Bridge.Shell_NotifyIconW(Native.Constants.NIM_SETVERSION, &data);

                if (named)
                {
                    data.UFlags = Native.Constants.NIF_TIP | Native.Constants.NIF_SHOWTIP;
                    _ = Bridge.Shell_NotifyIconW(Native.Constants.NIM_MODIFY, &data);
                }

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

            Logger.LogInfo("Could not set the shell icon. Action: Add, error code: " + errorCode + ", attempt: " + _addAttempts + "/" + MaximumAddAttempts + ". HIcon handle is " + icon + " and HWnd is " + window + ".");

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

        private static void SetTip(NotifyIconData* data, string text)
        {
            int length = Math.Min(text.Length, NotifyIconData.TipCapacity - 1);
            for (int i = 0; i < length; i++)
            {
                data->SzTip[i] = text[i];
            }

            data->SzTip[length] = '\0';
        }

        // Icons are loaded when they are first shown, at the size the notification area uses,
        // and kept: Awake normally shows one or two of the five.
        private static nint GetIcon(TrayIcon icon)
        {
            nint[] icons = _icons ??= new nint[(int)TrayIcon.Count];

            nint handle = icons[(int)icon];
            if (handle != 0 || (_iconsUnavailable & (1u << (int)icon)) != 0)
            {
                return handle;
            }

            if (_iconDpi == 0)
            {
                _iconDpi = GetTrayDpi();
            }

            int width = Bridge.GetSystemMetricsForDpi(Native.Constants.SM_CXSMICON, _iconDpi);
            int height = Bridge.GetSystemMetricsForDpi(Native.Constants.SM_CYSMICON, _iconDpi);

            string fileName = icon switch
            {
                TrayIcon.Disabled => "disabled.ico",
                TrayIcon.Indefinite => "indefinite.ico",
                TrayIcon.Timed => "timed.ico",
                TrayIcon.Expirable => "expirable.ico",
                _ => "awake.ico",
            };

            int error = 0;
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Awake", fileName);
            fixed (char* pathChars = path)
            {
                if (IsTrayIconPictureSize(width) && width == height)
                {
                    // The file holds a picture of this very size, which is taken as it is.
                    handle = Bridge.LoadImageW(0, pathChars, Native.Constants.IMAGE_ICON, width, height, Native.Constants.LR_LOADFROMFILE);
                    if (handle == 0)
                    {
                        error = Marshal.GetLastSystemError();
                    }
                }
                else
                {
                    // At a scaling such as 125 % there is no picture of the right size. The next
                    // larger one made smaller looks better than a smaller one made larger. Making
                    // it smaller is the business of the common controls library, which is only
                    // loaded when this is needed.
                    error = LoadScaledIcon(pathChars, width, height, &handle);
                }
            }

            if (handle == 0)
            {
                Logger.LogError("Could not load the tray icon " + path + ". Error code: " + error);

                // The icon of the application itself, which is part of the executable.
                handle = Bridge.LoadImageW(Bridge.GetModuleHandleW(null), (char*)Native.Constants.IDI_APPLICATION, Native.Constants.IMAGE_ICON, width, height, 0);

                if (handle == 0)
                {
                    // Said once. Awake looks again when the icons are needed in another size.
                    _iconsUnavailable |= 1u << (int)icon;
                }
            }

            icons[(int)icon] = handle;
            return handle;
        }

        /// <summary>
        /// Returns whether the icon files of the tray hold a picture that is this many pixels
        /// wide and high. A unit test compares this with the files.
        /// </summary>
        internal static bool IsTrayIconPictureSize(int size)
        {
            return size is 16 or 24 or 32 or 48;
        }

        private static int LoadScaledIcon(char* path, int width, int height, nint* handle)
        {
            try
            {
                int result = Bridge.LoadIconWithScaleDown(0, path, width, height, handle);
                if (result >= 0 && *handle != 0)
                {
                    return 0;
                }

                *handle = 0;
                return result;
            }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
            {
                // Not the version of the library that can do this. The picture closest in size,
                // stretched or squeezed, is better than none.
                *handle = Bridge.LoadImageW(0, path, Native.Constants.IMAGE_ICON, width, height, Native.Constants.LR_LOADFROMFILE);
                return *handle != 0 ? 0 : Marshal.GetLastSystemError();
            }
        }

        // The scaling of the display the notification area is on, in dots per inch. That is the
        // display with the taskbar; without a taskbar, the main display. The display is asked
        // and not the taskbar, which takes a moment to follow when the scaling changes.
        private static uint GetTrayDpi()
        {
            uint horizontal = 0;
            uint vertical = 0;
            nint monitor = Bridge.MonitorFromWindow(FindTaskbar(), Native.Constants.MONITOR_DEFAULTTOPRIMARY);

            return Bridge.GetDpiForMonitor(monitor, Native.Constants.MDT_EFFECTIVE_DPI, &horizontal, &vertical) >= 0 && horizontal != 0
                ? horizontal
                : Native.Constants.USER_DEFAULT_SCREEN_DPI;
        }

        // Shows the icon in its new size when the display with the notification area has changed
        // its scaling. The icon Explorer has is of the old size, and Explorer would stretch or
        // squeeze that one.
        private static void RefreshIconSize()
        {
            if (_iconDpi == 0 || GetTrayDpi() == _iconDpi)
            {
                return;
            }

            DiscardIcons();
            UpdateShellIcon();
        }

        // Forgets the icons loaded so far. They are loaded again, at the size that is right
        // by then, when they are next shown.
        private static void DiscardIcons()
        {
            _iconDpi = 0;
            _iconsUnavailable = 0;

            nint[]? icons = _icons;
            if (icons == null)
            {
                return;
            }

            for (int i = 0; i < icons.Length; i++)
            {
                if (icons[i] != 0)
                {
                    _ = Bridge.DestroyIcon(icons[i]);
                    icons[i] = 0;
                }
            }
        }

        // The taskbar that has the notification area.
        private static nint FindTaskbar()
        {
            fixed (char* className = "Shell_TrayWnd")
            {
                return Bridge.FindWindowW(className, null);
            }
        }
    }
}
