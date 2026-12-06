using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeckAgent.Core.Actions;

public readonly record struct Key(ushort Vk, bool Extended = false);

public static class HotkeyParser
{
    private static readonly Dictionary<string, Key> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = new(0x11), ["strg"] = new(0x11), ["shift"] = new(0x10), ["alt"] = new(0x12),
        ["altgr"] = new(0xA5, true), ["win"] = new(0x5B, true),
        ["enter"] = new(0x0D), ["esc"] = new(0x1B), ["tab"] = new(0x09), ["space"] = new(0x20),
        ["backspace"] = new(0x08), ["capslock"] = new(0x14), ["pause"] = new(0x13),
        ["printscreen"] = new(0x2C, true), ["apps"] = new(0x5D, true),
        ["insert"] = new(0x2D, true), ["delete"] = new(0x2E, true), ["home"] = new(0x24, true),
        ["end"] = new(0x23, true), ["pageup"] = new(0x21, true), ["pagedown"] = new(0x22, true),
        ["left"] = new(0x25, true), ["up"] = new(0x26, true), ["right"] = new(0x27, true), ["down"] = new(0x28, true),
        ["plus"] = new(0xBB), ["comma"] = new(0xBC), ["minus"] = new(0xBD), ["period"] = new(0xBE),
    };

    public static IReadOnlyList<Key> Parse(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) throw new FormatException("empty key combination");
        return combo.Split('+', StringSplitOptions.TrimEntries).Select(ParseOne).ToList();
    }

    private static Key ParseOne(string name)
    {
        if (Named.TryGetValue(name, out var key)) return key;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return new((ushort)char.ToUpperInvariant(name[0]));
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name[1..], out var n) && n is >= 1 and <= 24)
            return new((ushort)(0x70 + n - 1));
        throw new FormatException($"unknown key '{name}'");
    }
}

public static class InputSender
{
    public static readonly Key MediaNext = new(0xB0, true), MediaPrev = new(0xB1, true), MediaPlayPause = new(0xB3, true),
        VolumeMute = new(0xAD, true), VolumeDown = new(0xAE, true), VolumeUp = new(0xAF, true);

#if WINDOWS
    private const uint KeyboardInput = 1, ExtendedKey = 0x1, KeyUp = 0x2, Unicode = 0x4;

    // One SendInput sequence at a time, so two buttons cannot interleave their keys.
    private static readonly Lock Gate = new();

    public static void Chord(IReadOnlyList<Key> keys)
    {
        var inputs = new List<Input>(keys.Count * 2);
        inputs.AddRange(keys.Select(k => Virtual(k, up: false)));
        inputs.AddRange(keys.Reverse().Select(k => Virtual(k, up: true)));
        Send(inputs);
    }

    public static void Tap(Key key) => Chord([key]);

    public static void Type(string text)
    {
        // One character at a time: the Windows 11 editor (and other modern apps) turns a long burst of
        // Unicode events into repeats of one character.
        lock (Gate)
        {
            foreach (var c in text.ReplaceLineEndings("\n"))
            {
                if (c == '\n') Send([Virtual(new Key(0x0D), false), Virtual(new Key(0x0D), true)]);
                else Send([Make(0, c, Unicode), Make(0, c, Unicode | KeyUp)]);
                Thread.Sleep(8);
            }
        }
    }

    private static Input Virtual(Key k, bool up) =>
        Make(k.Vk, (ushort)MapVirtualKeyW(k.Vk, 0), (k.Extended ? ExtendedKey : 0) | (up ? KeyUp : 0));

    private static Input Make(ushort vk, ushort scan, uint flags) =>
        new() { Type = KeyboardInput, Data = new InputUnion { Keyboard = new KeyboardData { Vk = vk, Scan = scan, Flags = flags } } };

    private static void Send(List<Input> inputs)
    {
        if (inputs.Count == 0) return;
        lock (Gate)
        {
            var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
            if (sent != inputs.Count)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"SendInput sent {sent} of {inputs.Count} events");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputUnion Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardData Keyboard;
        [FieldOffset(0)] public MouseData Mouse; // largest member, gives INPUT its native size
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);
#endif
}
