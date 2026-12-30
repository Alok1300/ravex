using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CleanEvadus;

internal static class AutoTyper
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_TAB = 0x09;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    private static int _isTyping;

    public static void TypeTextAsync(string text, int initialDelayMs = 180, int perCharDelayMs = 10)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (Interlocked.CompareExchange(ref _isTyping, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                // Give user's hotkey modifiers a moment to release
                await Task.Delay(initialDelayMs);

                int size = Marshal.SizeOf<INPUT>();
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '\r')
                    {
                        continue; // Skip CR; LF emits Enter
                    }
                    if (c == '\n')
                    {
                        SendVirtualKey(VK_RETURN, size);
                    }
                    else if (c == '\t')
                    {
                        SendVirtualKey(VK_TAB, size);
                    }
                    else
                    {
                        SendUnicodeChar(c, size);
                    }

                    if (perCharDelayMs > 0)
                    {
                        await Task.Delay(perCharDelayMs);
                    }
                }
            }
            catch
            {
                // Non-fatal
            }
            finally
            {
                Interlocked.Exchange(ref _isTyping, 0);
            }
        });
    }

    private static void SendVirtualKey(ushort vk, int inputSize)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk } } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } } };
        SendInput(2, inputs, inputSize);
    }

    private static void SendUnicodeChar(char ch, int inputSize)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } };
        SendInput(2, inputs, inputSize);
    }
}
