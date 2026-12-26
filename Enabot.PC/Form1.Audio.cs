namespace Enabot.PC;

public partial class Form1
{
    private void TutkPlayer_AudioReceived(TutkAudioFrame frame)
    {
        if (_tutkPlayer?.SessionGeneration != frame.SessionGeneration) return;
        // Recording is deliberately upstream of the local playback switch.
        TutkAudioProtocol.Deliver(frame, _audioPlayback.Enabled, _capture.SubmitAudio, _audioPlayback.Submit);
    }

    private async void ChkTalk_CheckedChanged(object? sender, EventArgs e)
    {
        if (_suppressAudioUi || _closing) return;
        var player = _tutkPlayer;
        if (player is null || !_tutkStreamAvailable) return;
        var enabled = chkTalk.Checked;
        _audioUiBusy = true;
        UpdateCaptureButtons();
        try
        {
            await player.SetTalkEnabledAsync(enabled);
            if (ReferenceEquals(player, _tutkPlayer))
                AppendLog(enabled ? "Microphone on (8kHz/mono/G711A), Use headphones to prevent echo." : "Microphone off. Listening and recording are unaffected.");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(player, _tutkPlayer))
            {
                _suppressAudioUi = true; chkTalk.Checked = false; _suppressAudioUi = false;
                AppendLog("Microphone error: " + ex.Message);
            }
        }
        finally { _audioUiBusy = false; UpdateCaptureButtons(); }
    }

    private void AudioUiError(string operation, Exception error, bool talk, TutkVideoPlayer? expectedPlayer = null)
    {
        if (expectedPlayer is not null && !ReferenceEquals(_tutkPlayer, expectedPlayer)) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (expectedPlayer is not null && !ReferenceEquals(_tutkPlayer, expectedPlayer)) return;
                _suppressAudioUi = true;
                if (talk) chkTalk.Checked = false;
                else { chkListen.Checked = false; _audioPlayback.SetEnabled(false); }
                _suppressAudioUi = false;
                UpdateCaptureButtons();
                AppendLog(operation + ": " + error.Message);
            }));
        }
        catch (InvalidOperationException) { }
    }
}
