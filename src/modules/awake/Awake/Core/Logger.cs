// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Awake.Core;

/// <summary>
/// Writes the log where ManagedCommon.Logger does and in the same format. That class loads the
/// PowerToys interop library, which takes a tenth of the time Awake needs to start.
/// </summary>
internal static class Logger
{
    private static readonly DirectoryInfo Folder = Directory.CreateDirectory(Path.Combine(Constants.DataFolder, "Logs", Constants.Version));

    internal static void LogInfo(string message, [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Log("Info", message, member, file, line);

    internal static void LogError(string message, [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Log("Error", message, member, file, line);

    internal static void LogError(string message, Exception exception, [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Log("Error", $"{message}{Environment.NewLine}{exception}", member, file, line);

    /// <summary>
    /// Deletes the logs of older versions, three at a time as ManagedCommon.Logger does.
    /// </summary>
    internal static void DeleteOldLogs()
    {
        var oldFolders = Folder.Parent!.GetDirectories()
            .Where(folder => folder.Name != Folder.Name)
            .OrderBy(folder => folder.CreationTimeUtc)
            .Take(3);

        foreach (DirectoryInfo folder in oldFolders)
        {
            try
            {
                folder.Delete(recursive: true);
                LogInfo($"Deleted old log directory: {folder.FullName}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogError($"Failed to delete old log directory: {folder.FullName}", e);
            }
        }
    }

    private static void Log(string level, string message, string member, string file, int line)
    {
        DateTime now = DateTime.Now;

        try
        {
            File.AppendAllText(
                Path.Combine(Folder.FullName, string.Create(CultureInfo.InvariantCulture, $"Log_{now:yyyy-MM-dd}.log")),
                $"[{now.TimeOfDay}] [{level}] {Path.GetFileName(file)}::{member}::{line}{Environment.NewLine}    {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Awake works without a log as well.
        }
    }
}
