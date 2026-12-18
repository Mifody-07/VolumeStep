using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VolumeStep
{
    enum MixerStatus { Offline, Ready, ClientError }

    interface IMixer
    {
        MixerStatus Synchronize();
        bool TryGetGain(out float gain);
        bool Set(string parameter, float value);
        string Output();
    }

    // Voicemeeter Standard x64. All calls including Login/Logout belong to
    // the same WinForms thread. Login = 1 is valid even without the server.
    sealed class Remote : IMixer, IDisposable
    {
        const string Dll = @"C:\Program Files (x86)\VB\Voicemeeter\VoicemeeterRemote64.dll";
        [DllImport(Dll)] static extern int VBVMR_Login();
        [DllImport(Dll)] static extern int VBVMR_Logout();
        [DllImport(Dll)] static extern int VBVMR_GetVoicemeeterType(out int type);
        [DllImport(Dll)] static extern int VBVMR_IsParametersDirty();
        [DllImport(Dll, ExactSpelling = true)]
        static extern int VBVMR_GetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, out float value);
        [DllImport(Dll, ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern int VBVMR_GetParameterStringW([MarshalAs(UnmanagedType.LPStr)] string name, [Out] StringBuilder value);
        [DllImport(Dll, ExactSpelling = true)]
        static extern int VBVMR_SetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, float value);
        readonly int owner = Thread.CurrentThread.ManagedThreadId;
        bool loggedIn;

        public Remote()
        {
            int result = VBVMR_Login();
            if (result < 0) throw new InvalidOperationException("Voicemeeter Login: " + result);
            loggedIn = true;
        }

        void CheckThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != owner || !loggedIn)
                throw new InvalidOperationException("Неверный поток или закрытый сеанс Voicemeeter.");
        }

        public MixerStatus Synchronize()
        {
            CheckThread();
            // A running process and a valid mixer type do not mean the Remote
            // client's parameter channel is ready. Pump it before restoring
            // the buses, even if the first write after Login failed.
            int code = VBVMR_IsParametersDirty();
            if (code == -2) return MixerStatus.Offline;
            if (code < 0) return MixerStatus.ClientError;
            int type;
            code = VBVMR_GetVoicemeeterType(out type);
            if (code == -2 || (code == 0 && type == 0)) return MixerStatus.Offline;
            return code == 0 && type > 0 ? MixerStatus.Ready : MixerStatus.ClientError;
        }

        public bool TryGetGain(out float gain)
        {
            CheckThread();
            return VBVMR_GetParameterFloat("Bus[0].Gain", out gain) == 0 &&
                gain >= -60 && gain <= 12;
        }

        public string Output()
        {
            CheckThread();
            if (VBVMR_IsParametersDirty() < 0) return null;
            var name = new StringBuilder(1024);
            return VBVMR_GetParameterStringW("Bus[0].Device.name", name) == 0 ? name.ToString() : null;
        }

        public bool Set(string parameter, float value)
        {
            CheckThread();
            int code = VBVMR_SetParameterFloat(parameter, value);
            if (code != 0) Log.Write(parameter + ": " + code);
            return code == 0;
        }

        public void Dispose()
        {
            if (!loggedIn) return;
            CheckThread();
            VBVMR_Logout();
            loggedIn = false;
        }
    }

    // Advance one fade step at a time. No writes when the mix is stable.
    sealed class Mix
    {
        const float Floor = -60, Step = .7f;
        readonly IMixer remote;
        readonly Settings settings;
        float gain;
        bool muted;
        int failedRestores;
        public bool NeedsNewSession { get { return failedRestores >= 5; } }
        public bool NeedsFade { get { return ChangingHardware || Math.Abs(Target - gain) > .01f; } }
        public bool Online { get; private set; }
        public bool ChangingHardware { get; private set; }
        public int Hardware { get; private set; }

        public Mix(IMixer remote, Settings settings)
        {
            this.remote = remote;
            this.settings = settings;
            Hardware = settings.Hardware;
        }

        public static float Db(int volume)
        {
            return volume <= 0 ? Floor : -42f * (100 - volume) / 99;
        }

        bool WantMute { get { return settings.Mute || settings.Volume == 0; } }
        float Target { get { return WantMute || ChangingHardware ? Floor : Db(settings.Volume); } }

        bool Write(string parameter, float value)
        {
            if (remote.Set("Bus[0]." + parameter, value) && remote.Set("Bus[1]." + parameter, value))
                return true;
            Online = false;
            return false;
        }

        public bool CheckConnection()
        {
            MixerStatus status = remote.Synchronize();
            if (status == MixerStatus.Offline) { Invalidate(); return false; }
            if (status == MixerStatus.ClientError)
            {
                Online = false;
                failedRestores++;
                return false;
            }
            if (!Online)
            {
                // A stale slider can be much louder than the actual output.
                // Attenuate immediately, but fade back up from the live gain.
                float current;
                if (!remote.TryGetGain(out current)) { failedRestores++; return false; }
                gain = Math.Min(current, Target);
                muted = WantMute;
                Online = Write("Gain", gain) && Write("Mute", muted ? 1 : 0);
                failedRestores = Online ? 0 : failedRestores + 1;
            }
            return Online;
        }

        public void Invalidate() { Online = false; failedRestores = 0; }

        public bool Restart()
        {
            if (!Online || !remote.Set("Command.Restart", 1)) return false;
            Online = false;
            return true;
        }

        public void ChangeHardware(int target)
        {
            if (target < 6 || target > 100) throw new ArgumentOutOfRangeException("target");
            settings.Hardware = target;
            ChangingHardware = target != Hardware;
        }

        public bool Advance(Action<int> setHeadphones)
        {
            if (!Online) return false;
            if (!WantMute && muted)
            {
                if (!Write("Mute", 0)) return false;
                muted = false;
            }
            float diff = Target - gain;
            if (Math.Abs(diff) > .01f)
            {
                float next = gain + Math.Max(-Step, Math.Min(Step, diff));
                if (!Write("Gain", next)) return false;
                gain = next;
                return true;
            }
            if (ChangingHardware)
            {
                setHeadphones(settings.Hardware);
                Hardware = settings.Hardware;
                ChangingHardware = false;
                return true;
            }
            if (WantMute && !muted && Write("Mute", 1)) muted = true;
            return false;
        }
    }
}
