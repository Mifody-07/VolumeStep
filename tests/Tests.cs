using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace VolumeStep
{
    static class Tests
    {
        sealed class Fake : IMixer
        {
            public bool Available = true;
            public readonly Dictionary<string, float> Parameters = new Dictionary<string, float>();
            public int Writes;
            public bool Connected() { return Available; }
            public bool Set(string name, float value)
            {
                if (!Available) return false;
                Parameters[name] = value;
                Writes++;
                return true;
            }
            public string Output() { return "UGREEN"; }
        }
        static void Expect(bool ok, string why)
        {
            if (!ok) throw new Exception(why);
        }
        static void Fades()
        {
            var fake = new Fake();
            var s = new Settings { Volume = 55 };
            var mix = new Mix(fake, s);
            Expect(mix.CheckConnection(), "mixer login");
            Func<float> gain = () => fake.Parameters["Bus[0].Gain"];
            Func<bool> mute = () => fake.Parameters["Bus[0].Mute"] == 1;
            int hardware = 100;
            Action<int> set = value => {
                Expect(gain() < -59.9f, "hardware changed before fade out");
                hardware = value;
            };
            Expect(Mix.Db(1) == -42 && Mix.Db(100) == 0, "gain endpoints");
            for (int i = 2; i <= 100; i++) Expect(Mix.Db(i) > Mix.Db(i-1), "non-monotonic curve");
            s.Volume = 0;
            for (int i = 0; i < 110; i++)
            {
                float prev = gain();
                bool again = mix.Advance(set);
                Expect(gain() <= prev && prev - gain() <= .701f, "fade jump");
                Expect(!mute() || gain() < -59.9f, "mute before fade");
                if (!again) break;
            }
            Expect(mute() && gain() == -60, "zero must mute");
            s.Volume = 78;
            for (int i=0; i<110 && mix.Advance(set); i++) { }
            Expect(!mute() && Math.Abs(gain()-Mix.Db(78))<.01, "restore volume");
            int n = fake.Writes;
            Expect(!mix.Advance(set) && fake.Writes==n, "idle bus write");
            mix.ChangeHardware(70);
            for (int i=0; i<200 && mix.Advance(set); i++) { }
            Expect(hardware==70 && Math.Abs(gain()-Mix.Db(78))<.01, "hardware recovery");
            fake.Available = false;
            s.Volume = 31;
            mix.Advance(set);
            Expect(!mix.Online && !mix.CheckConnection(), "server down");
            fake.Available = true;
            Expect(mix.CheckConnection() && Math.Abs(gain()-Mix.Db(31))<.01, "server back");
            Expect(mix.Restart() && !mix.Online, "engine restart");
            fake.Parameters.Clear();
            s.Mute = true;
            Expect(mix.CheckConnection() && mute() && gain()==-60 &&
                fake.Parameters["Bus[1].Gain"]==gain() && fake.Parameters["Bus[1].Mute"]==1, "restore both buses");
            Console.WriteLine("OK: gain, fades, hardware, mute, idle, mixer disconnect and restart");
        }

        static void Recovery()
        {
            var g = new OutputGuard();
            g.Schedule(0);
            Expect(!g.ShouldRestart(1000, null) && g.Delay(1010)==0, "restart on error");
            g.Schedule(2000);
            Expect(!g.ShouldRestart(3000, false) && !g.ShouldRestart(3200, true), "transient gap");
            g.Schedule(4000);
            Expect(!g.ShouldRestart(5000, false), "immediate restart");
            g.Cancel();
            Expect(!g.ShouldRestart(5200, false), "stale confirmation after unplug");
            g.Schedule(5300);
            Expect(!g.ShouldRestart(6300,false) && !g.ShouldRestart(6499,false) && g.ShouldRestart(6500,false), "confirm delay");
            g.Restarted(6500);
            Expect(!g.ShouldRestart(7500,false), "recursive restart");
            g.Schedule(7600);
            Expect(!g.ShouldRestart(8600,false) && !g.ShouldRestart(8800,false) && g.ShouldRestart(11500,false), "cooldown");
            Console.WriteLine("OK: recovery delay, cancel on unplug, error handling, cooldown");
        }

        static void State()
        {
            string name = Path.GetTempFileName();
            try
            {
                File.WriteAllText(name, "[state]\r\nvolume=42\r\nmute=1\r\n", System.Text.Encoding.Unicode);
                var s = Settings.Load(name);
                Expect(s.Hardware == 50 && s.Volume == 42 && s.Mute, "legacy state");
                s.Hardware = 70;
                s.Save(name);
                Expect(Settings.Load(name).Hardware == 70, "state roundtrip");
            }
            finally { File.Delete(name); }
            Console.WriteLine("OK: legacy INI and save");
        }

        // Read-only integration check on the configured PC. No hotkeys or mixer writes.
        static void Probe()
        {
            using (var window = new Form())
            using (var remote = new Remote())
            using (var audio = new CoreAudio(window.Handle))
            {
                for (int i=0; i<4; i++)
                {
                    audio.Refresh();
                    Application.DoEvents();
                    Expect(audio.Slider != null, "Voicemeeter Input unavailable");
                    Expect(!audio.NeedsRetry, "Core Audio subscription failed");
                    // Query the virtual endpoint as well so the session enumeration
                    // path is covered even when the Bluetooth device is unplugged.
                    audio.Slider.HasActiveSession(Process.GetCurrentProcess().Id);
                    Expect(remote.Connected(), "mixer not connected");
                    string output = remote.Output();
                    if (audio.Headphones == null)
                        Console.WriteLine("UGREEN offline: skipping MME session check");
                    else
                    {
                        Expect(output == audio.Headphones.Name, "Unexpected A1: " + output);
                        using (var mixer = Process.GetProcessesByName("voicemeeter")[0])
                            Expect(audio.Headphones.HasActiveSession(mixer.Id), "missing MME session");
                        Console.WriteLine("OK: MME session, headphones " + Math.Round(audio.Headphones.Level) + "%");
                    }
                    Console.WriteLine("OK: A1=" + output + ", slider " + Math.Round(audio.Slider.Level) + "% mute=" + audio.Slider.Muted);
                    if (i==1) audio.Dispose();
                    GC.Collect();
                }
            }
        }

        [STAThread] static int Main(string[] args)
        {
            try
            {
                Fades();
                Recovery();
                State();
                if (Array.IndexOf(args, "--probe") >= 0) Probe();
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
