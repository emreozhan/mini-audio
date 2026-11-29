// Tray app: icon, menu, hotkey and auto switching rules.
//
// Auto switching (device events are coalesced for 700 ms, then evaluated):
//  - If a newly connected output is checked in the list, switch to it.
//  - If the device in use disconnected, switch to the first connected, checked device in priority order
//    (otherwise Windows often falls back to monitor audio).
//  - Anything else (a manual choice, a monitor waking up, ...) is left alone.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MiniAudio
{
    class HotkeyWindow : NativeWindow
    {
        public event Action<int> Pressed; // the id the hotkey was registered with
        public HotkeyWindow() { CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_HOTKEY && Pressed != null) Pressed(m.WParam.ToInt32());
            base.WndProc(ref m);
        }
    }

    class TrayApp : ApplicationContext
    {
        const int NextHotkeyId = 1, ResetHotkeyId = 2;

        readonly Config config;
        readonly AudioService audio;
        readonly AppAudioService appAudio;
        readonly Control invoker;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly Flyout flyout;
        readonly Osd osd;
        readonly HotkeyWindow hotkeyWin;
        readonly Timer debounce, poll, softTimer, resetTimer;
        readonly Dictionary<string, Icon> iconCache = new Dictionary<string, Icon>();
        SettingsForm settingsForm;
        readonly string[] registeredHotkeys = new string[3]; // by hotkey id: what is registered now
        bool hotkeysPaused; // a settings box is taking a hotkey from the keyboard

        HashSet<string> knownActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string snapshotDefault;
        bool initialized;
        string trayKey, trayText;

        public TrayApp()
        {
            invoker = new Control();
            IntPtr forceHandle = invoker.Handle; // a handle is required to marshal COM events to the UI thread

            config = Config.Load();
            audio = new AudioService(invoker);
            audio.DevicesChanged += ScheduleEvaluate;

            osd = new Osd();
            appAudio = new AppAudioService(audio, config, true);
            flyout = new Flyout(audio, appAudio, config);
            flyout.SwitchRequested += delegate(AudioDevice d) { if (SwitchTo(d, null)) flyout.RefreshDevices(); };
            flyout.SettingsRequested += OpenSettings;
            flyout.AutoToggled += delegate { config.Auto = !config.Auto; config.Save(); };
            flyout.SoftwareVolumeToggled += delegate { ToggleSoftwareVolume(false); }; // the flyout shows the state itself
            flyout.ResetRequested += ResetDevice;

            menu = new ContextMenuStrip();
            menu.Opening += delegate { BuildMenu(); };

            tray = new NotifyIcon();
            tray.ContextMenuStrip = menu;
            tray.MouseClick += OnTrayClick;

            hotkeyWin = new HotkeyWindow();
            hotkeyWin.Pressed += delegate(int id) { if (id == ResetHotkeyId) ResetFromHotkey(); else CycleNext(); };
            RegisterHotkeys(false);

            debounce = new Timer();
            debounce.Interval = 700;
            debounce.Tick += delegate { debounce.Stop(); Evaluate(); };

            poll = new Timer(); // refresh icon/tooltip after volume keys etc.
            poll.Interval = 1000;
            poll.Tick += delegate { OnPoll(); };
            poll.Start();

            softTimer = new Timer(); // software volume follows the volume keys and catches new sessions
            softTimer.Interval = 100;
            softTimer.Tick += delegate { if (!appAudio.ApplySoftwareVolume()) SoftwareVolumeEnded("Software volume off · device disconnected"); };
            SystemEvents.SessionEnding += OnSessionEnding;

            resetTimer = new Timer(); // watches a device that is being reset until it is back
            resetTimer.Interval = 150;
            resetTimer.Tick += delegate { CheckReset(); };

            bool firstRun = config.IsNew;
            Evaluate();
            tray.Visible = true;
            if (firstRun)
            {
                config.Save();
                tray.ShowBalloonTip(4000, "MiniAudio is running",
                    "Click the icon to manage devices and volume. Right-click: menu, middle-click: mute.",
                    ToolTipIcon.Info);
            }
        }

        int pollCount;

        void OnPoll()
        {
            UpdateTray();
            // Prepare the channels of apps that start playing: saved balance, or the full level back after an
            // earlier software volume (the flyout does this itself while open)
            if (++pollCount % 3 == 0 && !flyout.Visible) appAudio.GetApps();
        }

        // ---- software volume ----

        string softName, softGlyph; // for the notice when software volume ends on its own

        // Turns software volume on for the default output, or off again (wherever it is on)
        void ToggleSoftwareVolume(bool notice)
        {
            bool on = appAudio.SoftwareDeviceId == null;
            if (on)
            {
                var d = audio.GetDefault(EDataFlow.Render);
                if (d == null) return;
                StartSoftwareVolume(d);
            }
            else StopSoftwareVolume();
            if (notice && config.ShowOsd) osd.ShowMessage(softGlyph, softName, on ? "Software volume on" : "Software volume off");
            UpdateTray();
            flyout.Invalidate();
        }

        void StartSoftwareVolume(AudioDevice d)
        {
            appAudio.SetSoftwareVolume(d);
            softName = d.Name;
            softGlyph = Glyphs.ForDevice(d);
            softTimer.Start();
        }

        void SoftwareVolumeEnded(string reason)
        {
            softTimer.Stop();
            // no notice during a reset: software volume is turned back on when the device returns
            if (config.ShowOsd && softName != null && reset == null) osd.ShowMessage(softGlyph, softName, reason);
            UpdateTray();
            flyout.RefreshDevices();
        }

        // Windows is shutting down or signing out: give apps their full level back before MiniAudio is closed
        void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            if (invoker.InvokeRequired) { invoker.Invoke((Action)StopSoftwareVolume); return; }
            StopSoftwareVolume();
        }

        void StopSoftwareVolume()
        {
            softTimer.Stop();
            appAudio.SetSoftwareVolume(null);
        }

        // ---- reset device ----

        ResetWatch reset;   // a reset in progress: the device is leaving or on its way back
        bool resetAsking;   // waiting for the copy that runs with administrator rights

        // Reconnects the USB device of the default output as if it was unplugged and plugged back in (see UsbReset)
        void ResetDevice()
        {
            if (reset != null || resetAsking) return;
            var d = audio.GetDefault(EDataFlow.Render);
            if (d == null || !UsbReset.CanReset(d)) return;

            var watch = new ResetWatch();
            watch.Id = d.Id;
            watch.Name = d.Name;
            watch.Glyph = Glyphs.ForDevice(d);
            watch.Soft = string.Equals(appAudio.SoftwareDeviceId, d.Id, StringComparison.OrdinalIgnoreCase);

            Process p;
            try { p = UsbReset.StartElevated(d.Id); }
            catch (Win32Exception) { return; } // declined at the administrator prompt
            if (p == null) return;
            resetAsking = true;
            p.EnableRaisingEvents = true;
            p.Exited += delegate
            {
                // runs on a worker thread, where an exception would close MiniAudio
                try
                {
                    int code = p.ExitCode;
                    p.Dispose();
                    invoker.BeginInvoke((Action)delegate { ResetStarted(watch, code); });
                }
                catch { }
            };
        }

        // A button for a non-USB output is dimmed; a hotkey has to say why nothing happens
        void ResetFromHotkey()
        {
            var d = audio.GetDefault(EDataFlow.Render);
            if (d == null) return;
            if (UsbReset.CanReset(d)) ResetDevice();
            else if (config.ShowOsd) osd.ShowMessage(Glyphs.ForDevice(d), d.Name, "Reset is only for USB outputs");
        }

        void ResetStarted(ResetWatch watch, int exitCode)
        {
            resetAsking = false;
            if (exitCode != 0)
            {
                tray.ShowBalloonTip(4000, "MiniAudio", watch.Name + " could not be reset.", ToolTipIcon.Warning);
                return;
            }
            watch.StartTick = Environment.TickCount;
            reset = watch;
            resetTimer.Start();
            if (config.ShowOsd) osd.ShowMessage(watch.Glyph, watch.Name, "Resetting · reconnecting…");
        }

        // The device is back: it is the default output again, with software volume if it had it. Sessions
        // lowered by software volume come back lowered, so turning it on again right away keeps the level.
        void CheckReset()
        {
            if (reset == null) { resetTimer.Stop(); return; }
            AudioDevice d = null;
            foreach (var o in audio.GetDevices(EDataFlow.Render, DeviceState.Active))
                if (string.Equals(o.Id, reset.Id, StringComparison.OrdinalIgnoreCase)) d = o;
            var step = reset.Next(unchecked(Environment.TickCount - reset.StartTick), d != null);
            if (step == ResetWatch.Step.Wait) return;

            var done = reset;
            reset = null;
            resetTimer.Stop();
            if (step != ResetWatch.Step.Back)
            {
                tray.ShowBalloonTip(5000, "MiniAudio", done.Name + (step == ResetWatch.Step.Lost
                    ? " did not come back after the reset. Unplug it and plug it back in."
                    : " did not react to the reset. Unplug it and plug it back in instead."), ToolTipIcon.Warning);
                return;
            }
            if (done.Soft && appAudio.SoftwareDeviceId == null) StartSoftwareVolume(d);
            if (!string.Equals(audio.GetDefaultId(EDataFlow.Render, ERole.Console), d.Id, StringComparison.OrdinalIgnoreCase)) SwitchTo(d, null);
            if (config.ShowOsd) osd.ShowMessage(done.Glyph, done.Name, done.Soft ? "Reset done · Software volume is still on" : "Reset done");
            UpdateTray();
            flyout.RefreshDevices();
        }

        // ---- auto switching ----

        void ScheduleEvaluate()
        {
            debounce.Stop();
            debounce.Start();
        }

        void Evaluate()
        {
            var outs = audio.GetDevices(EDataFlow.Render, DeviceState.Active);
            string cur = audio.GetDefaultId(EDataFlow.Render, ERole.Console);
            if (config.EnsureKnown(outs, cur)) config.Save();

            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in outs) active.Add(d.Id);

            AudioDevice target = null;
            string reason = null;
            if (initialized && config.Auto)
            {
                if (config.AutoConnect)
                {
                    foreach (var d in outs)
                        if (!knownActive.Contains(d.Id) && config.IsIncluded(d.Id)
                            && (target == null || config.Rank(d.Id) < config.Rank(target.Id)))
                            target = d;
                    if (target != null) reason = "Connected · now the default output";
                }
                if (target == null && config.AutoFallback && snapshotDefault != null && !active.Contains(snapshotDefault))
                {
                    target = BestIncluded(outs);
                    if (target != null) reason = "Previous device disconnected · switched back";
                }
            }
            knownActive = active;
            initialized = true;

            if (reset != null) reason = null; // a reset shows its own notices
            if (target != null && !string.Equals(target.Id, cur, StringComparison.OrdinalIgnoreCase))
            {
                if (SwitchTo(target, reason)) cur = target.Id;
            }
            snapshotDefault = cur;
            flyout.RefreshDevices();
            UpdateTray();
        }

        AudioDevice BestIncluded(List<AudioDevice> outs)
        {
            AudioDevice best = null;
            foreach (var d in outs)
                if (config.IsIncluded(d.Id) && (best == null || config.Rank(d.Id) < config.Rank(best.Id)))
                    best = d;
            return best;
        }

        // shows an on-screen notice when reason is not null
        bool SwitchTo(AudioDevice d, string reason)
        {
            if (!Switcher.Apply(audio, config, d))
            {
                tray.ShowBalloonTip(3000, "MiniAudio", d.Name + " could not be set as default.", ToolTipIcon.Warning);
                return false;
            }
            if (d.Flow == EDataFlow.Render) snapshotDefault = d.Id;
            if (reason != null && config.ShowOsd) osd.ShowMessage(Glyphs.ForDevice(d), d.Name, reason);
            UpdateTray();
            return true;
        }

        void CycleNext()
        {
            var outs = audio.GetDevices(EDataFlow.Render, DeviceState.Active);
            var list = new List<AudioDevice>();
            foreach (var d in outs) if (config.IsIncluded(d.Id)) list.Add(d);
            if (list.Count == 0) list = outs;
            if (list.Count == 0) return;
            list.Sort(delegate(AudioDevice a, AudioDevice b) { return config.Rank(a.Id).CompareTo(config.Rank(b.Id)); });

            string cur = audio.GetDefaultId(EDataFlow.Render, ERole.Console);
            int i = list.FindIndex(delegate(AudioDevice d) { return string.Equals(d.Id, cur, StringComparison.OrdinalIgnoreCase); });
            var next = list[(i + 1) % list.Count];
            if (next.Id == cur) { if (config.ShowOsd) osd.ShowMessage(Glyphs.ForDevice(next), next.Name, "No other device to switch to"); return; }
            SwitchTo(next, "Default output · " + (i + 2 > list.Count ? 1 : i + 2) + "/" + list.Count);
        }

        // ---- tray ----

        void OnTrayClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                // Clicking the icon while open first deactivates and hides the flyout; don't reopen it right away
                if (Environment.TickCount - flyout.LastHiddenTick < 300) return;
                flyout.ShowNear(Cursor.Position);
            }
            else if (e.Button == MouseButtons.Middle)
            {
                var d = audio.GetDefault(EDataFlow.Render);
                if (d != null) { d.SetMute(!d.GetMute()); UpdateTray(); }
            }
        }

        void UpdateTray()
        {
            var d = audio.GetDefault(EDataFlow.Render);
            float vol = d != null ? d.GetVolume() : -1f;
            bool muted = d != null && d.GetMute();
            bool light = Theme.TaskbarLight();
            string softId = appAudio.SoftwareDeviceId;
            bool soft = softId != null;
            string glyph = muted ? Glyphs.Mute : Glyphs.ForDevice(d);

            // the accent color is part of the key: it can change while MiniAudio runs
            string key = glyph + (light ? "L" : "D") + (soft ? Theme.AccentOn(light).ToArgb().ToString("X8") : "");
            if (key != trayKey)
            {
                trayKey = key;
                tray.Icon = GetIcon(key, glyph, light, soft);
            }

            bool softElsewhere = soft && (d == null || !string.Equals(d.Id, softId, StringComparison.OrdinalIgnoreCase));
            string text = TrayLook.Text(d != null ? d.Name : null, vol, muted, soft, softElsewhere ? softName : null);
            if (text != trayText) { trayText = text; tray.Text = text; }
        }

        Icon GetIcon(string key, string glyph, bool light, bool soft)
        {
            Icon cached;
            if (iconCache.TryGetValue(key, out cached)) return cached;

            Icon result;
            using (var bmp = TrayLook.Icon(glyph, light, soft, SystemInformation.SmallIconSize.Width))
            {
                IntPtr h = bmp.GetHicon();
                try { using (var tmp = Icon.FromHandle(h)) result = (Icon)tmp.Clone(); }
                finally { Win32.DestroyIcon(h); }
            }
            iconCache[key] = result;
            return result;
        }

        void BuildMenu()
        {
            menu.Items.Clear();
            var head = new ToolStripMenuItem("Output device");
            head.Enabled = false;
            menu.Items.Add(head);

            var outs = audio.GetDevices(EDataFlow.Render, DeviceState.Active);
            outs.Sort(delegate(AudioDevice a, AudioDevice b) { return config.Rank(a.Id).CompareTo(config.Rank(b.Id)); });
            string cur = audio.GetDefaultId(EDataFlow.Render, ERole.Console);
            foreach (var d in outs)
            {
                var it = new ToolStripMenuItem(d.Name);
                it.Checked = string.Equals(d.Id, cur, StringComparison.OrdinalIgnoreCase);
                AudioDevice dev = d;
                it.Click += delegate { SwitchTo(dev, null); };
                menu.Items.Add(it);
            }
            var soft = new ToolStripMenuItem("Software volume");
            soft.ToolTipText = "Also lowers the sound on this PC, for a device that ignores volume changes. Ends when MiniAudio closes.";
            soft.Checked = appAudio.SoftwareDeviceId != null;
            soft.Enabled = soft.Checked || cur != null;
            soft.Click += delegate { ToggleSoftwareVolume(true); };
            menu.Items.Add(soft);
            var resetItem = new ToolStripMenuItem("Reset device");
            if (!config.ResetKey.IsNone) resetItem.ShortcutKeyDisplayString = config.ResetKey.Label.Replace(" ", "");
            resetItem.ToolTipText = "Reconnects the default output as if it was unplugged and plugged back in (USB only). Asks for administrator rights.";
            resetItem.Enabled = reset == null && !resetAsking
                && UsbReset.CanReset(outs.Find(delegate(AudioDevice d) { return string.Equals(d.Id, cur, StringComparison.OrdinalIgnoreCase); }));
            resetItem.Click += delegate { ResetDevice(); };
            menu.Items.Add(resetItem);

            menu.Items.Add(new ToolStripSeparator());
            var auto = new ToolStripMenuItem("Auto switch");
            auto.Checked = config.Auto;
            auto.Click += delegate { config.Auto = !config.Auto; config.Save(); };
            menu.Items.Add(auto);
            var next = new ToolStripMenuItem("Next device");
            if (!config.NextKey.IsNone) next.ShortcutKeyDisplayString = config.NextKey.Label.Replace(" ", "");
            next.Click += delegate { CycleNext(); };
            menu.Items.Add(next);
            var settings = new ToolStripMenuItem("Settings…");
            settings.Click += delegate { OpenSettings(); };
            menu.Items.Add(settings);

            menu.Items.Add(new ToolStripSeparator());
            var winSettings = new ToolStripMenuItem("Windows sound settings");
            winSettings.Click += delegate { Launch("ms-settings:sound", null); };
            menu.Items.Add(winSettings);
            var panel = new ToolStripMenuItem("Sound control panel");
            panel.Click += delegate { Launch("control.exe", "mmsys.cpl"); };
            menu.Items.Add(panel);

            menu.Items.Add(new ToolStripSeparator());
            var exit = new ToolStripMenuItem("Exit");
            exit.Click += delegate { ExitApp(); };
            menu.Items.Add(exit);
        }

        static void Launch(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file);
                if (args != null) psi.Arguments = args;
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch { }
        }

        void OpenSettings()
        {
            if (settingsForm != null && !settingsForm.IsDisposed) { settingsForm.Activate(); return; }
            settingsForm = new SettingsForm(config, audio.GetDevices(EDataFlow.Render, DeviceState.Active));
            settingsForm.Changed += delegate { RegisterHotkeys(true); };
            settingsForm.HotkeyCapture += PauseHotkeys;
            settingsForm.FormClosed += delegate { settingsForm = null; PauseHotkeys(false); };
            settingsForm.Show();
            settingsForm.Activate();
        }

        // ---- hotkey ----

        void RegisterHotkeys(bool showError)
        {
            if (hotkeysPaused) return;
            RegisterHotkey(NextHotkeyId, config.NextKey, showError);
            RegisterHotkey(ResetHotkeyId, config.ResetKey, showError);
        }

        void RegisterHotkey(int id, Hotkey key, bool showError)
        {
            if (key.Id == registeredHotkeys[id]) return;
            Win32.UnregisterHotKey(hotkeyWin.Handle, id);
            registeredHotkeys[id] = key.Id;
            if (key.IsNone) return;
            bool ok = Win32.RegisterHotKey(hotkeyWin.Handle, id, key.Mods | Win32.MOD_NOREPEAT, key.Vk);
            if (!ok && showError)
                tray.ShowBalloonTip(3000, "MiniAudio", key.Label + " could not be registered; another app may be using it.", ToolTipIcon.Warning);
        }

        // While a settings box takes a hotkey, the registered ones are off: Windows would keep their keys
        // away from the box and run their actions instead.
        void PauseHotkeys(bool pause)
        {
            if (pause == hotkeysPaused) return;
            hotkeysPaused = pause;
            if (!pause) { RegisterHotkeys(true); return; }
            foreach (int id in new[] { NextHotkeyId, ResetHotkeyId })
            {
                Win32.UnregisterHotKey(hotkeyWin.Handle, id);
                registeredHotkeys[id] = null;
            }
        }

        // ---- exit ----

        void ExitApp()
        {
            StopSoftwareVolume(); // apps get their full level back
            SystemEvents.SessionEnding -= OnSessionEnding;
            poll.Stop();
            debounce.Stop();
            resetTimer.Stop();
            Win32.UnregisterHotKey(hotkeyWin.Handle, NextHotkeyId);
            Win32.UnregisterHotKey(hotkeyWin.Handle, ResetHotkeyId);
            hotkeyWin.DestroyHandle();
            audio.Dispose();
            tray.Visible = false;
            tray.Dispose();
            flyout.Dispose();
            osd.Dispose();
            foreach (var ic in iconCache.Values) ic.Dispose();
            invoker.Dispose();
            ExitThread();
        }
    }

    // What the tray icon tells without a click: the default device, its volume, and whether software volume is on
    static class TrayLook
    {
        // Device glyph in the taskbar's text color, or in the accent color while software volume is on
        public static Bitmap Icon(string glyph, bool lightTaskbar, bool softwareVolume, int size)
        {
            Color color = softwareVolume ? Theme.AccentOn(lightTaskbar)
                : lightTaskbar ? Color.FromArgb(0x1A, 0x1A, 0x1A) : Color.White;
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            using (var f = Glyphs.Font(size * 0.82f))
            using (var b = new SolidBrush(color))
            using (var sf = new StringFormat())
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(glyph, f, b, new RectangleF(0, 0, size, size), sf);
            }
            return bmp;
        }

        // softwareOther: the device software volume is on for, when that is not the default device
        public static string Text(string device, float volume, bool muted, bool softwareVolume, string softwareOther)
        {
            if (device == null) return "MiniAudio — no output device";
            string text = device + (muted ? " — muted" : volume >= 0 ? " — " + (int)Math.Round(volume * 100) + "%" : "");
            if (softwareVolume) text += " · Software volume" + (softwareOther != null ? ": " + softwareOther : "");
            return text.Length > 63 ? text.Substring(0, 62) + "…" : text; // the text of a tray icon is limited to 63 characters
        }
    }

    // Shared by the tray app and the command line
    static class Switcher
    {
        public static bool Apply(AudioService audio, Config config, AudioDevice d)
        {
            if (!audio.SetDefault(d.Id, config.SwitchComms)) return false;
            if (d.Flow == EDataFlow.Render && config.MicFollow)
            {
                var mic = MatchingMic(audio, d);
                if (mic != null) audio.SetDefault(mic.Id, config.SwitchComms);
            }
            return true;
        }

        // Microphone of the same physical device: "Soundcore Motion B" → "Soundcore Motion B Hands-Free"
        public static AudioDevice MatchingMic(AudioService audio, AudioDevice output)
        {
            string name = output.InterfaceName;
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var c in audio.GetDevices(EDataFlow.Capture, DeviceState.Active))
            {
                string cn = c.InterfaceName ?? "";
                if (string.Equals(cn, name, StringComparison.OrdinalIgnoreCase)
                    || cn.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            return null;
        }
    }
}
