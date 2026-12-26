using System.Runtime.InteropServices;
using System.Text;

namespace Enabot.Tutk;

// This project intentionally uses a small, local ABI layer instead of a
// managed FFmpeg package. The DLLs in the Enabot PC output directory are FFmpeg 5.x
// (libavcodec 59, libavutil 57, libswscale 6), so the public AVFrame/AVPacket
// prefixes used below are guarded by those major versions at runtime.
internal sealed class FfmpegNativeApi : IDisposable
{
    private const int AvcodecMajor = 59;
    private const int AvutilMajor = 57;
    private const int SwscaleMajor = 6;

    // Public AVPacket layout in FFmpeg 5.x. AVBufferRef* buf is the first
    // field; omitting it shifts every following field by one pointer.
    public const int PacketPtsOffset = 8;
    public const int PacketDtsOffset = 16;
    public const int PacketDataOffset = 24;
    public const int PacketSizeOffset = 32;
    public const int PacketFlagsOffset = 40;

    // Public AVFrame layout in FFmpeg 5.x. data/linesize are deliberately
    // read from the stable public prefix; width/height/format are the fields
    // immediately following extended_data.
    public const int FrameDataOffset = 0;
    public const int FrameLinesizeOffset = 64;
    public const int FrameWidthOffset = 104;
    public const int FrameHeightOffset = 108;
    public const int FrameFormatOffset = 116;

