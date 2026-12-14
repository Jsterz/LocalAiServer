using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace LocalAiServer.Services;

/// <summary>
/// Default audio output control via Core Audio (IMMDeviceEnumerator /
/// IAudioEndpointVolume COM interop, no external dependency). All calls run on a
/// short-lived STA thread; every failure is reported as an error string, never thrown,
/// so the model can fall back to other tools.
/// </summary>
public static class AudioControl
{
    public sealed record VolumeState(bool Success, double Percent, bool Muted, string Device, string Error);

    public static VolumeState GetVolume() => Run(() => WithEndpoint((endpoint, device) =>
    {
        endpoint.GetMasterVolumeLevelScalar(out var level);
        endpoint.GetMute(out var muted);
        return new VolumeState(true, Math.Round(level * 100), muted, device, "");
    }));

    public static VolumeState SetVolumePercent(double percent)
    {
        if (double.IsNaN(percent)) return Failure("percent must be a number.");
        var clamped = Math.Clamp(percent, 0, 100);
        return Run(() => WithEndpoint((endpoint, device) =>
        {
            endpoint.SetMasterVolumeLevelScalar((float)(clamped / 100.0), Guid.Empty);
            endpoint.GetMasterVolumeLevelScalar(out var level);
            endpoint.GetMute(out var muted);
            return new VolumeState(true, Math.Round(level * 100), muted, device, "");
        }));
    }

    public static VolumeState SetMuted(bool muted) => Run(() => WithEndpoint((endpoint, device) =>
    {
        endpoint.SetMute(muted, Guid.Empty);
        endpoint.GetMasterVolumeLevelScalar(out var level);
        endpoint.GetMute(out var nowMuted);
        return new VolumeState(true, Math.Round(level * 100), nowMuted, device, "");
    }));

    private static VolumeState Failure(string error) => new(false, 0, false, "", error);

    private static VolumeState WithEndpoint(Func<IAudioEndpointVolume, string, VolumeState> action)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var device);
        if (device is null) return Failure("no default audio output device was found.");

        var deviceName = FriendlyName(device);
        var iid = typeof(IAudioEndpointVolume).GUID;
        device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var raw);
        if (raw is not IAudioEndpointVolume endpoint)
        {
            return Failure("the audio endpoint volume interface was unavailable.");
        }

        return action(endpoint, deviceName);
    }

    private const int ClsCtxAll = 23; // CLSCTX_ALL

    private static string FriendlyName(IMMDevice device)
    {
        try
        {
            device.OpenPropertyStore(0, out var store); // STGM_READ
            if (store is null) return "Default audio output";
            var key = new PropertyKey(FriendlyNameFmtId, 14); // PKEY_Device_FriendlyName
            store.GetValue(ref key, out var value);
            var name = value.StringValue;
            value.Clear();
            return string.IsNullOrWhiteSpace(name) ? "Default audio output" : name;
        }
        catch
        {
            return "Default audio output";
        }
    }

    private static readonly Guid FriendlyNameFmtId = new("B3F8FA53-0004-438E-9003-51AEFC6B862C");

    private static VolumeState Run(Func<VolumeState> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            try { return action(); }
            catch (Exception ex) { return Failure(ex.Message); }
        }

        VolumeState? result = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { result = Failure(ex.Message); }
        })
        {
            IsBackground = true,
            Name = "AudioControl"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
        {
            return Failure("audio control timed out.");
        }
        return result ?? Failure("audio control failed.");
    }

    // ---- COM interop -------------------------------------------------------

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(EDataFlow dataFlow, int deviceState, out IntPtr devices);

        void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? deviceInterface);

        void OpenPropertyStore(int access, out IPropertyStore store);

        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        void GetState(out int state);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDB6BA6CFAA3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out int count);

        void GetAt(int index, out PropertyKey key);

        void GetValue(ref PropertyKey key, out PropVariant value);

        void SetValue(ref PropertyKey key, ref PropVariant value);

        void Commit();
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notifyCallback);

        void UnregisterControlChangeNotify(IntPtr notifyCallback);

        void GetChannelCount(out uint channelCount);

        void SetMasterVolumeLevel(float levelDb, Guid eventContext);

        void SetMasterVolumeLevelScalar(float level, Guid eventContext);

        void GetMasterVolumeLevel(out float levelDb);

        void GetMasterVolumeLevelScalar(out float level);

        void SetChannelVolumeLevel(uint channel, float levelDb, Guid eventContext);

        void SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);

        void GetChannelVolumeLevel(uint channel, out float levelDb);

        void GetChannelVolumeLevelScalar(uint channel, out float level);

        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, Guid eventContext);

        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;

        public PropertyKey(Guid formatId, uint propertyId)
        {
            FormatId = formatId;
            PropertyId = propertyId;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public IntPtr PointerValue;
        // PROPVARIANT is 24 bytes on x64 (8-byte header + 16-byte union); the reserved
        // field keeps the marshaled size correct so native code cannot overrun it.
        [FieldOffset(16)] public IntPtr Reserved;

        public string? StringValue =>
            VarType == 31 /* VT_LPWSTR */ && PointerValue != IntPtr.Zero
                ? Marshal.PtrToStringUni(PointerValue)
                : null;

        public void Clear()
        {
            if (VarType != 0 && PointerValue != IntPtr.Zero)
            {
                try { PropVariantClear(ref this); } catch { /* best effort */ }
            }
            VarType = 0;
            PointerValue = IntPtr.Zero;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant propVariant);
}
