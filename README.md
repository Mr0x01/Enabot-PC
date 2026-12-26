# Enabot PC

**English** · [简体中文](README.zh-CN.md)

## About

Enabot PC is an unofficial Windows client for Enabot robots. Watch live video, drive the robot, listen and talk, take snapshots, record video, and manage the robot’s album.

I has tested only an Enabot SE with a mainland China account. Compatibility with other regions, models, and firmware versions may vary. **Air models use a different video transport and are unsupported.**

![Live video and robot controls](docs/screenshots/live-video.png)

![Robot album in thumbnail view](docs/screenshots/robot-album.png)

## How to use

### 1. Prepare your PC

- On 64-bit Windows with the .NET 10 SDK, run `dotnet run --project Enabot.PC` from the repository root to build and launch the client.
- Obtain the four values below from the official **Android or iOS app** for your region and app version.

### 2. Configure and connect

Select your account’s registration region under **Region**. Changing regions disconnects the current session and clears the password field.

Open **Settings** and check these four values.

| Setting | Purpose |
| --- | --- |
| bodyEncryptKeyS2 | Encrypts the login request and decrypts the response |
| accessKeySecretS2 | Signs the login request |
| license_key | Initializes the TUTK SDK |
| iotc_auth_key | Authenticates the device connection |

The defaults for **API URL**, **Connection timeout (seconds)**, and **Video buffer (ms)** usually work.

1. Click **Save**. Saving disconnects any active session and requires you to sign in again.
2. Enter your **Account** and **Password**, then click **Sign in**. For phone numbers, enter local digits only. The client supplies the country calling code for the selected region.
3. Select a **Robot** and click **Live video**. Once video appears, you can control the robot and capture media.

The client saves your settings and tries to restore your session at the next launch.

### 3. Controls and files

| Feature | How to use it |
| --- | --- |
| Driving | Enable **Keyboard / Joystick**. Use **W / S** to move forward or backward and **A / D** to turn, or drag the on-screen joystick. |
| Stop and dock | Click **Stop** to halt motion or **Dock** to request a return to the charging station. |
| Audio | **Listen** controls local playback. **Talk** sends microphone audio to the robot. Allow desktop apps to access your microphone. |
| Capture | Click **Snapshot** for a photo. Click **Record** to start or stop recording. Turning off **Listen** does not mute the recording. |
| Album | Open **Robot album** to browse, download, or delete files. **Delete from robot** leaves downloaded copies intact. |

All paths are relative to `Enabot.PC.exe`. Find snapshots and recordings in `Capture/`, album downloads in `Download/`, thumbnails in `Cache/Images/`, and optional logs in `Logs/`. Keep your settings and session files private (`Config/settings.dat` and `Cache/session.dat`).

### 4. Troubleshooting

- **Sign-in fails.** Check your account region and password, then verify **bodyEncryptKeyS2**, **accessKeySecretS2**, and **API URL**.
- **No video after sign-in.** Confirm that the robot is online. Check **license_key** and **iotc_auth_key**. For DLL load errors, verify that the `libs` folder beside the executable is complete.
- **Video works but driving fails.** Enable **Keyboard / Joystick**, move focus out of text fields, and check the log for RDT control channel errors.

## Development

```csharp
using System.Diagnostics;
using System.Threading.Channels;

namespace Enabot.PC;

internal static class VideoExample
{
    public static async Task PushAsync(string account, string password, CancellationToken stop)
    {
        // Load settings, sign in, and select the first robot.
        var settings = AppSettings.Load();
        using var api = new EnabotApiClient(settings);
        await api.LoginAsync(account, password, stop);
        var robot = (await api.GetRobotsAsync()).First();

        // Load TUTK and create the player.
        using var sdk = TutkNativeApi.Load(settings);
        using var player = new TutkVideoPlayer(sdk, TutkConnectionOptions.FromSettings(settings), settings);

        // Each frame owns its buffer. Queue it without blocking the receiver on network I/O.
        var frames = Channel.CreateBounded<TutkVideoFrame>(30);
        player.FrameReceived += frame =>
        {
            if (!frames.Writer.TryWrite(frame))
                frames.Writer.TryComplete(new IOException("Publisher fell behind. Frame queue is full."));
        };
        player.Failed += error => frames.Writer.TryComplete(error);
        await player.StartAsync(robot, stop);

        // Select the raw FFmpeg input format from the device codec ID.
        var first = await frames.Reader.ReadAsync(stop);
        var format = first.CodecId switch
        {
            78 => "h264",
            80 => "hevc",
            _ => throw new NotSupportedException($"Unknown codec ID {first.CodecId}")
        };

        // Pipe video into FFmpeg and publish via RTSP without re-encoding.
        using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg.exe")
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
            ArgumentList = { "-f", format, "-framerate", "30", "-i", "pipe:0",
                "-c:v", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", "rtsp://127.0.0.1:8554/enabot" }
        })!;

        try
        {
            // Keep the first frame and parameter sets. Write only valid bytes in arrival order.
            var input = ffmpeg.StandardInput.BaseStream;
            var frame = first;
            while (true)
            {
                if (frame.CodecId != first.CodecId)
                    throw new IOException("Codec changed. Restart the publisher.");
                await input.WriteAsync(frame.Data.AsMemory(0, frame.ValidLength), stop);
                frame = await frames.Reader.ReadAsync(stop);
            }
        }
        finally
        {
            // Stop FFmpeg on cancellation or failure. The using declarations release the remaining resources.
            if (!ffmpeg.HasExited) ffmpeg.Kill();
        }
    }
}
```

## Support the project

[Support Enabot PC on Stripe](https://buy.stripe.com/3cs5nDfQf1pHbsc3cc?prefilled_email=contact@tinkerthat.com)
