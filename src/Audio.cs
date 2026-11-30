using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Dict = System.Collections.Generic.Dictionary<string, object>;

namespace TabDash
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class DeviceEnumeratorClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterNotify(); void UnregisterNotify(); void GetChannelCount(); void SetLevel();
        void SetScalar(float level, IntPtr context);
        void GetLevel();
        void GetScalar(out float level);
        void SetChannelLevel(); void SetChannelScalar(); void GetChannelLevel(); void GetChannelScalar();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(); void GetSimpleAudioVolume();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
        void GetGroupingParam(); void SetGroupingParam(); void Register(); void Unregister();
        void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out int pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, IntPtr context);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    class Channel
    {
        public string Name; public int Level; public bool Muted, Playing;
    }

    static class Audio
    {
        static object Activate(int flow, Type type)
        {
            var enumerator = (IMMDeviceEnumerator)new DeviceEnumeratorClass();
            IMMDevice device = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(flow, 0, out device);
                Guid iid = type.GUID;
                object result;
                device.Activate(ref iid, 23, IntPtr.Zero, out result);
                return result;
            }
            finally { Release(device); Release(enumerator); }
        }

        static void Release(object o)
        {
            if (o != null) Marshal.ReleaseComObject(o);
        }

        static Channel Endpoint(int flow, int step, bool toggle)
        {
            var v = (IAudioEndpointVolume)Activate(flow, typeof(IAudioEndpointVolume));
            try
            {
                float level; bool muted;
                v.GetScalar(out level);
                v.GetMute(out muted);
                if (step != 0)
                {
                    v.SetScalar(Math.Min(Math.Max((int)Math.Round(level * 100) + step, 0), 100) / 100f, IntPtr.Zero);
                    v.GetScalar(out level);
                }
                if (toggle) { v.SetMute(!muted, IntPtr.Zero); v.GetMute(out muted); }
                return new Channel { Name = "Master", Level = (int)Math.Round(level * 100), Muted = muted, Playing = true };
            }
            finally { Release(v); }
        }

        public static Channel Master(int step, bool toggle) { return Endpoint(0, step, toggle); }

        // Is the default microphone muted? Optionally flip it first. Null if there is none.
        public static bool? Mic(bool toggle)
        {
            try { return Endpoint(1, 0, toggle).Muted; }
            catch (Exception) { return null; }
        }

        static string AppName(int pid)
        {
            if (pid == 0) return "System sounds";
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    var n = p.ProcessName;
                    return n == "msedge" ? "Edge" : n == "FortniteClient-Win64-Shipping" ? "Fortnite"
                         : n == "chrome" ? "Chrome" : n;
                }
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        // Every app with an audio session. Changes apply to all sessions of `target`.
        public static List<Channel> Sessions(string target, int step, bool toggle)
        {
            var manager = (IAudioSessionManager2)Activate(0, typeof(IAudioSessionManager2));
            IAudioSessionEnumerator list = null;
            var found = new Dictionary<string, Channel>();
            try
            {
                manager.GetSessionEnumerator(out list);
                int count;
                list.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    object session = null;
                    try
                    {
                        list.GetSession(i, out session);
                        var control = (IAudioSessionControl2)session;
                        int state, pid;
                        control.GetState(out state);
                        if (state == 2) continue; // expired
                        control.GetProcessId(out pid);
                        var name = AppName(pid);
                        if (name == null) continue;
                        var v = (ISimpleAudioVolume)session;
                        float level; bool muted;
                        v.GetMasterVolume(out level);
                        v.GetMute(out muted);
                        if (name == target && step != 0)
                        {
                            v.SetMasterVolume(Math.Min(Math.Max((int)Math.Round(level * 100) + step, 0), 100) / 100f, IntPtr.Zero);
                            v.GetMasterVolume(out level);
                        }
                        if (name == target && toggle) { v.SetMute(!muted, IntPtr.Zero); v.GetMute(out muted); }
                        bool playing = state == 1 || (found.ContainsKey(name) && found[name].Playing);
                        found[name] = new Channel { Name = name, Level = (int)Math.Round(level * 100), Muted = muted, Playing = playing };
                    }
                    catch (COMException) { } // the app closed while we were looking at it
                    finally { Release(session); }
                }
            }
            finally { Release(list); Release(manager); }
            // stable order, so a button never jumps away from under your finger
            return found.Values.OrderBy(c => c.Name == "System sounds")
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
