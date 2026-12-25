using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace MagpieTalk
{
    internal enum Gesture { None, Press, Record, Release, Cancel }

    internal sealed class HoldButton
    {
        private enum State { Blocked, Ready, Holding, Recording }
        private State state;
        private long pressed;

        internal void Block() { state = State.Blocked; }

        internal Gesture Sample(bool down, bool interrupted, long milliseconds)
        {
            if (interrupted)
            {
                bool active = state == State.Holding || state == State.Recording;
                Block();
                return active ? Gesture.Cancel : Gesture.None;
            }
            if (!down)
            {
                var previous = state;
                state = State.Ready;
                if (previous == State.Recording) return Gesture.Release;
                return previous == State.Holding ? Gesture.Cancel : Gesture.None;
            }
            if (state == State.Ready)
            {
                pressed = milliseconds;
                state = State.Holding;
                return Gesture.Press;
            }
            if (state == State.Holding && milliseconds - pressed >= 250)
            {
                state = State.Recording;
                return Gesture.Record;
            }
            return Gesture.None;
        }
    }

    internal static class Desktop
    {
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] events, int size);

        [StructLayout(LayoutKind.Sequential)]
        private struct ThreadInfo
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, Menu, MoveSize, Caret;
            internal int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct Input
        {
            [FieldOffset(0)] internal uint Type;
            [FieldOffset(10)] internal ushort Character;
            [FieldOffset(12)] internal uint Flags;
        }

        internal static bool Down(Keys key) { return GetAsyncKeyState((int)key) < 0; }

        internal static bool Busy(Keys shortcut, Func<Keys, bool> down)
        {
            return down(Keys.LControlKey) || (shortcut != Keys.RControlKey && down(Keys.RControlKey)) ||
                   down(Keys.ShiftKey) || down(Keys.Menu) || down(Keys.LWin) || down(Keys.RWin) ||
                   down(Keys.LButton) || down(Keys.RButton) || down(Keys.Escape) || down(Keys.Tab) || down(Keys.Return);
        }

        internal static bool ShortcutConflict(Keys shortcut, Func<Keys, bool> down)
        {
            return Busy(shortcut, down) || (shortcut == Keys.RControlKey &&
                (down(Keys.C) || down(Keys.V) || down(Keys.X) || down(Keys.A) || down(Keys.Z) || down(Keys.Y) ||
                 down(Keys.S) || down(Keys.F) || down(Keys.W) || down(Keys.T) || down(Keys.Space) ||
                 down(Keys.Left) || down(Keys.Right) || down(Keys.Up) || down(Keys.Down) ||
                 down(Keys.Back) || down(Keys.Delete) || down(Keys.Home) || down(Keys.End) || down(Keys.F8)));
        }

        internal static IntPtr Focus(IntPtr window)
        {
            var info = new ThreadInfo { Size = Marshal.SizeOf(typeof(ThreadInfo)) };
            if (window == IntPtr.Zero || window != GetForegroundWindow() || !GetGUIThreadInfo(0, ref info) ||
                window != info.Active || info.Menu != IntPtr.Zero) return IntPtr.Zero;
            return info.Focus;
        }

        private static bool Writable(AutomationElement element, ControlType type)
        {
            if (type != ControlType.Edit && type != ControlType.Document && type != ControlType.ComboBox)
                return false;
            object pattern;
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                return !((ValuePattern)pattern).Current.IsReadOnly;
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return false;
            var text = (TextPattern)pattern;
            var selections = text.GetSelection();
            var range = selections.Length == 1 ? selections[0] : text.DocumentRange;
            return object.Equals(range.GetAttributeValue(TextPattern.IsReadOnlyAttribute), false);
        }

        internal static bool TerminalAllowed(bool enabled, string control, string process)
        {
            return enabled && control == "TermControl" && string.Equals(process, "WindowsTerminal", StringComparison.OrdinalIgnoreCase);
        }

        private static int[] EditorId(bool terminal)
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                if (element == null) return null;
                var properties = element.Current;
                if (properties.IsPassword) return new int[0];
                if (!properties.IsEnabled || !properties.HasKeyboardFocus) return null;
                if (properties.ClassName == "TermControl")
                {
                    using (var process = System.Diagnostics.Process.GetProcessById(properties.ProcessId))
                        if (!TerminalAllowed(terminal, properties.ClassName, process.ProcessName)) return null;
                }
                else if (!Writable(element, properties.ControlType)) return null;
                var identifier = element.GetRuntimeId();
                return identifier != null && identifier.Length > 0 ? identifier : null;
            }
            catch (Exception) { return null; }
        }

        internal static async Task<int[]> ReadEditorAsync(bool terminal)
        {
            var read = Task.Run(() => EditorId(terminal));
            if (await Task.WhenAny(read, Task.Delay(1300)) != read) return null;
            return await read;
        }

        internal static InputTarget Capture(bool copyOnly = false, bool terminal = false)
        {
            IntPtr window = GetForegroundWindow();
            IntPtr focus = Focus(window);
            if (focus == IntPtr.Zero) return null;
            return new InputTarget(window, focus, copyOnly ? Task.FromResult<int[]>(null) : ReadEditorAsync(terminal), terminal);
        }

        internal static bool WriteText(InputTarget target, string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 4096 || text != Magpie.SingleLine(text)) return false;
            var events = new Input[text.Length * 2];
            for (int index = 0; index < text.Length; index++)
            {
                events[index * 2] = new Input { Type = 1, Character = text[index], Flags = 4 };
                events[index * 2 + 1] = new Input { Type = 1, Character = text[index], Flags = 6 };
            }
            if (Busy(Keys.None, Down) || !target.SameWindow) return false;
            return SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) == events.Length;
        }
    }

    internal sealed class SpeechKey : IDisposable
    {
        internal static bool Matches(Keys binding, Func<Keys,bool> down)
        {
            Keys mods = Keys.None;
            if (down(Keys.ControlKey)) mods |= Keys.Control;
            if (down(Keys.ShiftKey)) mods |= Keys.Shift;
            if (down(Keys.Menu)) mods |= Keys.Alt;
            return mods == (binding & Keys.Modifiers) && !down(Keys.LWin) && !down(Keys.RWin) && !down(Keys.Escape);
        }
        internal static bool Allowed(Keys binding)
        {
            Keys main = binding & Keys.KeyCode;
            if (binding == Keys.RControlKey) return true;
            if ((binding & ~(Keys.KeyCode | Keys.Control | Keys.Shift | Keys.Alt)) != 0) return false;
            if (main == Keys.F4 && (binding & Keys.Alt) != 0) return false;
            return (main >= Keys.D0 && main <= Keys.D9) || (main >= Keys.A && main <= Keys.Z) ||
                (main >= Keys.NumPad0 && main <= Keys.Divide) || (main >= Keys.F1 && main <= Keys.F24) ||
                (main >= Keys.Oem1 && main <= Keys.Oem3) || (main >= Keys.Oem4 && main <= Keys.Oem8) ||
                main == Keys.Oem102 || main == Keys.Space || main == Keys.Insert || main == Keys.Home ||
                main == Keys.End || (main >= Keys.Left && main <= Keys.Down) || main == Keys.PageUp || main == Keys.PageDown;
        }
        private delegate IntPtr Handler(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int type, Handler callback, IntPtr module, uint thread);
        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
        private readonly Handler callback;
        private IntPtr hook, window, focus;
        private Keys key;
        private bool held, passed;
        internal bool Down, Consumed;
        internal SpeechKey() { callback = Filter; }
        internal bool Configure(Keys value)
        {
            Dispose();
            key = value;
            if (value == Keys.None || value == Keys.RControlKey) return true;
            passed = Desktop.Down(value & Keys.KeyCode);
            hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
            return hook != IntPtr.Zero;
        }
        private void Finish()
        {
            if (Down && !Consumed && (key & Keys.Modifiers) == 0 && focus != IntPtr.Zero && Desktop.Focus(window) == focus && !Desktop.Busy(key, Desktop.Down))
            {
                keybd_event((byte)key, 0, 0, UIntPtr.Zero);
                keybd_event((byte)key, 0, 2, UIntPtr.Zero);
            }
            Down = false;
        }
        private IntPtr Filter(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && (Marshal.ReadInt32(data, 8) & 16) == 0)
            {
                bool up = (Marshal.ReadInt32(data, 8) & 128) != 0;
                if (Marshal.ReadInt32(data) == (int)(key & Keys.KeyCode))
                {
                    if (up)
                    {
                        passed = false;
                        if (held) { held = false; Finish(); return (IntPtr)1; }
                    }
                    else if (held) return (IntPtr)1;
                    else if (!passed)
                    {
                        window = Desktop.GetForegroundWindow();
                        focus = Desktop.Focus(window);
                        if (focus != IntPtr.Zero && Matches(key, Desktop.Down) && !Desktop.Down(Keys.LButton) && !Desktop.Down(Keys.RButton))
                        {
                            Consumed = false;
                            held = Down = true;
                            return (IntPtr)1;
                        }
                        passed = true;
                    }
                }
                else if (Down && !up && !Consumed) Finish();
            }
            return CallNextHookEx(hook, code, message, data);
        }
        public void Dispose()
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            Down = held = false;
        }
    }

    internal sealed class InputTarget
    {
        internal readonly IntPtr Window;
        private readonly IntPtr focus;
        private readonly Task<int[]> initialEditor;
        private bool changed;

        private readonly bool terminal;
        internal InputTarget(IntPtr window, IntPtr focused, Task<int[]> editor, bool terminal = false)
        {
            this.terminal = terminal;
            Window = window;
            focus = focused;
            initialEditor = editor;
        }

        internal bool SameWindow { get { return !changed && Desktop.Focus(Window) == focus; } }
        internal bool Ready { get { return initialEditor.IsCompleted; } }
        internal bool Password { get { return Ready && initialEditor.Result != null && initialEditor.Result.Length == 0; } }
        internal bool Editable { get { return Ready && initialEditor.Result != null && !Password; } }
        internal void Invalidate() { changed = true; }

        internal async Task<bool> TryInsertAsync(string text, CancellationToken token)
        {
            if (!SameWindow) return false;
            int[] before = await initialEditor;
            if (before == null || Password || !SameWindow) return false;
            int[] after = await Desktop.ReadEditorAsync(terminal);
            token.ThrowIfCancellationRequested();
            return after != null && before.SequenceEqual(after) && Desktop.WriteText(this, text);
        }
    }
}
