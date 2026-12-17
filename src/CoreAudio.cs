using System;
using System.Runtime.InteropServices;

namespace VolumeStep
{
    // Windows calls these managed COM objects on audio service threads. Never
    // block, call Core Audio, or touch the mixer from a notification.
    [ComVisible(true), Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct PropertyKey { public Guid Format; public int Id; }

    [ComVisible(true), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDeviceCallback
    {
        [PreserveSig] int OnDeviceStateChanged(IntPtr id, int state);
        [PreserveSig] int OnDeviceAdded(IntPtr id);
        [PreserveSig] int OnDeviceRemoved(IntPtr id);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, IntPtr id);
        [PreserveSig] int OnPropertyValueChanged(IntPtr id, PropertyKey key);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Notifications : IVolumeCallback, IDeviceCallback
    {
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int msg, IntPtr w, IntPtr l);
        readonly IntPtr window;
        readonly int message;
        internal const int Devices = 0x8051, Slider = 0x8052, Headphones = 0x8053;
        internal Notifications(IntPtr window, int message) { this.window = window; this.message = message; }
        int Signal() { PostMessage(window, message, IntPtr.Zero, IntPtr.Zero); return 0; }
        public int OnNotify(IntPtr data) { return Signal(); }
        public int OnDeviceStateChanged(IntPtr id, int state) { return Signal(); }
        public int OnDeviceAdded(IntPtr id) { return Signal(); }
        public int OnDeviceRemoved(IntPtr id) { return Signal(); }
        public int OnDefaultDeviceChanged(int flow, int role, IntPtr id) { return 0; }
        public int OnPropertyValueChanged(IntPtr id, PropertyKey key) { return 0; }
    }

    // Order follows mmdeviceapi.h, endpointvolume.h and audiopolicy.h.
    // Unused slots are declared only to preserve the COM method indices.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void EnumAudioEndpoints(int flow, int state, out IDeviceList list);
        void SkipDefault(); void SkipGetDevice();
        void RegisterEndpointNotificationCallback(IDeviceCallback callback);
        void UnregisterEndpointNotificationCallback(IDeviceCallback callback);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceList { void GetCount(out int count); void Item(int index, out IDevice device); }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void OpenPropertyStore(int access, out IProperties props);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Value;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IProperties
    {
        void SkipCount(); void SkipAt();
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        void RegisterControlChangeNotify(IVolumeCallback sink);
        void UnregisterControlChangeNotify(IVolumeCallback sink);
        void SkipCount(); void SkipSetDb();
        void SetMasterVolumeLevelScalar(float value, IntPtr context);
        void SkipGetDb();
        void GetMasterVolumeLevelScalar(out float value);
        void SkipSetChannelDb(); void SkipSetChannel(); void SkipGetChannelDb(); void SkipGetChannel();
        void SetMute(int mute, IntPtr context);
        void GetMute(out int mute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessionManager
    {
        void SkipSession(); void SkipSimpleVolume();
        void GetSessionEnumerator(out ISessions list);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessionControl2
    {
        void GetState(out int state);
        void SkipGetName(); void SkipSetName(); void SkipGetIcon(); void SkipSetIcon();
        void SkipGetGroup(); void SkipSetGroup(); void SkipRegister(); void SkipUnregister();
        void SkipIdentifier(); void SkipInstance();
        void GetProcessId(out int pid);
    }

    sealed class Endpoint : IDisposable
    {
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
        public readonly string Name;
        readonly IDevice device;
        readonly IVolume volume;
        readonly Notifications callback;
        public readonly bool Watching;

        static T Activate<T>(IDevice device)
        {
            Guid id = typeof(T).GUID;
            object obj;
            device.Activate(ref id, 23, IntPtr.Zero, out obj);
            return (T)obj;
        }

        public static string FriendlyName(IDevice device)
        {
            IProperties properties;
            device.OpenPropertyStore(0, out properties);
            try
            {
                var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
                PropVariant value;
                properties.GetValue(ref key, out value);
                try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Value) : ""; }
                finally { PropVariantClear(ref value); }
            }
            finally { Marshal.ReleaseComObject(properties); }
        }

        public Endpoint(IDevice device, string name, Notifications callback)
        {
            Name = name;
            this.device = device;
            this.callback = callback;
            volume = Activate<IVolume>(device);
            try { volume.RegisterControlChangeNotify(callback); Watching = true; }
            catch (COMException e) { Log.Error(e); }
        }

        public double Level
        {
            get { float value; volume.GetMasterVolumeLevelScalar(out value); return value * 100.0; }
            set { volume.SetMasterVolumeLevelScalar((float)(value / 100), IntPtr.Zero); }
        }
        public bool Muted
        {
            get { int flag; volume.GetMute(out flag); return flag != 0; }
            set { volume.SetMute(value ? 1 : 0, IntPtr.Zero); }
        }

        public bool HasActiveSession(int pid)
        {
            var manager = Activate<ISessionManager>(device);
            ISessions sessions = null;
            try
            {
                manager.GetSessionEnumerator(out sessions);
                int count;
                sessions.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    object item;
                    sessions.GetSession(i, out item);
                    try
                    {
                        var session = (ISessionControl2)item;
                        int state, owner;
                        session.GetState(out state);
                        if (state != 1) continue;
                        session.GetProcessId(out owner);
                        if (owner == pid) return true;
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
                return false;
            }
            finally
            {
                if (sessions != null) Marshal.ReleaseComObject(sessions);
                Marshal.ReleaseComObject(manager);
            }
        }

        public void Dispose()
        {
            if (Watching)
                try { volume.UnregisterControlChangeNotify(callback); }
                catch (COMException e) { Log.Error(e); }
            Marshal.ReleaseComObject(volume);
            Marshal.ReleaseComObject(device);
        }
    }

    sealed class CoreAudio : IDisposable
    {
        const string Input = "Voicemeeter Input (VB-Audio Voicemeeter VAIO)";
        const string Headset = "UGREEN";
        readonly Notifications devices, slider, headphones;
        IDevices enumerator;
        bool subscribed;
        public Endpoint Slider { get; private set; }
        public Endpoint Headphones { get; private set; }
        public bool NeedsRetry { get { return !subscribed || Slider == null || !Slider.Watching ||
            (Headphones != null && !Headphones.Watching); } }

        public CoreAudio(IntPtr hwnd)
        {
            devices = new Notifications(hwnd, Notifications.Devices);
            slider = new Notifications(hwnd, Notifications.Slider);
            headphones = new Notifications(hwnd, Notifications.Headphones);
        }

        public void Refresh()
        {
            ClearEndpoints();
            if (enumerator == null)
                enumerator = (IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            if (!subscribed)
                try { enumerator.RegisterEndpointNotificationCallback(devices); subscribed = true; }
                catch (COMException e) { Log.Error(e); }
            IDeviceList list;
            enumerator.EnumAudioEndpoints(0, 1, out list);
            try
            {
                int count;
                list.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IDevice device;
                    list.Item(i, out device);
                    try
                    {
                        string name = Endpoint.FriendlyName(device);
                        if (Slider == null && String.Equals(name, Input, StringComparison.OrdinalIgnoreCase))
                            Slider = new Endpoint(device, name, slider);
                        else if (Headphones == null && (name == Headset ||
                            name.StartsWith(Headset + " (", StringComparison.OrdinalIgnoreCase)))
                            Headphones = new Endpoint(device, name, headphones);
                        else continue;
                        device = null; // endpoint owns the reference
                    }
                    catch (COMException e) { Log.Error(e); }
                    finally { if (device != null) Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(list); }
        }

        void ClearEndpoints()
        {
            if (Slider != null) Slider.Dispose();
            if (Headphones != null) Headphones.Dispose();
            Slider = Headphones = null;
        }

        public void Dispose()
        {
            ClearEndpoints();
            if (subscribed)
                try { enumerator.UnregisterEndpointNotificationCallback(devices); }
                catch (COMException e) { Log.Error(e); }
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            enumerator = null;
            subscribed = false;
        }
    }
}
