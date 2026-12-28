// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using AwakeConstants = Awake.Core.Constants;
using SharedConstants = PowerToys.Interop.Constants;

namespace Awake.UnitTests;

/// <summary>
/// Awake keeps its own copy of a few values that the rest of PowerToys gets from shared
/// libraries. These tests fail when a copy and its original drift apart.
/// </summary>
[TestClass]
public class ConstantsTests
{
    [TestMethod]
    public void AppDataDirectory_IsThePowerToysDataFolder()
    {
        Assert.AreEqual(SharedConstants.AppDataPath(), AwakeConstants.GetAppDataDirectory());
    }

    [TestMethod]
    public void SettingsFile_IsTheOneTheSettingsLibraryReadsAndWrites()
    {
        string expected = SettingsUtils.Default.GetSettingsFilePath(AwakeSettings.ModuleName);
        string actual = Path.Combine(AwakeConstants.GetAppDataDirectory(), AwakeConstants.AppName, AwakeConstants.SettingsFileName);

        Assert.AreEqual(expected, actual);
    }
}
