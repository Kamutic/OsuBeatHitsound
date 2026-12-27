using System.Runtime.InteropServices;

namespace OsuBeatHitsound.Audio;

internal static class WasapiInterop
{
    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    public static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    public const int ERender = 0;
    public const int EConsole = 0;
    public const uint ClsCtxAll = 23;
    public const int AudclntSharemodeShared = 0;
    public const uint AudclntStreamflagsEventcallback = 0x00040000;
    public const uint WaitObject0 = 0;
    public const uint Infinite = 0xFFFFFFFF;

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint numFramesRequested, out IntPtr ppData);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    public enum SampleFormat
    {
        Unknown,
        IeeeFloat32,
        Pcm16,
        Pcm32
    }

    public readonly record struct MixFormatInfo(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int BlockAlign,
        SampleFormat Format);

    public static MixFormatInfo ParseMixFormat(IntPtr pFormat)
    {
        ushort formatTag = (ushort)Marshal.ReadInt16(pFormat, 0);
        ushort channels = (ushort)Marshal.ReadInt16(pFormat, 2);
        int sampleRate = Marshal.ReadInt32(pFormat, 4);
        ushort blockAlign = (ushort)Marshal.ReadInt16(pFormat, 12);
        ushort bitsPerSample = (ushort)Marshal.ReadInt16(pFormat, 14);

        SampleFormat fmt = SampleFormat.Unknown;
        if (formatTag == 3 && bitsPerSample == 32)
        {
            fmt = SampleFormat.IeeeFloat32;
        }
        else if (formatTag == 1 && bitsPerSample == 16)
        {
            fmt = SampleFormat.Pcm16;
        }
        else if (formatTag == 1 && bitsPerSample == 32)
        {
            fmt = SampleFormat.Pcm32;
        }
        else if (formatTag == 0xFFFE)
        {
            ushort cbSize = (ushort)Marshal.ReadInt16(pFormat, 16);
            if (cbSize >= 22)
            {
                var guidBytes = new byte[16];
                Marshal.Copy(IntPtr.Add(pFormat, 24), guidBytes, 0, 16);
                var subFormat = new Guid(guidBytes);
                if (subFormat == KsDataFormatSubtypeIeeeFloat && bitsPerSample == 32)
                    fmt = SampleFormat.IeeeFloat32;
                else if (subFormat == KsDataFormatSubtypePcm && bitsPerSample == 16)
                    fmt = SampleFormat.Pcm16;
                else if (subFormat == KsDataFormatSubtypePcm && bitsPerSample == 32)
                    fmt = SampleFormat.Pcm32;
            }
        }

        return new MixFormatInfo(sampleRate, channels, bitsPerSample, blockAlign, fmt);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
