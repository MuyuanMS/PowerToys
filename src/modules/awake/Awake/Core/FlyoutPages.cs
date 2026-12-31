// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;

using Awake.Core.Models;
using Awake.Core.Native.User32;
using Awake.Properties;
using Microsoft.PowerToys.Settings.UI.Library;

using static Awake.Core.Native.Constants;

namespace Awake.Core;

/// <summary>
/// Says what is on the pages of the flyout, and where.
/// </summary>
internal static class FlyoutPages
{
    internal const int Width = 360;
    internal const int HeaderHeight = 160;
    internal const int FooterHeight = 48;

    /// <summary>
    /// The command that starts with the time on the wheels.
    /// </summary>
    internal const uint Start = 0x2000;

    /// <summary>
    /// The command that shows the running apps.
    /// </summary>
    internal const uint ShowApps = 0x2001;

    /// <summary>
    /// The command that shows more of the running apps.
    /// </summary>
    internal const uint ShowMoreApps = 0x2002;

    /// <summary>
    /// The command for the first of the running apps. The others follow.
    /// </summary>
    internal const uint FirstApp = 0x4000;

    /// <summary>
    /// The height of a toggle without the text below.
    /// </summary>
    internal const int ToggleButtonHeight = 48;

    internal const int WheelRowHeight = 40;

    private const int ToggleHeight = ToggleButtonHeight + 44;
    private const int RowHeight = 44;
    private const int Edge = 16;
    private const int Gap = 8;
    private const int InnerWidth = Width - (2 * Edge);

    /// <summary>
    /// Gets a value indicating whether the footer has a warning about the lid. Without PowerToys, "Exit" is in its place.
    /// </summary>
    internal static bool HasWarning => Manager.IsOwnedByPowerToys && Manager.CanOverheat;

    /// <summary>
    /// Gets the height of the first page, which the others share. Its footer comes after the toggles.
    /// </summary>
    internal static int GetHeight() => GetMainPage().Last(item => item.Look == FlyoutLook.Toggle).Area.Bottom + Gap + FooterHeight;

