#include <string>

namespace AwakeConstants
{
    // Name of the powertoy module.
    inline const std::wstring ModuleKey = L"Awake";

    // The hidden window of Awake, and the command that it gets there: TrayCommands.TC_SHORTCUT.
    inline constexpr wchar_t WindowClass[] = L"Awake.MessageWindow";
    inline constexpr WPARAM ShortcutCommand = WM_USER + 0xE;
}