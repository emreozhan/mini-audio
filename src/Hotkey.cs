// Hotkeys: a global key combination, how it is written in the settings file ("ctrl+alt+s", "none"),
// and the settings box that takes one from the keyboard.

using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace MiniAudio
{
    class Hotkey
    {
        public static readonly Hotkey None = new Hotkey(0, 0);

        public readonly uint Mods; // Win32.MOD_* flags
        public readonly uint Vk;   // virtual key; 0 = no hotkey

        public Hotkey(uint mods, uint vk) { Mods = vk == 0 ? 0 : mods; Vk = vk; }

        public bool IsNone { get { return Vk == 0; } }

        // Text for the settings file
        public string Id { get { return IsNone ? "none" : Join("+").ToLowerInvariant(); } }

        // Text for people: "Ctrl + Alt + S"
        public string Label { get { return IsNone ? "None" : Join(" + "); } }

        string Join(string separator)
        {
            var parts = new List<string>();
            if ((Mods & Win32.MOD_WIN) != 0) parts.Add("Win");
            if ((Mods & Win32.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((Mods & Win32.MOD_ALT) != 0) parts.Add("Alt");
            if ((Mods & Win32.MOD_SHIFT) != 0) parts.Add("Shift");
            parts.Add(KeyName(Vk));
            return string.Join(separator, parts.ToArray());
        }

        public override bool Equals(object obj)
        {
            var other = obj as Hotkey;
            return other != null && other.Mods == Mods && other.Vk == Vk;
        }

        public override int GetHashCode() { return (int)(Mods << 16 | Vk); }

        // Anything that is not a hotkey gives None. Invariant casing: with a Turkish locale "I" would not match "i".
        public static Hotkey Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return None;
            uint mods = 0, vk = 0;
            foreach (string raw in text.Split('+'))
            {
                string part = raw.Trim().ToLowerInvariant();
                uint key;
                if (part == "ctrl") mods |= Win32.MOD_CONTROL;
                else if (part == "alt") mods |= Win32.MOD_ALT;
                else if (part == "shift") mods |= Win32.MOD_SHIFT;
                else if (part == "win") mods |= Win32.MOD_WIN;
                else if (vk == 0 && KeysByName.TryGetValue(part, out key)) vk = key;
                else return None; // unknown word, or a second key
            }
            return vk == 0 ? None : new Hotkey(mods, vk);
        }

        // From a key press in the settings box (win: a Windows key is held). null while only modifiers are
        // down, and for combinations that cannot be a global hotkey: a plain key or Shift + key would take
        // that key away from typing, so Ctrl, Alt or Win is required, except for function keys.
        public static Hotkey FromKeys(Keys keyData, bool win)
        {
            uint vk = (uint)(keyData & Keys.KeyCode);
            if (!Names.ContainsKey(vk)) return null;
            uint mods = (win ? Win32.MOD_WIN : 0)
                | ((keyData & Keys.Control) != 0 ? Win32.MOD_CONTROL : 0)
                | ((keyData & Keys.Alt) != 0 ? Win32.MOD_ALT : 0)
                | ((keyData & Keys.Shift) != 0 ? Win32.MOD_SHIFT : 0);
            bool functionKey = vk >= 0x70 && vk <= 0x87;
            if ((mods & ~Win32.MOD_SHIFT) == 0 && !functionKey) return null;
            return new Hotkey(mods, vk);
        }

        // ---- key names ----

        static readonly Dictionary<uint, string> Names = BuildNames();
        static readonly Dictionary<string, uint> KeysByName = BuildKeysByName();

        static string KeyName(uint vk)
        {
            string name;
            return Names.TryGetValue(vk, out name) ? name : "Key" + vk;
        }

        // The keys a hotkey can end in: letters, digits, function keys, navigation keys, the number pad
        // and the punctuation keys. Modifiers, Esc, Enter, Tab, Backspace and lock keys are left out.
        static Dictionary<uint, string> BuildNames()
        {
            var n = new Dictionary<uint, string>();
            for (uint c = 'A'; c <= 'Z'; c++) n[c] = ((char)c).ToString();
            for (uint c = '0'; c <= '9'; c++) n[c] = ((char)c).ToString();
            for (uint f = 1; f <= 24; f++) n[0x6F + f] = "F" + f;
            for (uint d = 0; d <= 9; d++) n[0x60 + d] = "Num" + d;
            n[0x20] = "Space"; n[0x21] = "PageUp"; n[0x22] = "PageDown"; n[0x23] = "End"; n[0x24] = "Home";
            n[0x25] = "Left"; n[0x26] = "Up"; n[0x27] = "Right"; n[0x28] = "Down";
            n[0x2D] = "Insert"; n[0x2E] = "Delete"; n[0x13] = "Pause";
            n[0x6A] = "NumMultiply"; n[0x6B] = "NumAdd"; n[0x6D] = "NumSubtract"; n[0x6E] = "NumDecimal"; n[0x6F] = "NumDivide";
            n[0xBA] = "Semicolon"; n[0xBB] = "Plus"; n[0xBC] = "Comma"; n[0xBD] = "Minus"; n[0xBE] = "Period";
            n[0xBF] = "Slash"; n[0xC0] = "Backquote"; n[0xDB] = "BracketLeft"; n[0xDC] = "Backslash";
            n[0xDD] = "BracketRight"; n[0xDE] = "Quote"; n[0xE2] = "IntlBackslash";
            return n;
        }

        static Dictionary<string, uint> BuildKeysByName()
        {
            var k = new Dictionary<string, uint>();
            foreach (var pair in Names) k[pair.Value.ToLowerInvariant()] = pair.Key;
            return k;
        }
    }

    // Settings box that takes a hotkey: click it and press the keys. Backspace or Delete clears it,
    // Esc keeps the old one, Tab moves on. It takes keys only from the click until a hotkey is set or the
    // box or its window loses the keyboard; the rest of the time the registered hotkeys work as usual.
    class HotkeyBox : TextBox
    {
        Hotkey value = Hotkey.None;

        public event Action ValueChanged;
        public event Action<bool> Capturing;   // true while the box takes a hotkey: global hotkeys must be
                                               // off then, or Windows keeps their keys away from the box
        public Func<Hotkey, string> Conflict;  // name of another action that already uses a hotkey, or null

        public HotkeyBox()
        {
            ReadOnly = true;
            ShortcutsEnabled = false;
            BackColor = System.Drawing.SystemColors.Window;
            Cursor = Cursors.Hand;
            TextAlign = HorizontalAlignment.Center;
            Text = value.Label;
        }

        public bool IsCapturing { get; private set; }

        public void BeginCapture()
        {
            if (IsCapturing) return;
            IsCapturing = true;
            Text = "Press keys…";
            if (Capturing != null) Capturing(true);
        }

        public void EndCapture()
        {
            if (!IsCapturing) return;
            IsCapturing = false;
            Text = value.Label;
            if (Capturing != null) Capturing(false);
        }

        public Hotkey Value
        {
            get { return value; }
            set { this.value = value ?? Hotkey.None; Text = this.value.Label; }
        }

        // One key press. Returns false when the key is not for the box.
        public bool Press(Keys keyData, bool win)
        {
            Keys key = keyData & Keys.KeyCode;
            bool plain = (keyData & Keys.Modifiers) == 0 && !win;
            if (!IsCapturing || key == Keys.Tab) return false;
            if (key == Keys.Escape && plain) { EndCapture(); return true; }
            if ((key == Keys.Back || key == Keys.Delete) && plain) { Set(Hotkey.None); return true; }

            var pressed = Hotkey.FromKeys(keyData, win);
            if (pressed == null) return true; // modifiers only, or not usable: wait for more
            string other = Conflict != null ? Conflict(pressed) : null;
            if (other != null) { Text = "Used by " + other; return true; }
            Set(pressed);
            return true;
        }

        // Ends the capture first, so whoever hears ValueChanged can register the new hotkey right away
        void Set(Hotkey h)
        {
            bool changed = !h.Equals(value);
            value = h;
            EndCapture();
            if (changed && ValueChanged != null) ValueChanged();
        }

        // Keys reach the box here before the window handles them (Esc would close it, Alt opens menus)
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool win = Win32.GetKeyState(0x5B) < 0 || Win32.GetKeyState(0x5C) < 0; // left and right Windows key
            return Press(keyData, win) || base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnEnter(EventArgs e) { base.OnEnter(e); BeginCapture(); }

        // A click on the box that already has the keyboard starts over
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); BeginCapture(); }

        protected override void OnLeave(EventArgs e) { base.OnLeave(e); EndCapture(); }

        // Also when the whole window goes to the background: the box stays the window's active control then,
        // and must not keep the hotkeys off
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); EndCapture(); }
    }
}