    internal static IEnumerable<FlyoutItem> GetMainPage()
    {
        Choice[][] groups = Manager.Choices;
        Choice timed = groups[0][0], expirable = groups[0][1], indefinite = groups[0][2];
        (FlyoutItem status, FlyoutItem sign) = GetState();

        yield return status;
        yield return sign;
        yield return Manager.IsOn
            ? new(FlyoutLook.Sun, Place(154, 108, 52, 52), Resources.AWAKE_FLYOUT_STOP, (uint)TrayCommands.TC_MODE_PASSIVE, Name: $"{Resources.AWAKE_FLYOUT_STOP}: {status.FullName}")
            : new(FlyoutLook.Sun, Place(154, 108, 52, 52), Resources.AWAKE_FLYOUT_START, (uint)Manager.StartCommand, '\uF5B0', Name: $"{Resources.AWAKE_FLYOUT_START}: {status.FullName}");

        int y = HeaderHeight + Edge;

        Choice[] tiles = [.. timed.Choices, indefinite with { Text = Resources.AWAKE_TRAY_TEXT_INDEFINITE }];

        foreach ((int index, Choice choice) in tiles.Index())
        {
            yield return new(FlyoutLook.Tile, PlaceInGrid(index, 4, y, 60), choice.Text, (uint)choice.Command, IsChecked: choice.IsChecked, IsEnabled: choice.IsEnabled, Name: choice.IsChecked == true ? $"{choice.Text}: {status.FullName}" : null);
        }

        y = PlaceInGrid(tiles.Length - 1, 4, y, 60).Bottom + Gap;

        bool isCustom = timed.IsChecked == true && timed.Choices.All(choice => choice.IsChecked != true);
        yield return new(FlyoutLook.Link, Place(Edge, y, InnerWidth, RowHeight), Resources.AWAKE_FLYOUT_DURATION, (uint)timed.Command, Style.GetIcon(timed.Command), isCustom);
        y += RowHeight + Gap;
        yield return new(FlyoutLook.Link, Place(Edge, y, InnerWidth, RowHeight), Resources.AWAKE_FLYOUT_TIME_OF_DAY, (uint)expirable.Command, Style.GetIcon(expirable.Command), expirable.IsChecked == true);
        y += RowHeight + Gap;
        yield return new(FlyoutLook.Link, Place(Edge, y, InnerWidth, RowHeight), Manager.App?.Name ?? Resources.AWAKE_FLYOUT_APPS, ShowApps, '\uE71D', Manager.App != null, GroupPolicy.IsIndefiniteModeAllowed, Image: Manager.App?.Icon ?? 0);
        y += RowHeight + Gap;

        foreach (Choice choice in groups[1].Where(choice => !choice.IsSwitch))
        {
            string current = choice.Choices.FirstOrDefault(further => further.IsChecked == true).Text;
            yield return new(FlyoutLook.Link, Place(Edge, y, InnerWidth, RowHeight), choice.Text, (uint)choice.Command, Style.GetIcon(choice.Command), Detail: current, Hint: Resources.AWAKE_FLYOUT_WHEN_DONE_HINT);
            y += RowHeight + Gap;
        }

        y += Gap;

        // There is room for four. With a fifth, the one that is changed least is only in the menu.
        Choice[] switches = [.. groups[1].Where(choice => choice.IsSwitch)];
        Choice[] toggles = [.. switches.Where(choice => switches.Length < 5 || choice.Command != TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED)];

        foreach ((int index, Choice choice) in toggles.Index())
        {
            // There is less room than in the menu.
            (string text, string? hint) = choice.Command switch
            {
                TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED => (Resources.AWAKE_FLYOUT_LOCKED, choice.Text),
                TrayCommands.TC_ALLOW_SLEEP_ON_BATTERY => (Resources.AWAKE_FLYOUT_BATTERY, Resources.AWAKE_FLYOUT_BATTERY_HINT),
                TrayCommands.TC_KEEP_AWAKE_LID_CLOSED => (Resources.AWAKE_FLYOUT_LID, Resources.AWAKE_FLYOUT_LID_HINT),
                TrayCommands.TC_OFF_AT_RESTART => (Resources.AWAKE_FLYOUT_RESTART, Resources.AWAKE_FLYOUT_RESTART_HINT),
                _ => (choice.Text, null),
            };

            // Screen readers say what can happen before somebody turns it on.
            string name = choice.Command == TrayCommands.TC_KEEP_AWAKE_LID_CLOSED && !Manager.Settings.AllowSleepOnBattery ? $"{choice.Text}: {Resources.AWAKE_LID_RISK}" : choice.Text;
            yield return new(FlyoutLook.Toggle, PlaceInGrid(index, toggles.Length, y, ToggleHeight), text, (uint)choice.Command, Style.GetIcon(choice.Command), choice.IsChecked, choice.IsEnabled, Name: name, Hint: hint);
        }

        y += ToggleHeight + Gap;

        Choice[] icons = [.. groups[2].Where(choice => choice.Command != TrayCommands.TC_EXIT)];
        int left = Width - Gap - (40 * icons.Length);

        foreach ((int index, Choice choice) in icons.Index())
        {
            yield return new(FlyoutLook.Icon, Place(left + (40 * index), y + 4, 40, 40), choice.Text, (uint)choice.Command, Style.GetIcon(choice.Command), IsEnabled: choice.IsEnabled);
        }

        foreach (Choice exit in groups[2].Except(icons))
        {
            yield return new(FlyoutLook.Button, Place(Edge, y + 8, 96, 32), exit.Text, (uint)exit.Command);
        }

        if (Lid.CanIgnore && Manager.IsOwnedByPowerToys)
        {
            // It is there all the time, because anything new on the page would take the focus from what was just pressed.
            // The arrow keys stop at a text, so it comes after the buttons.
            string warning = HasWarning ? $"{Resources.AWAKE_LID_RISK}\n{Resources.AWAKE_LID_ADVICE}" : string.Empty;
            yield return new(FlyoutLook.Warning, Place(Edge, y, left - Edge, FooterHeight), warning, Icon: Manager.IsOn ? '\uE814' : '\uE7BA');
        }
    }

    internal static IEnumerable<FlyoutItem> GetDurationPage(TimeWheel[] wheels, TimeSpan duration) =>
        GetTimePage(Resources.AWAKE_FLYOUT_DURATION, wheels, duration, DateTimeOffset.Now + duration);