    public const int CodecIdH264 = 27;
    public const int CodecIdHevc = 173;
    public const int PixelFormatBgra = 28;
    public const int SwsBilinear = 2;
    public const int AvErrorAgain = -11;
    public const int AvErrorEof = -541478725;
    public const int AvPacketFlagKey = 1;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint VersionDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint FindDecoderDelegate(int codecId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint AllocContextDelegate(nint codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Open2Delegate(nint context, nint codec, nint options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeContextDelegate(ref nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint PacketAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NewPacketDelegate(nint packet, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PacketUnrefDelegate(nint packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PacketFreeDelegate(ref nint packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint FrameAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FrameUnrefDelegate(nint frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FrameFreeDelegate(ref nint frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SendPacketDelegate(nint context, nint packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReceiveFrameDelegate(nint context, nint frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FlushBuffersDelegate(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint SwsGetContextDelegate(
        int sourceWidth,
        int sourceHeight,
        int sourceFormat,
        int destinationWidth,
        int destinationHeight,
        int destinationFormat,
        int flags,
        nint sourceFilter,
        nint destinationFilter,
        nint parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SwsScaleDelegate(
        nint context,
        nint sourceData,
        nint sourceStride,
        int sourceSliceY,
        int sourceSliceHeight,
        nint destinationData,
        nint destinationStride);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SwsFreeContextDelegate(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StrErrorDelegate(int error, nint buffer, nuint bufferSize);

    private readonly nint _avcodecHandle;
    private readonly nint _avutilHandle;
    private readonly nint _swscaleHandle;
    private readonly VersionDelegate _avcodecVersion;
    private readonly VersionDelegate _avutilVersion;
    private readonly VersionDelegate _swscaleVersion;
    private readonly FindDecoderDelegate _findDecoder;
    private readonly AllocContextDelegate _allocContext;
    private readonly Open2Delegate _open2;
    private readonly FreeContextDelegate _freeContext;
    private readonly PacketAllocDelegate _packetAlloc;
    private readonly NewPacketDelegate _newPacket;
    private readonly PacketUnrefDelegate _packetUnref;
    private readonly PacketFreeDelegate _packetFree;
    private readonly FrameAllocDelegate _frameAlloc;
    private readonly FrameUnrefDelegate _frameUnref;
    private readonly FrameFreeDelegate _frameFree;
    private readonly SendPacketDelegate _sendPacket;
    private readonly ReceiveFrameDelegate _receiveFrame;
    private readonly FlushBuffersDelegate _flushBuffers;
    private readonly SwsGetContextDelegate _swsGetContext;
    private readonly SwsScaleDelegate _swsScale;
    private readonly SwsFreeContextDelegate _swsFreeContext;
    private readonly StrErrorDelegate _strError;
    private bool _disposed;

    private FfmpegNativeApi(
        nint avcodecHandle,
        nint avutilHandle,
        nint swscaleHandle)
    {
        _avcodecHandle = avcodecHandle;
        _avutilHandle = avutilHandle;
        _swscaleHandle = swscaleHandle;

        _avcodecVersion = Resolve<VersionDelegate>(_avcodecHandle, "avcodec_version");
        _avutilVersion = Resolve<VersionDelegate>(_avutilHandle, "avutil_version");
        _swscaleVersion = Resolve<VersionDelegate>(_swscaleHandle, "swscale_version");
        _findDecoder = Resolve<FindDecoderDelegate>(_avcodecHandle, "avcodec_find_decoder");
        _allocContext = Resolve<AllocContextDelegate>(_avcodecHandle, "avcodec_alloc_context3");
        _open2 = Resolve<Open2Delegate>(_avcodecHandle, "avcodec_open2");
        _freeContext = Resolve<FreeContextDelegate>(_avcodecHandle, "avcodec_free_context");
        _packetAlloc = Resolve<PacketAllocDelegate>(_avcodecHandle, "av_packet_alloc");
        _newPacket = Resolve<NewPacketDelegate>(_avcodecHandle, "av_new_packet");
        _packetUnref = Resolve<PacketUnrefDelegate>(_avcodecHandle, "av_packet_unref");
        _packetFree = Resolve<PacketFreeDelegate>(_avcodecHandle, "av_packet_free");
        _frameAlloc = Resolve<FrameAllocDelegate>(_avutilHandle, "av_frame_alloc");
        _frameUnref = Resolve<FrameUnrefDelegate>(_avutilHandle, "av_frame_unref");
        _frameFree = Resolve<FrameFreeDelegate>(_avutilHandle, "av_frame_free");
        _sendPacket = Resolve<SendPacketDelegate>(_avcodecHandle, "avcodec_send_packet");
        _receiveFrame = Resolve<ReceiveFrameDelegate>(_avcodecHandle, "avcodec_receive_frame");
        _flushBuffers = Resolve<FlushBuffersDelegate>(_avcodecHandle, "avcodec_flush_buffers");
        _swsGetContext = Resolve<SwsGetContextDelegate>(_swscaleHandle, "sws_getContext");
        _swsScale = Resolve<SwsScaleDelegate>(_swscaleHandle, "sws_scale");
        _swsFreeContext = Resolve<SwsFreeContextDelegate>(_swscaleHandle, "sws_freeContext");
        _strError = Resolve<StrErrorDelegate>(_avutilHandle, "av_strerror");

        var codecVersion = Major(_avcodecVersion());
        var utilVersion = Major(_avutilVersion());
        var scaleVersion = Major(_swscaleVersion());
        if (codecVersion != AvcodecMajor || utilVersion != AvutilMajor || scaleVersion != SwscaleMajor)
        {
            throw new NotSupportedException(
                $"FFmpeg major version mismatch: avcodec={codecVersion} (requires {AvcodecMajor}), " +
                $"avutil={utilVersion} (requires {AvutilMajor}), " +
                $"swscale={scaleVersion} (requires {SwscaleMajor}).Kept existing DLL. ");
        }
    }

    public string VersionSummary =>
        $"avcodec={FormatVersion(_avcodecVersion())}, " +
        $"avutil={FormatVersion(_avutilVersion())}, " +
        $"swscale={FormatVersion(_swscaleVersion())}, software";

    public static FfmpegNativeApi Load(string? configuredDirectory = null)
    {
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException(
                "This Enabot PC process is x86, existing FFmpeg/TUTK DLL is x64.Use x64 configuration. ");

        var directory = FindDirectory(configuredDirectory);
        var avutilPath = Path.Combine(directory, "avutil-57.dll");
        var swscalePath = Path.Combine(directory, "swscale-6.dll");
        var avcodecPath = Path.Combine(directory, "avcodec-59.dll");
        var missing = new[] { avutilPath, swscalePath, avcodecPath }
            .Where(static path => !File.Exists(path))
            .ToArray();
        if (missing.Length != 0)
            throw new FileNotFoundException(
                "Missing dependency for x64 FFmpeg ABI matching DLL: " + string.Join(", ", missing));

        nint avutil = 0;
        nint swscale = 0;
        nint avcodec = 0;
        try
        {
            // Load dependencies explicitly from one directory so Windows does
            // not accidentally resolve a different major version elsewhere.
            avutil = NativeDependencies.Load(avutilPath);
            swscale = NativeDependencies.Load(swscalePath);
            avcodec = NativeDependencies.Load(avcodecPath);
            return new FfmpegNativeApi(avcodec, avutil, swscale);
        }
        catch
        {
            if (avcodec != 0) NativeLibrary.Free(avcodec);
            if (swscale != 0) NativeLibrary.Free(swscale);
            if (avutil != 0) NativeLibrary.Free(avutil);
            throw;
        }
    }

    public nint FindDecoder(int codecId) => _findDecoder(codecId);
    public nint AllocContext(nint codec) => _allocContext(codec);
    public int Open2(nint context, nint codec) => _open2(context, codec, 0);
    public void FreeContext(ref nint context) => _freeContext(ref context);
    public nint PacketAlloc() => _packetAlloc();
    public int NewPacket(nint packet, int size) => _newPacket(packet, size);
    public void PacketUnref(nint packet) => _packetUnref(packet);
    public void PacketFree(ref nint packet) => _packetFree(ref packet);
    public nint FrameAlloc() => _frameAlloc();
    public void FrameUnref(nint frame) => _frameUnref(frame);
    public void FrameFree(ref nint frame) => _frameFree(ref frame);
    public int SendPacket(nint context, nint packet) => _sendPacket(context, packet);
    public int ReceiveFrame(nint context, nint frame) => _receiveFrame(context, frame);
    public void FlushBuffers(nint context) => _flushBuffers(context);
    public nint SwsGetContext(
        int sourceWidth,
        int sourceHeight,
        int sourceFormat,
        int destinationWidth,
        int destinationHeight) =>
        _swsGetContext(
            sourceWidth,
            sourceHeight,
            sourceFormat,
            destinationWidth,
            destinationHeight,
            PixelFormatBgra,
            SwsBilinear,
            0,
            0,
            0);
    public int SwsScale(
        nint context,
        nint sourceData,
        nint sourceStride,
        int sourceSliceY,
        int sourceSliceHeight,
        nint destinationData,
        nint destinationStride) =>
        _swsScale(
            context,
            sourceData,
            sourceStride,
            sourceSliceY,
            sourceSliceHeight,
            destinationData,
            destinationStride);
    public void SwsFreeContext(nint context) => _swsFreeContext(context);

    public string ErrorString(int error)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (_strError(error, buffer, 256) >= 0)
                return Marshal.PtrToStringAnsi(buffer) ?? $"FFmpeg error {error}";
            return $"FFmpeg error {error}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static nint ReadFrameData(nint frame, int plane) =>
        Marshal.ReadIntPtr(frame, FrameDataOffset + plane * IntPtr.Size);

    public static int ReadFrameLineSize(nint frame, int plane) =>
        Marshal.ReadInt32(frame, FrameLinesizeOffset + plane * sizeof(int));

    public static int ReadFrameWidth(nint frame) =>
        Marshal.ReadInt32(frame, FrameWidthOffset);

    public static int ReadFrameHeight(nint frame) =>
        Marshal.ReadInt32(frame, FrameHeightOffset);

    public static int ReadFrameFormat(nint frame) =>
        Marshal.ReadInt32(frame, FrameFormatOffset);

    private static string FindDirectory(string? configuredDirectory)
    {
        var candidates = new[]
        {
            configuredDirectory?.Trim(),
            NativeDependencies.DirectoryPath
        };
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "avcodec-59.dll")) &&
                File.Exists(Path.Combine(full, "avutil-57.dll")) &&
                File.Exists(Path.Combine(full, "swscale-6.dll")))
                return full;
        }

        throw new DirectoryNotFoundException(
            "No folder containing avcodec-59.dll、avutil-57.dll、swscale-6.dll together. ");
    }

    private static T Resolve<T>(nint module, string name) where T : Delegate
    {
        var address = NativeLibrary.GetExport(module, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static int Major(uint version) => (int)(version >> 16);

    private static string FormatVersion(uint version) =>
        $"{version >> 16}.{(version >> 8) & 0xff}.{version & 0xff}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_avcodecHandle != 0) NativeLibrary.Free(_avcodecHandle);
        if (_swscaleHandle != 0) NativeLibrary.Free(_swscaleHandle);
        if (_avutilHandle != 0) NativeLibrary.Free(_avutilHandle);
    }
}
