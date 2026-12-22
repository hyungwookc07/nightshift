using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TeamRadio56.Core.Touchpad;

namespace TeamRadio56.SimHub
{
    /// <summary>
    /// 버튼박스 슬라이더의 볼륨 — Windows Core Audio.
    /// "master" 는 기본 출력 장치(IAudioEndpointVolume), 그 밖의 이름은 그 프로세스의 오디오 세션(ISimpleAudioVolume) 전부.
    /// 앱별 볼륨은 Windows 볼륨 믹서의 앱 볼륨과 같은 값이다.
    /// </summary>
    internal sealed class WinVolume : ITouchVolume
    {
        private const string Master = "master";
        private static Guid _ctx = Guid.Empty;

        public bool Set(string target, int percent)
        {
            float v = Math.Max(0, Math.Min(100, percent)) / 100f;
            if (string.Equals(target, Master, StringComparison.OrdinalIgnoreCase))
            {
                return WithEndpoint(ep =>
                {
                    ep.SetMasterVolumeLevelScalar(v, ref _ctx);
                    if (v > 0) ep.SetMute(false, ref _ctx);
                    return true;
                }, false);
            }
            bool any = false;
            ForSessions(target, s =>
            {
                s.SetMasterVolume(v, ref _ctx);
                if (v > 0) s.SetMute(false, ref _ctx);
                any = true;
                return false;
            });
            return any;
        }

        public int Get(string target)
        {
            if (string.Equals(target, Master, StringComparison.OrdinalIgnoreCase))
            {
                return WithEndpoint(ep =>
                {
                    ep.GetMasterVolumeLevelScalar(out float lv);
                    ep.GetMute(out bool mute);
                    return mute ? 0 : Pct(lv);
                }, -1);
            }
            int found = -1;
            ForSessions(target, s =>
            {
                s.GetMasterVolume(out float lv);
                s.GetMute(out bool mute);
                found = mute ? 0 : Pct(lv);
                return true;   // 첫 세션 값이면 충분
            });
            return found;
        }

        private static int Pct(float v) { return (int)Math.Round(Math.Max(0f, Math.Min(1f, v)) * 100f); }

        private static IMMDevice DefaultDevice(out IMMDeviceEnumerator en)
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            Marshal.ThrowExceptionForHR(en.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out IMMDevice dev));
            return dev;
        }

        private static T WithEndpoint<T>(Func<IAudioEndpointVolume, T> f, T fail)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object o = null;
            try
            {
                dev = DefaultDevice(out en);
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                Marshal.ThrowExceptionForHR(dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out o));
                return f((IAudioEndpointVolume)o);
            }
            catch (Exception) { return fail; }
            finally { Release(o); Release(dev); Release(en); }
        }

        /// <summary>그 프로세스 이름의 세션마다 f. f 가 true 를 돌려주면 멈춘다.</summary>
        private static void ForSessions(string process, Func<ISimpleAudioVolume, bool> f)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object o = null;
            IAudioSessionEnumerator list = null;
            try
            {
                dev = DefaultDevice(out en);
                Guid iid = typeof(IAudioSessionManager2).GUID;
                Marshal.ThrowExceptionForHR(dev.Activate(ref iid, 23, IntPtr.Zero, out o));
                Marshal.ThrowExceptionForHR(((IAudioSessionManager2)o).GetSessionEnumerator(out list));
                list.GetCount(out int n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 s = null;
                    try
                    {
                        if (list.GetSession(i, out s) != 0 || s == null)
                            continue;
                        if (s.GetProcessId(out uint pid) != 0 || pid == 0)
                            continue;
                        if (!string.Equals(ProcessName(pid), process, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (f((ISimpleAudioVolume)s))
                            return;
                    }
                    catch (Exception) { }
                    finally { Release(s); }
                }
            }
            catch (Exception) { }
            finally { Release(list); Release(o); Release(dev); Release(en); }
        }

        private static string ProcessName(uint pid)
        {
            try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; }
            catch (Exception) { return null; }
        }

        private static void Release(object o)
        {
            if (o != null && Marshal.IsComObject(o))
                Marshal.ReleaseComObject(o);
        }

        // ---------------------------------------------------------------- COM ----
        // 부르지 않는 메서드도 vtable 순서를 지키려고 자리만 둔다.

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                                       [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator list);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr name, ref Guid ctx);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, ref Guid ctx);
            [PreserveSig] int GetGroupingParam(out Guid param);
            [PreserveSig] int SetGroupingParam(ref Guid param, ref Guid ctx);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out uint pid);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }
    }
}
