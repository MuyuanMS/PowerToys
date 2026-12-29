// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

namespace Awake.Core
{
    internal static class Constants
    {
        internal const string AppName = "Awake";
        internal const string FullAppName = "PowerToys " + AppName;
        internal const string TrayWindowId = "Awake.MessageWindow";
        internal const string BuildRegistryLocation = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

        // PowerToys Awake build code name. Used for exact logging
        // that does not map to PowerToys broad version schema to pinpoint
        // internal issues easier.
        // Format of the build ID is: CODENAME_MMDDYYYY, where MMDDYYYY
        // is representative of the date when the last change was made before
        // the pull request is issued.
        internal const string BuildId = "LIBRARIAN_12262026";

        // The folder PowerToys keeps its data in, below the user's local application data folder.
        // This is the value of CommonSharedConstants::APPDATA_PATH.
        internal const string AppDataFolder = @"Microsoft\PowerToys";

        internal const string SettingsFileName = "settings.json";

        private static string? _appDataDirectory;

        /// <summary>
        /// Returns the PowerToys data folder of the current user.
        /// </summary>
        internal static string GetAppDataDirectory()
        {
            return _appDataDirectory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDataFolder);
        }
    }
}
