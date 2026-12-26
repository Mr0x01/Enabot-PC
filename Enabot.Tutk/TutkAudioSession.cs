using System.Diagnostics;
using System.Threading.Channels;

namespace Enabot.Tutk;

internal sealed partial class TutkVideoPlayer
{
    private CancellationTokenSource? _audioCancellation;
    private Task? _audioTask;
    private readonly SemaphoreSlim _talkGate = new(1, 1);
    private CancellationTokenSource? _talkCancellation;
    private WindowsMicrophone? _microphone;
    private Task? _talkSendTask;
    private TutkAudioNative.TokenAuth? _talkAuth;
    private string _audioToken = string.Empty;
    private int _talkIndex = -1;
    private bool _speakerStartRequested;
    private int _audioStopping;
    public bool TalkEnabled => Volatile.Read(ref _talkIndex) >= 0 && _microphone is not null;
    public event Action<TutkAudioFrame>? AudioReceived;
    public event Action<Exception>? AudioReceiveFailed;
    public event Action<Exception>? TalkFailed;

    private void StartAudioReceive()
    {
        _audioCancellation = new CancellationTokenSource();
        var token = _audioCancellation.Token;
        _audioTask = Task.Run(() => AudioReceiveLoop(token));
    }

    private void AudioReceiveLoop(CancellationToken token)
    {
        using var decoder = new TutkAudioDecoder(_settings.TutkDirectory);
        var data = new byte[128 * 1024];
        var info = new byte[24];
        var number = new uint[1];
        long frames = 0, bytes = 0;
        var lastStats = Stopwatch.GetTimestamp();
        var lastData = lastStats;
        long audioOrigin = 0, audioSamples = 0;
        (int Rate, int Channels) audioFormat = default;
        try
        {
            var api = _native.AudioNative;
            var control = SendAvIoCtrlSerialized(_avIndex, 768, new byte[4], token);
            if (control < 0) throw new InvalidOperationException($"Start listening (768)failed: {control}.");
            while (!token.IsCancellationRequested)
            {
                if (Stopwatch.GetElapsedTime(lastData).TotalSeconds > (frames == 0 ? 10 : 5))
                    throw new TimeoutException("No audio. Check 768 audio response and audio_first_frame logs.");
                Array.Clear(info);
                var count = api.Receive(_avIndex, data, info, number);
                var received = Stopwatch.GetTimestamp();
                if (token.IsCancellationRequested) break;
                if (count is -20012 or 0)
                {
                    token.WaitHandle.WaitOne(10); continue;
                }
                if (count is -20013 or -20014) { token.WaitHandle.WaitOne(1); continue; }
                if (count < 0) throw new InvalidOperationException($"avRecvAudioData failed: {count}.");
                if (count > data.Length) throw new InvalidDataException("Audio exceeds receive buffer.");
                var format = TutkAudioProtocol.Parse(info);
                lastData = received;
                if (frames++ == 0)
                    _native.WriteDiagnostic("audio_first_frame", new Dictionary<string, object?>()
                    {
                        ["sid"] = _sid, ["avIndex"] = _avIndex, ["codec"] = format.Codec,
                        ["sampleRate"] = format.Rate, ["channels"] = format.Channels,
                        ["frameInfoHex"] = Convert.ToHexString(info)
                    });
                foreach (var pcm in decoder.Decode(data.AsSpan(0, count), format))
                {
                    var samples = pcm.Length / (format.Channels * 2);
                    var expected = audioOrigin + (long)(audioSamples * (double)Stopwatch.Frequency / format.Rate);
                    if (audioFormat != (format.Rate, format.Channels) || audioOrigin == 0 || received - expected > Stopwatch.Frequency / 4)
                    {
                        audioFormat = (format.Rate, format.Channels);
                        audioOrigin = received - (long)(samples * (double)Stopwatch.Frequency / format.Rate);
                        audioSamples = 0;
                    }
                    var timestamp = audioOrigin + (long)(audioSamples * (double)Stopwatch.Frequency / format.Rate);
                    audioSamples += samples;
                    AudioReceived?.Invoke(new TutkAudioFrame(pcm, format.Rate, format.Channels, timestamp, _sessionGeneration));
                }
                bytes += count;
                if (Stopwatch.GetElapsedTime(lastStats).TotalSeconds >= 5)
                {
                    _native.WriteDiagnostic("audio_receive_stats", new Dictionary<string, object?>() { ["sid"] = _sid, ["frames"] = frames, ["bytes"] = bytes });
                    lastStats = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _native.WriteDiagnostic("audio_receive_error", new Dictionary<string, object?>()
            { ["sid"] = _sid, ["error"] = ex.Message, ["frameInfoHex"] = Convert.ToHexString(info) });
            AudioReceiveFailed?.Invoke(ex);
        }
    }

    public async Task SetTalkEnabledAsync(bool enabled)
    {
        await _talkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!enabled) { await StopMicrophoneAsync().ConfigureAwait(false); return; }
            if (_disposed || Volatile.Read(ref _audioStopping) != 0) throw new ObjectDisposedException(nameof(TutkVideoPlayer));
            if (TalkEnabled) return;
            if (_talkIndex >= 0)
            {
                try { StartMicrophone(); }
                catch { await StopMicrophoneAsync().ConfigureAwait(false); throw; }
                return;
            }
            if (_options.Channel == 2) throw new InvalidOperationException("Talk uses channel 2, AV set video channel to channel 0.");
            var api = _native.AudioNative;
            var tokenAuthCalls = 0;
            var auth = TutkAudioNative.CreateTokenAuth(
                _audioToken, () => Interlocked.Increment(ref tokenAuthCalls));
            _talkAuth = auth;
            Volatile.Write(ref _talkStarting, 1);
            var start = Task.Run(() =>
            {
                var startedAt = Stopwatch.GetTimestamp();
                _native.WriteDiagnostic("audio_talk_server_start_begin", new Dictionary<string, object?>()
                { ["sid"] = _sid, ["channel"] = 2, ["timeoutSeconds"] = 10 });
                var result = api.Start(_sid, auth);
                _native.WriteDiagnostic("audio_talk_server_start_end", new Dictionary<string, object?>()
                {
                    ["sid"] = _sid, ["channel"] = 2, ["result"] = result,
                    ["durationMs"] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                    ["tokenAuthCalls"] = Volatile.Read(ref tokenAuthCalls)
                });
                return result;
            });
            var speakerStartResult = int.MinValue;
            try
            {
                // The Android client starts avServStartEx before telling the
                // device to open its speaker channel (IOCTRL 848).
                var speakerPayload = TutkAudioProtocol.SpeakerControl(false);
                _speakerStartRequested = true;
                speakerStartResult = SendAvIoCtrlSerialized(_avIndex, 848, speakerPayload);
                _native.WriteDiagnostic("audio_speaker_start_control", new Dictionary<string, object?>()
                {
                    ["sid"] = _sid, ["avIndex"] = _avIndex, ["ioCtrlType"] = 848,
                    ["payloadHex"] = Convert.ToHexString(speakerPayload), ["result"] = speakerStartResult
                });
                if (speakerStartResult < 0) throw new InvalidOperationException($"Talk control 848 failed: {speakerStartResult}.");
                _talkIndex = await start.ConfigureAwait(false);
                _native.WriteDiagnostic("audio_talk_start", new Dictionary<string, object?>() { ["sid"] = _sid, ["channel"] = 2, ["result"] = _talkIndex });
                if (_talkIndex < 0)
                {
                    if (_talkIndex == -20011 && speakerStartResult == 0 && Volatile.Read(ref tokenAuthCalls) == 0)
                    {
                        throw new InvalidOperationException(
                            "Talk handshake timed out (-20011): 848 Frame accepted by AV API but channel 2 handshake incomplete, token callback missing. Check audio_speaker_start_control、audio_talk_server_start_end and audio_speaker_stop_control logs. Microphone inactive.");
                    }
                    throw new InvalidOperationException($"avServStartEx(channel=2) failed: {_talkIndex}.");
                }
                if (Volatile.Read(ref _audioStopping) != 0) throw new OperationCanceledException("Session closing.");
                StartMicrophone();
            }
            catch
            {
                if (_talkIndex >= 0)
                {
                    await StopTalkCore().ConfigureAwait(false);
                }
                else
                {
                    // Interrupt a pending avServStartEx before waiting for its
                    // result. If it raced to success, stop the returned AV
                    // index too, without closing the IOTC channel twice.
                    SendSpeakerStopControl(existingChannel: false);
                    CloseTalkChannel(api);
                    try
                    {
                        var index = await start.ConfigureAwait(false);
                        if (index >= 0)
                        {
                            _talkIndex = index;
                            await StopTalkCore(closeServerChannel: false).ConfigureAwait(false);
                        }
                    }
                    catch (Exception cleanupException)
                    {
                        _native.WriteDiagnostic("audio_talk_start_cleanup_error", new Dictionary<string, object?>()
                        { ["sid"] = _sid, ["error"] = cleanupException.Message });
                    }
                    _talkAuth = null;
                }
                throw;
            }
        }
        finally { Volatile.Write(ref _talkStarting, 0); _talkGate.Release(); }
    }

