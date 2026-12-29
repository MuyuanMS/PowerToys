// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;

using Awake.Core.Models;
using Awake.Core.Native.User32;
using Awake.Properties;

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
    /// The height of a toggle without the text below.
    /// </summary>
    internal const int ToggleButtonHeight = 48;

    private const int ToggleHeight = ToggleButtonHeight + 44;
    private const int RowHeight = 44;
    private const int Edge = 16;
    private const int Gap = 8;
    private const int InnerWidth = Width - (2 * Edge);

    /// <summary>
    /// Gets the height of the first page, which the others share. Its footer comes after the toggles.
    /// </summary>
    internal static int GetHeight() => GetMainPage().Last(item => item.Look == FlyoutLook.Toggle).Area.Bottom + Gap + FooterHeight;

    internal static IEnumerable<FlyoutItem> GetMainPage()
    {
        Choice[][] groups = Manager.Choices;
        Choice timed = groups[0][0], indefinite = groups[0][2];
        (FlyoutItem status, FlyoutItem sign) = GetState();

        yield return status;
        yield return sign;
        yield return Manager.IsOn
            ? new(FlyoutLook.Sun, Place(154, 108, 52, 52), Resources.AWAKE_FLYOUT_STOP, (uint)TrayCommands.TC_MODE_PASSIVE, Name: $"{Resources.AWAKE_FLYOUT_STOP}: {status.FullName}")
            : new(FlyoutLook.Sun, Place(154, 108, 52, 52), Resources.AWAKE_FLYOUT_START, (uint)TrayCommands.TC_MODE_INDEFINITE, '\uF5B0', Name: $"{Resources.AWAKE_FLYOUT_START}: {status.FullName}");

        int y = HeaderHeight + Edge;

        Choice[] tiles = [.. timed.Choices, indefinite with { Text = Resources.AWAKE_TRAY_TEXT_INDEFINITE }];

        foreach ((int index, Choice choice) in tiles.Index())
        {
            yield return new(FlyoutLook.Tile, PlaceInGrid(index, 4, y, 60), choice.Text, (uint)choice.Command, IsChecked: choice.IsChecked, Name: choice.IsChecked == true ? $"{choice.Text}: {status.FullName}" : null);
        }

        y = PlaceInGrid(tiles.Length - 1, 4, y, 60).Bottom + Gap;

        foreach (Choice choice in groups[1].Where(choice => !choice.IsSwitch))
        {
            string current = choice.Choices.FirstOrDefault(further => further.IsChecked == true).Text;
            yield return new(FlyoutLook.Link, Place(Edge, y, InnerWidth, RowHeight), choice.Text, (uint)choice.Command, Style.GetIcon(choice.Command), Detail: current, Hint: Resources.AWAKE_FLYOUT_WHEN_DONE_HINT);
            y += RowHeight + Gap;
        }

        y += Gap;
        Choice[] toggles = [.. groups[1].Where(choice => choice.IsSwitch)];

        foreach ((int index, Choice choice) in toggles.Index())
        {
            // There is less room than in the menu.
            (string text, string? hint) = choice.Command switch
            {
                TrayCommands.TC_ALLOW_DISPLAY_OFF_LOCKED => (Resources.AWAKE_FLYOUT_LOCKED, choice.Text),
                TrayCommands.TC_ALLOW_SLEEP_ON_BATTERY => (Resources.AWAKE_FLYOUT_BATTERY, Resources.AWAKE_FLYOUT_BATTERY_HINT),
                TrayCommands.TC_OFF_AT_RESTART => (Resources.AWAKE_FLYOUT_RESTART, Resources.AWAKE_FLYOUT_RESTART_HINT),
                _ => (choice.Text, null),
            };

            yield return new(FlyoutLook.Toggle, PlaceInGrid(index, toggles.Length, y, ToggleHeight), text, (uint)choice.Command, Style.GetIcon(choice.Command), choice.IsChecked, choice.IsEnabled, Name: choice.Text, Hint: hint);
        }

        y += ToggleHeight + Gap;

        foreach (Choice choice in groups[2])
        {
            yield return choice.Command == TrayCommands.TC_EXIT
                ? new(FlyoutLook.Button, Place(Edge, y + 8, 96, 32), choice.Text, (uint)choice.Command)
                : new(FlyoutLook.Icon, Place(Width - Gap - 40, y + 4, 40, 40), choice.Text, (uint)choice.Command, Style.GetIcon(choice.Command));
        }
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
    /// Says in a few words what happens at a time. The day is only there when it is not today.
    /// </summary>
    internal static string DescribeEnd(DateTimeOffset end)
    {
        DateTime time = end.LocalDateTime;
        int days = (time.Date - DateTime.Today).Days;
        string day = days == 0 ? string.Empty : days < 7 ? $"{time:ddd} " : $"{time:M}, ";
        return $"{GetEndAction().Text ?? Resources.AWAKE_TRAY_UNTIL} {day}{time:t}";
    }

    // Empty if Awake only lets the computer sleep again.
    private static Choice GetEndAction() => Manager.Choices[1][0].Choices.Skip(1).FirstOrDefault(action => action.IsChecked == true);

    // The state with what ends it, and the large sign below.
    private static (FlyoutItem Status, FlyoutItem Sign) GetState()
    {
        FlyoutItem status = new(FlyoutLook.Status, Place(Edge, 12, InnerWidth, 20), Resources.AWAKE_FLYOUT_ON);
        FlyoutItem sign = new(FlyoutLook.Sign, Place(Edge, 48, InnerWidth, 44), string.Empty, Icon: '\u221E');

        if (!Manager.IsOn)
        {
            return (status with { Text = Resources.AWAKE_SCREEN_OFF }, sign with { Icon = '\uE708' });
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
            string end = DescribeEnd(DateTimeOffset.Now + remaining.Value);
            return (status with { Detail = end, Icon = Style.GetIcon(GetEndAction().Command) }, sign);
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
