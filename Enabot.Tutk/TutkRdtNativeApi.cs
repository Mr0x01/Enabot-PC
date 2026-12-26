using System.Runtime.InteropServices;

namespace Enabot.Tutk;

internal sealed class TutkRdtNativeApi : ITutkRdtTransport, IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NoArgs();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateCall(int sid, uint timeoutMs, byte channel);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IndexCall(int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteCall(int index, [In] byte[] buffer, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadCall(int index, [Out] byte[] buffer, int size, uint timeoutMs);

    private readonly nint _handle;
    private readonly NoArgs _deinitialize;
    private readonly CreateCall _create;
    private readonly IndexCall _abort, _destroy, _flush;
    private readonly ReadCall _read;
    private readonly WriteCall _write;
    private readonly bool _ownsInitialization;
    private bool _disposed;

    public TutkRdtNativeApi(string directory, Action<string, Dictionary<string, object?>> log)
    {
        var root = string.IsNullOrWhiteSpace(directory) ? NativeDependencies.DirectoryPath : Path.GetFullPath(directory);
        var path = Path.Combine(root, "RDTAPIs.dll");
        if (!File.Exists(path)) path = Path.Combine(root, "RDTAPIsT.dll");
        try
        {
            _handle = NativeDependencies.Load(path);
            var initialize = Resolve<NoArgs>("RDT_Initialize");
            _deinitialize = Resolve<NoArgs>("RDT_DeInitialize");
            _create = Resolve<CreateCall>("RDT_Create");
            _read = Resolve<ReadCall>("RDT_Read");
            _write = Resolve<WriteCall>("RDT_Write");
            _flush = Resolve<IndexCall>("RDT_Flush");
            _abort = Resolve<IndexCall>("RDT_Abort");
            _destroy = Resolve<IndexCall>("RDT_Destroy");
            var result = initialize();
            // This Windows SDK returns the configured channel capacity on
            // success, not necessarily zero.
            _ownsInitialization = result >= 0;
            log("rdt_initialize", new() { ["path"] = path, ["result"] = result });
            if (result < 0 && result != -10001)
                throw new InvalidOperationException($"RDT_Initialize returned {result}");
        }
        catch (Exception ex)
        {
            if (_handle != 0)
            {
                if (_ownsInitialization) _deinitialize?.Invoke();
                NativeLibrary.Free(_handle);
            }
            throw new InvalidOperationException($"Load RDT SDK failed: {path}.Use matching IOTC/AV and compatible Windows RDT DLL, or set FAKEROLA_TUTK_RDT_MODE=off.{ex.Message}", ex);
        }
    }

    private T Resolve<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_handle, name));
    public int Create(int sid, uint timeoutMs, byte channel) => _create(sid, timeoutMs, channel);
    public int Read(int index, byte[] buffer, int size, uint timeoutMs) => _read(index, buffer, size, timeoutMs);
    public int Write(int index, byte[] buffer, int size) => _write(index, buffer, size);
    public int Flush(int index) => _flush(index);
    public int Abort(int index) => _abort(index);
    public int Destroy(int index) => _destroy(index);
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsInitialization) _deinitialize();
        NativeLibrary.Free(_handle);
    }
}