    // The microphone and its queue last for one unmuted interval.
    // Channel 2 and its authentication callback belong to the video session.
    private void StartMicrophone()
    {
        var api = _native.AudioNative;
        _talkCancellation = new CancellationTokenSource();
        var token = _talkCancellation.Token;
        var queue = Channel.CreateBounded<byte[]>(10);
        _talkSendTask = Task.Run(async () =>
        {
            long sentFrames = 0, sentBytes = 0;
            var lastSendStats = Stopwatch.GetTimestamp();
            try
            {
                await foreach (var pcm in queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    var encoded = TutkAudioProtocol.EncodeALaw(pcm);
                    var sent = api.Send(_talkIndex, encoded,
                        TutkAudioProtocol.TalkFrameInfo(unchecked((uint)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
                    if (sent < 0) throw new InvalidOperationException($"avSendAudioData failed: {sent}.");
                    sentFrames++; sentBytes += encoded.Length;
                    if (sentFrames == 1 || Stopwatch.GetElapsedTime(lastSendStats).TotalSeconds >= 5)
                    {
                        _native.WriteDiagnostic("audio_talk_send_stats", new Dictionary<string, object?>()
                        {
                            ["sid"] = _sid, ["avIndex"] = _talkIndex, ["frames"] = sentFrames,
                            ["bytes"] = sentBytes, ["lastResult"] = sent
                        });
                        lastSendStats = Stopwatch.GetTimestamp();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) FailTalk(ex); }
        });
        _microphone = new WindowsMicrophone(pcm =>
        {
            if (!token.IsCancellationRequested && !queue.Writer.TryWrite(pcm))
                FailTalk(new IOException("Talk queue full. Microphone stopped."));
        }, FailTalk);
    }

    private async Task StopMicrophoneAsync()
    {
        _talkCancellation?.Cancel();
        _microphone?.Dispose();
        _microphone = null;
        if (_talkSendTask is not null) await _talkSendTask.ConfigureAwait(false);
        _talkSendTask = null;
        _talkCancellation?.Dispose(); _talkCancellation = null;
    }

    private async Task CloseTalkAsync()
    {
        await _talkGate.WaitAsync().ConfigureAwait(false);
        try { await StopTalkCore().ConfigureAwait(false); }
        finally { _talkGate.Release(); }
    }

    private int _talkFailurePending;
    private int _talkStarting;
    private void FailTalk(Exception ex)
    {
        if (Volatile.Read(ref _audioStopping) != 0) return;
        if (Interlocked.Exchange(ref _talkFailurePending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                _native.WriteDiagnostic("audio_talk_error", new Dictionary<string, object?>() { ["sid"] = _sid, ["error"] = ex.Message });
                await CloseTalkAsync().ConfigureAwait(false); TalkFailed?.Invoke(ex);
            }
            finally { Volatile.Write(ref _talkFailurePending, 0); }
        });
    }

    private async Task StopTalkCore(bool closeServerChannel = true)
    {
        await StopMicrophoneAsync().ConfigureAwait(false);
        var index = _talkIndex;
        _talkIndex = -1;
        SendSpeakerStopControl(existingChannel: index >= 0);
        if (index >= 0)
        {
            try { _native.AudioNative.Stop(index); }
            finally
            {
                if (closeServerChannel) CloseTalkChannel(_native.AudioNative);
                _talkAuth = null;
            }
            _native.WriteDiagnostic("audio_talk_stop", new Dictionary<string, object?>() { ["sid"] = _sid, ["avIndex"] = index });
        }
        _talkAuth = null;
    }

    private void SendSpeakerStopControl(bool existingChannel)
    {
        if (!_speakerStartRequested) return;
        _speakerStartRequested = false;
        var payload = TutkAudioProtocol.SpeakerControl(existingChannel);
        int? result = null;
        string? error = null;
        try
        {
            if (_avIndex >= 0) result = SendAvIoCtrlSerialized(_avIndex, 849, payload);
            else error = "Video AV channel closed. Cannot stop talk.";
        }
        catch (Exception ex) { error = ex.Message; }
        // Best effort device cleanup must not mask the original start error or
        // prevent local server teardown. Result 0 is not a device release ACK.
        _native.WriteDiagnostic("audio_speaker_stop_control", new Dictionary<string, object?>()
        {
            ["sid"] = _sid, ["avIndex"] = _avIndex, ["ioCtrlType"] = 849,
            ["existingChannel"] = existingChannel, ["payloadHex"] = Convert.ToHexString(payload),
            ["result"] = result, ["error"] = error
        });
    }

    private void CloseTalkChannel(TutkAudioNative api)
    {
        int? channelOffResult = null;
        string? channelOffError = null;
        try { channelOffResult = _native.SessionChannelOff(_sid, 2); }
        catch (Exception ex) { channelOffError = ex.Message; }
        try { api.Exit(_sid); }
        catch (Exception ex) { channelOffError = string.Join("; ", channelOffError, ex.Message).Trim(' ', ';'); }
        _native.WriteDiagnostic("audio_talk_channel_close", new Dictionary<string, object?>()
        {
            ["sid"] = _sid,
            ["channel"] = 2,
            ["channelOffResult"] = channelOffResult,
            ["error"] = channelOffError
        });
    }

    private void StopAudio()
    {
        Volatile.Write(ref _audioStopping, 1);
        _audioCancellation?.Cancel();
        // Exit only interrupts an incomplete server start; do not tear down
        // the IOTC SID or receive AV channel to implement microphone mute.
        if (_native.HasAudioNative && _sid >= 0 && Volatile.Read(ref _talkStarting) != 0) _native.AudioNative.Exit(_sid);
        CloseTalkAsync().GetAwaiter().GetResult();
        WaitForBackgroundTask(_audioTask);
        _audioCancellation?.Dispose(); _audioCancellation = null;
        _audioToken = string.Empty;
        if (_avIndex >= 0)
            try { SendAvIoCtrlSerialized(_avIndex, 769, new byte[4]); } catch { }
    }
}

internal sealed partial class TutkNativeApi
{
    internal bool HasAudioNative => _audioNative is not null;
}