    internal static IEnumerable<FlyoutItem> GetTimeOfDayPage(TimeWheel[] wheels, TimeSpan time) =>
        GetTimePage(Resources.AWAKE_FLYOUT_TIME_OF_DAY, wheels, time, Manager.GetNext(time, DateTimeOffset.Now));

    private static IEnumerable<FlyoutItem> GetTimePage(string title, TimeWheel[] wheels, TimeSpan time, DateTimeOffset end)
    {
        string text = DescribeEnd(end, Manager.GetEndAction(end, skipped: Schedule.GetEnd(Manager.Settings, DateTimeOffset.Now)));
        int bottom = GetHeight() - Edge;

        // There is one row in the middle, so their number is odd.
        int rows = (((bottom - 88 - 64) / WheelRowHeight) - 1) | 1;

        return
        [
            .. GetTop(title),
            .. wheels.Select((wheel, index) => new FlyoutItem(FlyoutLook.Wheel, PlaceInGrid(index, wheels.Length, 64, rows * WheelRowHeight), wheel.GetRows(time, rows), Start, Name: $"{wheel.Write(time)}, {text}", Wheel: wheel)),
            new(FlyoutLook.AccentButton, Place(Edge, bottom - 36, InnerWidth, 36), Resources.AWAKE_FLYOUT_START, Start, IsEnabled: end > DateTimeOffset.Now),
            new(FlyoutLook.Text, Place(Edge, bottom - 80, InnerWidth, 36), text),
        ];
    }

    internal static IEnumerable<FlyoutItem> GetEndActionPage()
    {
        Choice choice = Manager.Choices[1][0];

        return
        [
            .. GetTop(choice.Text),
            .. choice.Choices.Select((action, index) => new FlyoutItem(FlyoutLook.Row, Place(Edge, 64 + (index * (RowHeight + Gap)), InnerWidth, RowHeight), action.Text, (uint)action.Command, Style.GetIcon(action.Command), action.IsChecked)),
        ];
    }

    /// <summary>
    /// Gets how many apps there is room for, besides the row that leads to more.
    /// </summary>
    internal static int GetAppsPerPage() => ((GetHeight() - 64 - Gap) / (RowHeight + Gap)) - 1;

    internal static IEnumerable<FlyoutItem> GetAppsPage(IReadOnlyCollection<RunningApp> apps, int first)
    {
        foreach (FlyoutItem item in GetTop(Resources.AWAKE_FLYOUT_APPS))
        {
            yield return item;
        }

        if (apps.Count == 0)
        {
            yield return new(FlyoutLook.Text, Place(Edge, 64, InnerWidth, 36), Resources.AWAKE_FLYOUT_NO_APPS);
        }

        int y = 64, count = GetAppsPerPage();

        foreach ((int index, RunningApp app) in apps.Index().Skip(first).Take(count))
        {
            yield return new(FlyoutLook.Row, Place(Edge, y, InnerWidth, RowHeight), app.Name, FirstApp + (uint)index, '\uECAA', Image: app.Icon);
            y += RowHeight + Gap;
        }

        if (apps.Count > count)
        {
            yield return new(FlyoutLook.Link, Place(Edge, 64 + (count * (RowHeight + Gap)), InnerWidth, RowHeight), Resources.AWAKE_FLYOUT_MORE, ShowMoreApps, '\uE712');
        }
    }

    /// <summary>
    /// Takes a number and its unit apart. Not every language has a space between them. Any other text is a unit without a number.
    /// </summary>
    internal static (string Number, string Unit) SplitNumber(string text)
    {
        string number = string.Concat(text.TakeWhile(c => !char.IsLetter(c) && !char.IsWhiteSpace(c)));
        string unit = text[number.Length..].Trim();
        return unit.Any(c => char.IsDigit(c) || char.IsWhiteSpace(c)) ? (string.Empty, text) : (number, unit);
    }

    /// <summary>
    /// Gets how far the light in the header goes to both sides, for the share of the time that is left. Like at
    /// sunset, it stays large for long and then goes fast.
    /// </summary>
    internal static float GetLight(double share) => 2 * (float)Math.Round(200 * Math.Sqrt(0.03 + (0.97 * Math.Clamp(share, 0, 1))));

