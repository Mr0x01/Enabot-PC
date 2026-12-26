using System.Runtime.InteropServices;
using System.Text;

namespace Enabot.Tutk;

internal sealed class TutkAudioNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReceiveCall(int index, [Out] byte[] data, int size, [Out] byte[] info, int infoSize, [Out] uint[] number);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SendCall(int index, byte[] data, int size, byte[] info, int infoSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int StartCall(nint input, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StopCall(int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ExitCall(int sid, byte channel);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int TokenAuth(nint identity, nint token, uint capacity);
    private readonly ReceiveCall _receive;
    private readonly SendCall _send;
    private readonly StartCall _start;
    private readonly StopCall _stop;
    private readonly ExitCall _exit;

    public TutkAudioNative(nint handle)
    {
        T Get<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
        _receive = Get<ReceiveCall>("avRecvAudioData");
        _send = Get<SendCall>("avSendAudioData");
        _start = Get<StartCall>("avServStartEx");
        _stop = Get<StopCall>("avServStop");
        _exit = Get<ExitCall>("avServExit");
    }
    public int Receive(int index, byte[] data, byte[] info, uint[] number) => _receive(index, data, data.Length, info, info.Length, number);
    public int Send(int index, byte[] data, byte[] info) => _send(index, data, data.Length, info, info.Length);
    public void Stop(int index) => _stop(index);
    public void Exit(int sid) => _exit(sid, 2);

    public static TokenAuth CreateTokenAuth(string token, Action? onInvocation = null)
    {
        var bytes = Encoding.UTF8.GetBytes(token + "\0");
        return (_, destination, capacity) =>
        {
            try
            {
                onInvocation?.Invoke();
                if (destination == 0 || capacity < bytes.Length || capacity > 4096) return -1;
                Marshal.Copy(bytes, 0, destination, bytes.Length);
                return 0;
            }
            catch { return -1; } // Never unwind managed exceptions into SDK.
        };
    }

    public int Start(int sid, TokenAuth auth) => Start(sid, auth, _start);

    internal static int Start(int sid, TokenAuth auth, StartCall start)
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Audio AVServStartEx ABI requires x64.");
        var input = Marshal.AllocHGlobal(112);
        var output = Marshal.AllocHGlobal(272);
        try
        {
            Marshal.Copy(new byte[112], 0, input, 112);
            Marshal.Copy(new byte[272], 0, output, 272);
            Marshal.WriteInt32(input, 0, 112);
            Marshal.WriteInt32(input, 4, sid);
            Marshal.WriteInt32(input, 8, 2);
            Marshal.WriteInt32(input, 12, 10);
            Marshal.WriteInt32(input, 20, 1); // resend
            // Verified through AVAPIsT's named authentication bridges:
            // offset 32 = password_auth, offset 40 = token_auth (both 3 args).
            // security_mode=0 as APK; the device requests AV_AUTH_TOKEN=1.
            Marshal.WriteIntPtr(input, 40, Marshal.GetFunctionPointerForDelegate(auth));
            Marshal.WriteInt32(output, 272);
            return start(input, output);
        }
        finally { GC.KeepAlive(auth); Marshal.FreeHGlobal(output); Marshal.FreeHGlobal(input); }
    }
}

internal sealed partial class TutkNativeApi
{
    private TutkAudioNative? _audioNative;
    public TutkAudioNative AudioNative => _audioNative ??= new TutkAudioNative(_avHandle);
}
