// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

using Awake.Core.Native;
using Awake.Core.Native.Powrprof;
using Microsoft.Win32;

using static Awake.Core.Native.Constants;

namespace Awake.Core;

/// <summary>
/// What Windows does when the lid of the computer is closed. Only the power plan says that, so Awake changes the plan
/// and puts back what was there.
/// </summary>
internal static unsafe class Lid
{
    private const uint DoNothing = 0;

    // The plan, and what it said for a computer that is plugged in and for one on battery power. The registry
    // keeps it, so that the next start can put it back after a crash.
    private const string OriginalActions = "AwakeLidActions";

    private static nint _planNotification;

    internal static bool IsPresent { get; } = Bridge.GetPwrCapabilities(out SystemPowerCapabilities power) && power.LidPresent;

    /// <summary>
    /// Makes closing the lid do nothing, or what it did before.
    /// </summary>
    internal static void Ignore(bool isIgnored)
    {
        using RegistryKey powerToys = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\PowerToys");
        string[]? original = (string[]?)powerToys.GetValue(OriginalActions);

        if (original == null && !isIgnored)
        {
            return;
        }

        if (isIgnored && _planNotification == 0)
        {
            // Somebody may choose another plan while Awake is on.
            _planNotification = Bridge.RegisterPowerSettingNotification(MessageLoop.Window, GUID_ACTIVE_POWERSCHEME, DEVICE_NOTIFY_WINDOW_HANDLE);
        }

        try
        {
            Guid plan = GetActivePlan();

            if (isIgnored && original?[0] == $"{plan}")
            {
                return;
            }

            if (original != null)
            {
                PutBack(new(original[0]), original[1], original[2]);
                powerToys.DeleteValue(OriginalActions);
            }

            if (isIgnored)
            {
                (uint pluggedIn, uint onBattery) = Read(plan);
                powerToys.SetValue(OriginalActions, new[] { $"{plan}", $"{pluggedIn}", $"{onBattery}" });
                Write(plan, DoNothing, DoNothing);
            }

            // Windows reads a plan only when it is chosen.
            Check(Bridge.PowerSetActiveScheme(0, plan));
        }
        catch (Win32Exception e)
        {
            Logger.LogError("Could not change what closing the lid does.", e);
        }
    }

    private static void PutBack(Guid plan, string originalPluggedIn, string originalOnBattery)
    {
        try
        {
            (uint pluggedIn, uint onBattery) = Read(plan);
            Write(plan, Choose(pluggedIn, originalPluggedIn), Choose(onBattery, originalOnBattery));
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ERROR_FILE_NOT_FOUND)
        {
            // Somebody has deleted the plan.
        }

        // Somebody may have chosen something else since.
        static uint Choose(uint current, string original) => current == DoNothing ? uint.Parse(original, CultureInfo.InvariantCulture) : current;
    }

    private static Guid GetActivePlan()
    {
        Check(Bridge.PowerGetActiveScheme(0, out nint active));
        Guid plan = *(Guid*)active;
        Marshal.FreeHGlobal(active);
        return plan;
    }

    private static (uint PluggedIn, uint OnBattery) Read(Guid plan)
    {
        Check(Bridge.PowerReadACValueIndex(0, plan, GUID_SYSTEM_BUTTON_SUBGROUP, GUID_LIDCLOSE_ACTION, out uint pluggedIn));
        Check(Bridge.PowerReadDCValueIndex(0, plan, GUID_SYSTEM_BUTTON_SUBGROUP, GUID_LIDCLOSE_ACTION, out uint onBattery));
        return (pluggedIn, onBattery);
    }

    private static void Write(Guid plan, uint pluggedIn, uint onBattery)
    {
        Check(Bridge.PowerWriteACValueIndex(0, plan, GUID_SYSTEM_BUTTON_SUBGROUP, GUID_LIDCLOSE_ACTION, pluggedIn));
        Check(Bridge.PowerWriteDCValueIndex(0, plan, GUID_SYSTEM_BUTTON_SUBGROUP, GUID_LIDCLOSE_ACTION, onBattery));
    }

    private static void Check(uint error)
    {
        if (error != 0)
        {
            throw new Win32Exception((int)error);
        }
    }
}
