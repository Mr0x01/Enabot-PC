# Enabot PC

[English](README.md) · **简体中文**

## 关于这个项目

Enabot PC 是一款非官方的 Enabot 机器人桌面客户端。可以用它查看 Enabot 机器人的实时画面、控制移动、收听声音、对讲，以及拍照、录像和管理机器人相册。

因为我只有中国大陆账号和 Enabot SE 所以没法进行全面测试。其他地区、机型和固件的兼容性尚未充分验证。**Air 机型使用不同的视频传输方式，当前不支持。**

![实时视频与机器人控制界面](docs/screenshots/live-video.png)

![机器人相册缩略图预览](docs/screenshots/robot-album.png)

## 如何使用

### 1. 准备运行环境

- 在已安装 .NET 10 SDK 的 64 位 Windows 上，从仓库根目录运行 `dotnet run --project Enabot.PC` 即可编译并启动客户端。
- 使用前请自行从 **Android 版或 iOS 版官方 App** 获取与对应地区和版本匹配的 Key 与 License。下表列出了需要准备的四项配置。

### 2. 配置并连接机器人

先在 **Region** 选择账号注册地区。切换地区会断开连接并清空密码。

打开 **Settings**，核对并填写以下四项。

| 设置项 | 用途 |
| --- | --- |
| bodyEncryptKeyS2 | 加密登录请求、解密登录响应 |
| accessKeySecretS2 | 为登录请求生成签名 |
| license_key | 初始化 TUTK SDK |
| iotc_auth_key | 建立设备连接时进行认证 |

**API URL**、**Connection timeout (seconds)** 和 **Video buffer (ms)** 通常保留默认值即可。

1. 点击 **Save**。保存配置会断开现有连接，需要重新登录。
2. 在 **Account** 和 **Password** 中输入账号和密码，点击 **Sign in**。手机号请只填本地号码的数字，客户端按地区添加国际区号。
3. 从 **Robot** 下拉列表中选择机器人，点击 **Live video**。出现实时画面后即可使用控制和拍摄功能。

配置和登录状态会被缓存。下次启动时，客户端会尝试恢复登录。

### 3. 常用操作

| 功能 | 操作 |
| --- | --- |
| 移动与转向 | 勾选 **Keyboard / Joystick**，使用 **W / S** 前进或后退，**A / D** 转向，也可以拖动屏幕摇杆。 |
| 停止与回充 | 点击 **Stop** 停止移动，点击 **Dock** 请求自动回充 |
| 收音与对讲 | **Listen** 控制电脑端声音播放，**Talk** 向机器人发送麦克风声音。使用对讲时请允许桌面应用访问麦克风 |
| 拍照与录像 | **Snapshot** 拍照，**Record** 开始录像，再次点击结束。关闭 **Listen** 不会关闭录像音轨 |
| 机器人相册 | 点击 **Robot album** 浏览、下载或删除设备上的文件。**Delete from robot** 只删除设备副本，已下载的本地文件会保留 |

程序将数据保存在 `Enabot.PC.exe` 所在目录。截图和录像位于 `Capture/`，相册下载位于 `Download/`，缩略图位于 `Cache/Images/`，启用日志后会写入 `Logs/`。请勿分享包含个人配置或登录会话的 `Config/settings.dat` 和 `Cache/session.dat`。

### 4. 常见问题

- **无法登录**：先确认账号所属地区和密码，再核对 **bodyEncryptKeyS2**、**accessKeySecretS2** 与 **API URL**。
- **能登录但没有画面**：确认机器人在线，检查 **license_key** 和 **iotc_auth_key**。如果日志提示 DLL 加载失败，请检查程序旁的 `libs` 是否完整。
- **画面正常但无法控制移动**：确认已勾选 **Keyboard / Joystick**，将焦点移出输入框，再检查日志中是否有 RDT 控制通道连接错误。

## 二次开发

```csharp
using System.Diagnostics;
using System.Threading.Channels;

namespace Enabot.PC;

internal static class VideoExample
{
    public static async Task PushAsync(string account, string password, CancellationToken stop)
    {
        // 读取配置、登录，选择账号下的第一台机器人。
        var settings = AppSettings.Load();
        using var api = new EnabotApiClient(settings);
        await api.LoginAsync(account, password, stop);
        var robot = (await api.GetRobotsAsync()).First();

        // 加载 TUTK，创建播放器。
        using var sdk = TutkNativeApi.Load(settings);
        using var player = new TutkVideoPlayer(sdk, TutkConnectionOptions.FromSettings(settings), settings);

        // 每帧已有独立缓冲区。回调只入队，避免在收帧线程上等待网络。
        var frames = Channel.CreateBounded<TutkVideoFrame>(30);
        player.FrameReceived += frame =>
        {
            if (!frames.Writer.TryWrite(frame))
                frames.Writer.TryComplete(new IOException("推流速度不足，队列已满。"));
        };
        player.Failed += error => frames.Writer.TryComplete(error);
        await player.StartAsync(robot, stop);

        // 根据设备返回的编码选择 FFmpeg 裸流输入格式。
        var first = await frames.Reader.ReadAsync(stop);
        var format = first.CodecId switch
        {
            78 => "h264",
            80 => "hevc",
            _ => throw new NotSupportedException($"未知编码 ID {first.CodecId}")
        };

        // 通过标准输入交给 FFmpeg，直接复制视频流并封装为 RTSP。
        using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg.exe")
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
            ArgumentList = { "-f", format, "-framerate", "30", "-i", "pipe:0",
                "-c:v", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", "rtsp://127.0.0.1:8554/enabot" }
        })!;

        try
        {
            // 保留首帧和后续参数集，按接收顺序只写每帧的有效数据。
            var input = ffmpeg.StandardInput.BaseStream;
            var frame = first;
            while (true)
            {
                if (frame.CodecId != first.CodecId)
                    throw new IOException("编码已切换，请重新推流。");
                await input.WriteAsync(frame.Data.AsMemory(0, frame.ValidLength), stop);
                frame = await frames.Reader.ReadAsync(stop);
            }
        }
        finally
        {
            // 取消或出错时结束推流，using 会释放播放器、SDK 和 API 客户端。
            if (!ffmpeg.HasExited) ffmpeg.Kill();
        }
    }
}
```

## 赞助项目

如果这个项目对你有帮助，欢迎使用支付宝或微信扫码赞助。

![支付宝和微信支付赞助二维码](docs/sponsor-qr.jpg)