    /// <summary>
    /// Says in a few words what happens at a time.
    /// </summary>
    internal static string DescribeEnd(DateTimeOffset end, AwakeEndAction action) => $"{GetChoice(action).Text ?? Resources.AWAKE_TRAY_UNTIL} {DescribeTime(end)}";

    // The day is only there when it is not today.
    private static string DescribeTime(DateTimeOffset moment)
    {
        DateTime time = moment.LocalDateTime;
        int days = (time.Date - DateTime.Today).Days;
        string day = days == 0 ? string.Empty : days < 7 ? $"{time:ddd} " : $"{time:M}, ";
        return $"{day}{time:t}";
    }

    // Empty if Awake only lets the computer sleep again.
    private static Choice GetChoice(AwakeEndAction action) => action == AwakeEndAction.NONE ? default : Manager.Choices[1][0].Choices[(int)action];

    // The state with what ends it, and the large sign below.
    private static (FlyoutItem Status, FlyoutItem Sign) GetState()
    {
        FlyoutItem status = new(FlyoutLook.Status, Place(Edge, 12, InnerWidth, 20), Resources.AWAKE_FLYOUT_ON);
        FlyoutItem sign = new(FlyoutLook.Sign, Place(Edge, 48, InnerWidth, 44), string.Empty, Icon: '\u221E');

        if (!Manager.IsOn)
        {
            string? next = Manager.NextStart is DateTimeOffset start ? $"{Resources.AWAKE_TRAY_UNTIL} {DescribeTime(start)}" : null;
            return (status with { Text = Resources.AWAKE_SCREEN_OFF, Detail = next }, sign with { Icon = '\uE708' });
        }

        TimeSpan? remaining = Manager.Remaining;

        // It goes on while Awake is paused.
        if (remaining != null)
        {
            sign = sign with { Look = FlyoutLook.Time, Text = Manager.FormatTime(remaining.Value) };
        }

        if (Manager.IsPaused)
        {
            return (status with { Text = Resources.AWAKE_FLYOUT_SLEEP_ALLOWED, Detail = Resources.AWAKE_FLYOUT_PLUGGED_IN }, sign with { Icon = Style.GetIcon(TrayCommands.TC_ALLOW_SLEEP_ON_BATTERY) });
        }

        if (remaining != null)
        {
            string end = DescribeEnd(DateTimeOffset.Now + remaining.Value, Manager.EndAction);
            return (status with { Detail = end, Icon = Style.GetIcon(GetChoice(Manager.EndAction).Command) }, sign);
        }

        if (Manager.App is RunningApp app)
        {
            status = status with { Detail = Manager.AddEndAction(Resources.AWAKE_FLYOUT_APP_CLOSED), Icon = Style.GetIcon(GetChoice(Manager.EndAction).Command), Name = Manager.State };
            sign = sign with { Look = FlyoutLook.App, Text = app.Name, Icon = '\uECAA', Image = app.LargeIcon };
        }
        else if (Manager.IsBoundByUser)
        {
            // Awake exits with that process, so nothing else happens then.
            string process = $"PID {Manager.BoundProcessId}";
            status = status with { Detail = Resources.AWAKE_FLYOUT_APP_CLOSED, Name = Manager.Format(Resources.AWAKE_WHILE_APP_RUNS, process) };
            sign = sign with { Look = FlyoutLook.App, Text = process, Icon = '\uECAA' };
        }

        return (status, sign);
    }

    // What the page is for, and the way back. The arrow keys stop at a text, so it comes before the buttons.
    private static IEnumerable<FlyoutItem> GetTop(string title) =>
    [
        new(FlyoutLook.Heading, Place(56, Gap, Width - 56 - Edge, 40), title),
        new(FlyoutLook.Icon, Place(Gap, Gap, 40, 40), Resources.AWAKE_FLYOUT_BACK, IDCANCEL, '\uE72B'),
    ];

    private static Rect PlaceInGrid(int index, int columns, int y, int height)
    {
        int width = (InnerWidth - ((columns - 1) * Gap)) / columns;
        (int row, int column) = Math.DivRem(index, columns);
        return Place(Edge + (column * (width + Gap)), y + (row * (height + Gap)), width, height);
    }

    private static Rect Place(int x, int y, int width, int height) => new(x, y, x + width, y + height);
}
