using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VolumeStep
{
    // Output checks are armed only by startup, device changes, resume or a
    // mixer reconnect. A failed read must never be treated as a missing session.
    sealed class OutputGuard
    {
        enum Stage { Idle, First, Confirm, Verify }
        Stage stage;
        long deadline, lastRestart = -5000;
        public void Schedule(long now) { stage = Stage.First; deadline = now + 1000; }
        public void Cancel() { stage = Stage.Idle; }
        public void Restarted(long now)
        {
            lastRestart = now;
            stage = Stage.Verify;
            deadline = now + 1000;
        }
        public int Delay(long now)
        {
            return stage == Stage.Idle ? 0 : (int)Math.Max(1, deadline - now);
        }
        public bool ShouldRestart(long now, bool? active)
        {
            if (stage == Stage.Idle || now < deadline) return false;
            if (active != false || stage == Stage.Verify) { Cancel(); return false; }
            if (stage == Stage.First)
            {
                stage = Stage.Confirm;
                deadline = Math.Max(now + 200, lastRestart + 5000);
                return false;
            }
            Cancel();
            return true;
        }
    }

    sealed class Controller : IDisposable
    {
        readonly CoreAudio audio;
        readonly IMixer remote;
        readonly Mix mix;
        readonly Settings settings;
        readonly Action display;
        readonly Action<string> status;
        readonly Action recoverClient;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly OutputGuard guard = new OutputGuard();
        readonly Timer health = new Timer { Interval = 1500 };
        readonly Timer fade = new Timer { Interval = 15 };
        readonly Timer refresh = new Timer(), output = new Timer(), retryHardware = new Timer(), save = new Timer();
        bool refreshNeeded, preferLive, dirty, restarting, disposed;
        long holdUntil, lastHardwareWrite = -1000;
        int mixerPid;

        public Controller(IntPtr window, IMixer remote, Settings settings, Action display,
            Action<string> status, Action recoverClient)
        {
            audio = new CoreAudio(window);
            this.remote = remote;
            this.settings = settings;
            this.display = display;
            this.status = status;
            this.recoverClient = recoverClient;
            mix = new Mix(remote, settings);
            health.Tick += delegate { Run(Health); };
            fade.Tick += delegate { Run(delegate { fade.Enabled = mix.Advance(SetHardware); }); };
            Bind(refresh, Refresh);
            Bind(output, CheckOutput);
            Bind(retryHardware, ReadHeadphones);
            Bind(save, Save);
        }

        public bool ChangingHardware { get { return mix.ChangingHardware; } }
        long Now { get { return clock.ElapsedMilliseconds; } }
        void Bind(Timer timer, Action action)
        {
            timer.Tick += delegate { timer.Stop(); Run(action); };
        }
        static void Schedule(Timer timer, int delay)
        {
            timer.Stop();
            if (delay <= 0) return;
            timer.Interval = delay;
            timer.Start();
        }

        void Run(Action action)
        {
            if (disposed) return;
            try { action(); }
            catch (COMException e)
            {
                Log.Error(e);
                fade.Stop();
                audio.Dispose();
                refreshNeeded = true;
                mix.Invalidate();
                guard.Cancel();
                status("Ожидание аудиоустройств");
            }
        }

        public void Start(bool useLive)
        {
            preferLive = useLive;
            Run(Refresh);
            health.Start();
        }

        public void Notify(int message)
        {
            if (disposed) return;
            switch (message)
            {
                case Notifications.Devices: Schedule(refresh, 80); break;
                case Notifications.Slider: Run(ReadSlider); break;
                case Notifications.Headphones: Run(ReadHeadphones); break;
            }
        }

        public void Resume()
        {
            Log.Write("Resume");
            guard.Cancel();
            restarting = false;
            holdUntil = 0;
            output.Stop();
            fade.Stop();
            mix.Invalidate();
            audio.Dispose();
            Schedule(refresh, 150);
        }

        void Refresh()
        {
            bool hadSlider = audio.Slider != null;
            bool hadHeadphones = audio.Headphones != null;
            audio.Refresh();
            refreshNeeded = false;
            if (audio.Slider != null)
            {
                if (preferLive || hadSlider) ReadSlider();
                else WriteSlider();
            }
            preferLive = false;
            if (hadHeadphones != (audio.Headphones != null))
                Log.Write(audio.Headphones == null ? "Headphones offline" : "Headphones: " + audio.Headphones.Name);
            Connect();
            if (mix.Online && !mix.ChangingHardware) SetHardware(mix.Hardware);
            if (!hadHeadphones && audio.Headphones != null && mix.Online) ScheduleOutput();
            if (audio.Headphones == null) guard.Cancel();
        }

        static int MixerPid()
        {
            var processes = Process.GetProcessesByName("voicemeeter");
            try { return processes.Length == 1 ? processes[0].Id : 0; }
            finally { foreach (var p in processes) p.Dispose(); }
        }

        void Health()
        {
            if (refreshNeeded || audio.NeedsRetry) Refresh();
            else Connect();
            if (mix.NeedsNewSession) recoverClient();
        }

        void Connect()
        {
            if (Now < holdUntil) return;
            int pid = MixerPid();
            if (pid != mixerPid) { mix.Invalidate(); mixerPid = pid; }
            bool online = mix.Online;
            if (pid == 0 || !mix.CheckConnection())
            {
                fade.Stop();
                guard.Cancel();
                status("Ожидание Voicemeeter");
                return;
            }
            if (!online)
            {
                Log.Write("Mixer connected, PID " + pid);
                if (mix.NeedsFade) fade.Start();
                if (!mix.ChangingHardware) SetHardware(mix.Hardware);
                if (!restarting) ScheduleOutput();
                status("Громкость через Voicemeeter");
            }
            if (audio.Headphones == null) status("Ожидание UGREEN");
        }

        void ScheduleOutput()
        {
            if (restarting || audio.Headphones == null) return;
            guard.Schedule(Now);
            Schedule(output, guard.Delay(Now));
        }

        void CheckOutput()
        {
            if (guard.Delay(Now) > 1) { Schedule(output, guard.Delay(Now)); return; }
            if (restarting)
            {
                holdUntil = 0;
                try { Connect(); }
                finally { restarting = false; }
            }
            bool? active = null;
            if (mix.Online && audio.Headphones != null && mixerPid != 0 && MixerPid() == mixerPid &&
                String.Equals(remote.Output(), audio.Headphones.Name, StringComparison.OrdinalIgnoreCase))
                active = audio.Headphones.HasActiveSession(mixerPid);
            if (active.HasValue)
                status(active.Value ? "Громкость через Voicemeeter" : "Проверьте выход A1 в Voicemeeter");
            if (guard.ShouldRestart(Now, active)) Restart();
            else Schedule(output, guard.Delay(Now));
        }

        public void Restart()
        {
            if (restarting || !mix.Restart()) return;
            Log.Write("Restart audio engine");
            fade.Stop();
            restarting = true;
            holdUntil = Now + 1000;
            guard.Restarted(Now);
            Schedule(output, 1000);
        }

        void ReadSlider()
        {
            if (audio.Slider == null) return;
            int level = (int)Math.Round(audio.Slider.Level);
            bool mute = audio.Slider.Muted;
            if (settings.Volume == level && settings.Mute == mute) return;
            settings.Volume = level;
            settings.Mute = mute;
            Changed();
        }
        void WriteSlider()
        {
            if (audio.Slider == null) return;
            if (Math.Abs(audio.Slider.Level - settings.Volume) > .5) audio.Slider.Level = settings.Volume;
            if (audio.Slider.Muted != settings.Mute) audio.Slider.Muted = settings.Mute;
        }
        public void Key(int delta)
        {
            Run(delegate {
                ReadSlider();
                settings.Volume = Math.Max(0, Math.Min(100, settings.Volume + delta));
                settings.Mute = false;
                Changed();
                WriteSlider();
                if (mix.Online && !mix.ChangingHardware) SetHardware(mix.Hardware);
                display();
            });
        }
        void SetHardware(int value)
        {
            if (audio.Headphones == null || Math.Abs(audio.Headphones.Level - value) < .6) return;
            lastHardwareWrite = Now;
            audio.Headphones.Level = value;
        }
        void ReadHeadphones()
        {
            if (audio.Headphones == null || mix.ChangingHardware || !mix.Online) return;
            double delta = audio.Headphones.Level - mix.Hardware;
            if (Math.Abs(delta) < .6) { lastHardwareWrite = -1000; retryHardware.Stop(); return; }
            if (Now - lastHardwareWrite < 700) { Schedule(retryHardware, 700); return; }
            if (Math.Abs(delta) <= 12) Key(Math.Sign(delta));
            else SetHardware(mix.Hardware);
        }

        public void ChangeHardware(int target)
        {
            if (target == settings.Hardware) return;
            mix.ChangeHardware(target);
            Changed();
        }
        void Changed()
        {
            dirty = true;
            Schedule(save, 500);
            if (mix.Online) fade.Start();
        }
        void Save()
        {
            if (!dirty) return;
            try { settings.Save(Settings.StateFile); dirty = false; }
            catch (Exception e) { Log.Error(e); status("Ошибка сохранения state.ini"); }
        }
        public void Dispose()
        {
            disposed = true;
            foreach (var timer in new[] { health, fade, refresh, output, retryHardware, save }) timer.Dispose();
            Save();
            audio.Dispose();
        }
    }
}
