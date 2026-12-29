// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Awake.Core.Models;
using Awake.Core.Native;
using Awake.Properties;

using static Awake.Core.Native.Constants;

namespace Awake.Core;

/// <summary>
/// The Awake that is already running. A later one makes it do what the arguments say, and exits.
/// </summary>
internal static unsafe class RunningAwake
{
    private const int MaximumTextLength = 256;
    private const uint TimeoutMilliseconds = 5000;

    internal static bool Exists => Window != 0;

    internal static bool IsKeepingComputerAwake => Send(WM_COMMAND, (nuint)TrayCommands.TC_STATUS, 0, out nint isAwake) && isAwake != 0;

    private static nint Window => Bridge.FindWindowW(Constants.TrayWindowId, null);

    /// <summary>
    /// Changes the mode as the tray menu would.
    /// </summary>
    internal static void Change(TrayCommands mode, long value, bool? keepDisplayOn)
    {
        if (keepDisplayOn is bool isOn)
        {
            Send(WM_COMMAND, (nuint)(isOn ? TrayCommands.TC_DISPLAY_ON : TrayCommands.TC_DISPLAY_OFF), 0, out _);
        }

        Send(WM_COMMAND, (nuint)mode, (nint)value, out _);
    }

    /// <summary>
    /// Gets how things stand, as in the tooltip of the tray icon, or null when there is no answer.
    /// </summary>
    internal static string? GetState()
    {
        if (!Exists)
        {
            return $"{Constants.FullAppName}\n{Resources.AWAKE_SCREEN_OFF}";
        }

        char* text = stackalloc char[MaximumTextLength];
        return Send(WM_GETTEXT, MaximumTextLength, (nint)text, out _) ? new string(text) : null;
    }

    private static bool Send(uint message, nuint wParam, nint lParam, out nint result) =>
        Bridge.SendMessageTimeoutW(Window, message, wParam, lParam, SMTO_ABORTIFHUNG, TimeoutMilliseconds, out result) != 0;
}
