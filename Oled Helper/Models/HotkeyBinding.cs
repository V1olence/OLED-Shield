using System.Text;

namespace OledShield.Models;

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0x0000,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

/// <summary>
/// Serializable global hotkey chord using Win32 virtual key codes and modifier flags.
/// </summary>
public sealed record HotkeyBinding(
    HotkeyModifiers Modifiers,
    uint VirtualKey,
    string KeyDisplayName)
{
    /// <summary>
    /// Default global toggle hotkey: Ctrl + Alt + D (VK_D = 0x44).
    /// </summary>
    public static HotkeyBinding DefaultToggle { get; } =
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x44, "D");

    public static HotkeyBinding Empty { get; } =
        new(HotkeyModifiers.None, 0, string.Empty);

    public bool IsEmpty => VirtualKey == 0;

    public string ToDisplayString()
    {
        if (IsEmpty)
        {
            return "None";
        }

        var sb = new StringBuilder();
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) sb.Append("Ctrl + ");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) sb.Append("Alt + ");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) sb.Append("Shift + ");
        if (Modifiers.HasFlag(HotkeyModifiers.Win)) sb.Append("Win + ");
        sb.Append(string.IsNullOrWhiteSpace(KeyDisplayName) ? $"0x{VirtualKey:X2}" : KeyDisplayName);
        return sb.ToString();
    }
}
