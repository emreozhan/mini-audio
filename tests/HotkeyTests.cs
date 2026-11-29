// Tests for hotkeys: how they are written in the settings file, which key presses make a usable global
// hotkey, and the settings box that takes one. No hotkey is registered and no setting is saved.

using System.Windows.Forms;

namespace MiniAudio.Tests
{
    static class HotkeyTests
    {
        const Keys CtrlAlt = Keys.Control | Keys.Alt;

        public static void AddTo(TestList t)
        {
            t.Add("Hotkey.Parse: ctrl+alt+s", delegate
            {
                var h = Hotkey.Parse("ctrl+alt+s");
                Check.Equal("mods 3, vk 83", "mods " + h.Mods + ", vk " + h.Vk);
            });
            t.Add("Hotkey.Parse: the hotkeys MiniAudio offered before keep their text and get a label", delegate
            {
                string got = "";
                foreach (string id in new[] { "ctrl+alt+s", "ctrl+alt+a", "ctrl+alt+f12", "ctrl+shift+f12", "win+alt+s" })
                    got += Hotkey.Parse(id).Id + " = " + Hotkey.Parse(id).Label + "; ";
                Check.Equal("ctrl+alt+s = Ctrl + Alt + S; ctrl+alt+a = Ctrl + Alt + A; ctrl+alt+f12 = Ctrl + Alt + F12; "
                    + "ctrl+shift+f12 = Ctrl + Shift + F12; win+alt+s = Win + Alt + S; ", got);
            });
            t.Add("Hotkey.Parse: none, empty and missing text mean no hotkey", delegate
            {
                Check.True(Hotkey.Parse("none").IsNone && Hotkey.Parse("").IsNone && Hotkey.Parse(null).IsNone, "expected no hotkey");
                Check.Equal("none = None", Hotkey.None.Id + " = " + Hotkey.None.Label);
            });
            t.Add("Hotkey.Parse: text that is not a hotkey means no hotkey", delegate
            {
                foreach (string bad in new[] { "ctrl+alt", "ctrl+alt+nosuchkey", "hello", "ctrl+alt+s+d", "+" })
                    Check.True(Hotkey.Parse(bad).IsNone, "\"" + bad + "\" gave " + Hotkey.Parse(bad).Id);
            });
            t.Add("Hotkey.Parse: upper case and spaces are accepted",
                delegate { Check.Equal("ctrl+alt+r", Hotkey.Parse(" Ctrl + ALT + R ").Id); });
            t.Add("Hotkey.Parse: the letter I survives a Turkish locale (dotted and dotless i)", delegate
            {
                var h = Hotkey.Parse("CTRL+ALT+I");
                Check.Equal("73 ctrl+alt+i Ctrl + Alt + I", h.Vk + " " + h.Id + " " + h.Label);
                Check.Equal((uint)73, Hotkey.Parse("ctrl+alt+i").Vk);
            });
            t.Add("Hotkey.Parse: digits, function keys and named keys round-trip", delegate
            {
                string got = "";
                foreach (string id in new[] { "ctrl+alt+1", "f13", "shift+f11", "ctrl+alt+pageup", "ctrl+alt+num5", "ctrl+alt+space" })
                    got += Hotkey.Parse(id).Id + "=" + Hotkey.Parse(id).Label + "; ";
                Check.Equal("ctrl+alt+1=Ctrl + Alt + 1; f13=F13; shift+f11=Shift + F11; ctrl+alt+pageup=Ctrl + Alt + PageUp; "
                    + "ctrl+alt+num5=Ctrl + Alt + Num5; ctrl+alt+space=Ctrl + Alt + Space; ", got);
            });
            t.Add("Hotkey: the same combination is equal, a different one is not", delegate
            {
                Check.True(Hotkey.Parse("ctrl+alt+s").Equals(Hotkey.Parse("alt+ctrl+S")), "expected equal");
                Check.True(!Hotkey.Parse("ctrl+alt+s").Equals(Hotkey.Parse("ctrl+shift+s")), "expected different");
            });

            t.Add("Hotkey.FromKeys: Ctrl + Alt + R",
                delegate { Check.Equal("ctrl+alt+r", Hotkey.FromKeys(CtrlAlt | Keys.R, false).Id); });
            t.Add("Hotkey.FromKeys: the Windows key counts as a modifier",
                delegate { Check.Equal("win+alt+r", Hotkey.FromKeys(Keys.Alt | Keys.R, true).Id); });
            t.Add("Hotkey.FromKeys: only modifiers held is not a hotkey yet", delegate
            {
                Check.True(Hotkey.FromKeys(Keys.Control | Keys.ControlKey, false) == null, "Ctrl alone gave a hotkey");
                Check.True(Hotkey.FromKeys(CtrlAlt | Keys.Menu, false) == null, "Ctrl + Alt alone gave a hotkey");
                Check.True(Hotkey.FromKeys(Keys.LWin, true) == null, "Win alone gave a hotkey");
            });
            t.Add("Hotkey.FromKeys: a plain key or Shift + key would break typing and is refused", delegate
            {
                Check.True(Hotkey.FromKeys(Keys.R, false) == null, "R alone gave a hotkey");
                Check.True(Hotkey.FromKeys(Keys.Shift | Keys.R, false) == null, "Shift + R gave a hotkey");
                Check.True(Hotkey.FromKeys(Keys.Space, false) == null, "Space alone gave a hotkey");
            });
            t.Add("Hotkey.FromKeys: function keys work alone or with Shift", delegate
            {
                Check.Equal("f13", Hotkey.FromKeys(Keys.F13, false).Id);
                Check.Equal("shift+f11", Hotkey.FromKeys(Keys.Shift | Keys.F11, false).Id);
            });
            t.Add("Hotkey.FromKeys: keys that cannot be a hotkey are refused", delegate
            {
                foreach (Keys k in new[] { Keys.Escape, Keys.Enter, Keys.Tab, Keys.CapsLock, Keys.LButton, Keys.ProcessKey })
                    Check.True(Hotkey.FromKeys(CtrlAlt | k, false) == null, "Ctrl + Alt + " + k + " gave a hotkey");
            });

            t.Add("Config: the reset hotkey is off by default and the next-device hotkey is Ctrl + Alt + S", delegate
            {
                var c = new Config();
                Check.Equal("none / ctrl+alt+s", c.ResetKey.Id + " / " + c.NextKey.Id);
            });
            t.Add("Config: hotkeys are read from their text", delegate
            {
                var c = new Config();
                c.ResetHotkey = "ctrl+alt+r";
                c.Hotkey = "nonsense";
                Check.Equal("ctrl+alt+r / none", c.ResetKey.Id + " / " + c.NextKey.Id);
            });

            t.Add("HotkeyBox: pressing a combination sets it", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    Check.True(box.Press(CtrlAlt | Keys.R, false), "the key press was not handled");
                    Check.Equal("ctrl+alt+r / Ctrl + Alt + R / 1", box.Value.Id + " / " + box.Text + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: holding only modifiers changes nothing", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Press(Keys.Control | Keys.ControlKey, false);
                    box.Press(CtrlAlt | Keys.Menu, false);
                    Check.Equal("ctrl+alt+s / 0", box.Value.Id + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: a refused combination changes nothing", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Press(Keys.Shift | Keys.R, false);
                    Check.Equal("ctrl+alt+s / 0", box.Value.Id + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: Backspace clears the hotkey", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Press(Keys.Back, false);
                    Check.Equal("none / None / 1", box.Value.Id + " / " + box.Text + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: Esc keeps the hotkey", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Press(Keys.Escape, false);
                    Check.Equal("ctrl+alt+s / Ctrl + Alt + S / 0", box.Value.Id + " / " + box.Text + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: pressing the current combination again is not a change", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Press(CtrlAlt | Keys.S, false);
                    Check.Equal("ctrl+alt+s / 0", box.Value.Id + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: a combination another action uses is refused and named", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Conflict = delegate(Hotkey h) { return h.Id == "ctrl+alt+r" ? "Next device" : null; };
                    box.Press(CtrlAlt | Keys.R, false);
                    Check.Equal("ctrl+alt+s / 0", box.Value.Id + " / " + changed[0]);
                    Check.True(box.Text.Contains("Next device"), "the box says \"" + box.Text + "\"");
                });
            });
            t.Add("HotkeyBox: taking a hotkey ends when one is set, so hotkeys work again right away", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    string events = "";
                    box.Capturing += delegate(bool on) { events += on ? "start " : "end "; };
                    box.Press(CtrlAlt | Keys.R, false);
                    Check.Equal("end / False", events.Trim() + " / " + box.IsCapturing);
                });
            });
            t.Add("HotkeyBox: Backspace and Esc end it too", delegate
            {
                foreach (Keys k in new[] { Keys.Back, Keys.Escape })
                    WithBox(delegate(HotkeyBox box, int[] changed)
                    {
                        box.Press(k, false);
                        Check.True(!box.IsCapturing, k + " left the box taking keys");
                    });
            });
            t.Add("HotkeyBox: it goes on while only modifiers are held or the combination is refused", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.Conflict = delegate(Hotkey h) { return h.Id == "ctrl+alt+r" ? "Next device" : null; };
                    box.Press(Keys.Control | Keys.ControlKey, false);
                    box.Press(Keys.Shift | Keys.R, false);
                    box.Press(CtrlAlt | Keys.R, false);
                    Check.True(box.IsCapturing, "the box stopped taking keys");
                });
            });
            t.Add("HotkeyBox: keys are not for the box while it is not taking a hotkey", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    box.EndCapture();
                    bool handled = box.Press(CtrlAlt | Keys.R, false) || box.Press(Keys.Back, false) || box.Press(Keys.Escape, false);
                    Check.Equal("False / ctrl+alt+s / 0", handled + " / " + box.Value.Id + " / " + changed[0]);
                });
            });
            t.Add("HotkeyBox: starting and ending are announced once each", delegate
            {
                using (var box = new HotkeyBox())
                {
                    string events = "";
                    box.Capturing += delegate(bool on) { events += on ? "start " : "end "; };
                    box.BeginCapture(); box.BeginCapture();
                    box.EndCapture(); box.EndCapture();
                    Check.Equal("start end", events.Trim());
                }
            });
            t.Add("HotkeyBox: Tab is left alone so the keyboard can leave the box", delegate
            {
                WithBox(delegate(HotkeyBox box, int[] changed)
                {
                    Check.True(!box.Press(Keys.Tab, false) && !box.Press(Keys.Shift | Keys.Tab, false), "Tab was swallowed");
                });
            });
        }

        // A box holding Ctrl + Alt + S that is taking a hotkey (as after a click); changed[0] counts ValueChanged
        static void WithBox(System.Action<HotkeyBox, int[]> body)
        {
            using (var box = new HotkeyBox())
            {
                box.Value = Hotkey.Parse("ctrl+alt+s");
                box.BeginCapture();
                var changed = new int[1];
                box.ValueChanged += delegate { changed[0]++; };
                body(box, changed);
            }
        }
    }
}
