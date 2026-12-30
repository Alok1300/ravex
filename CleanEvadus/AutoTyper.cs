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
    private static CancellationTokenSource? _cts;

    public static bool IsTyping => Volatile.Read(ref _isTyping) == 1;

    public static void Abort()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public static void TypeTextAsync(string text, string speedMode = "Normal", Action<bool>? onStatus = null, Action<int>? onProgress = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (Interlocked.CompareExchange(ref _isTyping, 1, 0) != 0) return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        onStatus?.Invoke(true);

        _ = Task.Run(async () =>
        {
            var rng = new Random();
            try
            {
                await Task.Delay(180, token);
                int size = Marshal.SizeOf<INPUT>();
                int lastPct = -1;

                for (int i = 0; i < text.Length; i++)
                {
                    if (token.IsCancellationRequested) break;

                    char c = text[i];
                    if (c == '\r') continue;
                    if (c == '\n') SendVirtualKey(VK_RETURN, size);
                    else if (c == '\t') SendVirtualKey(VK_TAB, size);
                    else SendUnicodeChar(c, size);

                    int pct = (int)Math.Round(((i + 1) * 100.0) / text.Length);
                    if (pct != lastPct && (pct % 5 == 0 || pct == 100))
                    {
                        lastPct = pct;
                        onProgress?.Invoke(pct);
                    }

                    int delay = speedMode switch
                    {
                        "Fast" => 3,
                        "Human" => c is ' ' or '.' or ',' or '\n' ? rng.Next(45, 95) : rng.Next(18, 48),
                        _ => 12 // Normal
                    };

                    if (delay > 0) await Task.Delay(delay, token);
                }
            }
            catch (OperationCanceledException)
            {
                // Aborted cleanly via Esc
            }
            catch
            {
                // Non-fatal
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                Interlocked.Exchange(ref _isTyping, 0);
                onStatus?.Invoke(false);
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
