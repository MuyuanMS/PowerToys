// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Awake.Core.Models
{
    /// <summary>
    /// The timers of the message window.
    /// </summary>
    internal enum TimerId : uint
    {
        /// <summary>The end of a timed or expirable keep-awake.</summary>
        Expiry = 1,

        /// <summary>The next update of the remaining time in the tray tooltip.</summary>
        Tooltip = 2,

        /// <summary>The settings file has changed and is about to be read.</summary>
        SettingsChange = 3,

        /// <summary>Another attempt to show the tray icon.</summary>
        TrayIcon = 4,
    }
}
