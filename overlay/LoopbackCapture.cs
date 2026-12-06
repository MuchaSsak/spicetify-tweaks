using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SubtitleOverlay;

/// <summary>
/// Captures the audio of ONE process tree (Spotify) via Windows process loopback
/// (Windows 10 2004+ / 11). Delivers 16 kHz mono 16-bit samples. Game and mic audio are not captured.
/// </summary>
sealed class LoopbackCapture : IDisposable
{
    public const int Rate = 16000;
    /// <summary>samples, count. Called on the capture thread.</summary>
    public event Action<short[], int>? Samples;
    public int ProcessId { get; }
    public string? Error { get; private set; }

    Thread? thread;
    volatile bool stop;

    public LoopbackCapture(int processId) => ProcessId = processId;

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "loopback" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Dispose() => stop = true;

    void Run()
    {
        IAudioClient? client = null;
        try
        {
            client = Activate(ProcessId);
            // ask Windows to convert to 16 kHz mono PCM for us
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, nChannels = 1, nSamplesPerSec = Rate, wBitsPerSample = 16,
                nBlockAlign = 2, nAvgBytesPerSec = Rate * 2, cbSize = 0,
            };
            IntPtr pFmt = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            Marshal.StructureToPtr(fmt, pFmt, false);
            const uint LOOPBACK = 0x00020000, AUTOCONVERTPCM = 0x80000000, SRC_DEFAULT_QUALITY = 0x08000000;
            Check(client.Initialize(0, LOOPBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY, 2_000_000, 0, pFmt, IntPtr.Zero));
            Marshal.FreeHGlobal(pFmt);

            var iid = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref iid, out var svc));
            var capture = (IAudioCaptureClient)svc;
            Check(client.Start());

            var buf = new short[Rate];
            while (!stop)
            {
                Thread.Sleep(20);
                while (capture.GetNextPacketSize(out uint packet) == 0 && packet > 0)
                {
                    Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _));
                    int n = (int)Math.Min(frames, (uint)buf.Length);
                    if ((flags & 0x2) != 0) Array.Clear(buf, 0, n); // AUDCLNT_BUFFERFLAGS_SILENT
                    else Marshal.Copy(data, buf, 0, n);
                    capture.ReleaseBuffer(frames);
                    Samples?.Invoke(buf, n);
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            if (client != null) Marshal.ReleaseComObject(client);
        }
    }

    static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    // ---------- activation (process loopback virtual device) ----------

    static IAudioClient Activate(int pid)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = PROCESS_LOOPBACK(1), TargetProcessId, Mode = INCLUDE_TREE(0) }
        IntPtr ap = Marshal.AllocHGlobal(12);
        Marshal.WriteInt32(ap, 0, 1);
        Marshal.WriteInt32(ap, 4, pid);
        Marshal.WriteInt32(ap, 8, 0);
        // PROPVARIANT { vt = VT_BLOB(65), blob { cbSize = 12, pBlobData = ap } }
        IntPtr pv = Marshal.AllocHGlobal(24);
        for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
        Marshal.WriteInt16(pv, 0, 65);
        Marshal.WriteInt32(pv, 8, 12);
        Marshal.WriteIntPtr(pv, 16, ap);
        try
        {
            var handler = new Completion();
            ActivateAudioInterfaceAsync("VAD\\Process_Loopback", typeof(IAudioClient).GUID, pv, handler, out var op);
            if (!handler.Done.WaitOne(5000)) throw new TimeoutException("audio activation timed out");
            op.GetActivateResult(out int hr, out object iface);
            Check(hr);
            return (IAudioClient)iface;
        }
        finally
        {
            Marshal.FreeHGlobal(pv);
            Marshal.FreeHGlobal(ap);
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new(false);
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) => Done.Set();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long def, out long min);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePos, out ulong qpcPos);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }
}
