# RigolWaveStream

DS1052E（本机固件上报为 DS1152E）的**实时波形流**工具：通过 WinUSB / USBTMC 直接读取 `:WAV:DATA?`，在 PC 上重绘并输出本地浏览器画面、MJPEG 流和波形 JSON。

它不需要 NI-VISA、不需要 UltraScope，也不使用 `:DISP:DATA?` 抓屏。WinUSB 驱动就是之前用 Zadig 给 `1AB1:0588` 安装的那个。

![live view](docs/live-view.jpg)

当前真机测试结果（DS1152E，固件 `00.04.00.00.01`）：

- 双通道各 600 点/帧
- 默认目标 30 fps，实测约 21–22 fps（960×600，JPEG 质量 85）
- 单次波形读取约 4–10 ms
- 页面、MJPEG、静态帧、JSON 都可访问

## 用法

双击 `RigolWaveStream.exe`，或在命令行运行：

```bat
RigolWaveStream.exe
```

可选参数：

```bat
RigolWaveStream.exe --port 8765 --width 960 --height 600 --fps 30
```

启动后保持示波器 USB 连接并处于 RUN，然后打开：

- 页面：<http://127.0.0.1:8765/>
- MJPEG 流：<http://127.0.0.1:8765/stream.mjpeg>
- 最新一帧 JSON：<http://127.0.0.1:8765/frame.json>
- 轻量状态 JSON：<http://127.0.0.1:8765/status.json>
- 最新一帧 JPEG：<http://127.0.0.1:8765/frame.jpg>
- 暂停/恢复：`POST http://127.0.0.1:8765/api/toggle`

OBS 中可直接添加“浏览器源”，URL 填 `http://127.0.0.1:8765/`；也可以用 VLC/ffmpeg 读取 `/stream.mjpeg`。按 `Ctrl+C` 或关闭命令行窗口退出。关闭 PulseMirror、UltraScope 等占用仪器的程序后再运行本工具。

网页会按浏览器窗口自动缩放波形图：图像不会放大超过实际渲染分辨率（默认 960×600），窗口变小或浏览器页面放大时，图像会按比例缩小以适应视口，不会出现滚动条。如果希望长期使用更小的画面，可以启动时指定 `--width 800 --height 500`。

程序连接时会发送 `:RUN`、`:KEY:LOCK DISable` 和 `:KEY:FORCe`，让示波器处于实时采集并解除前面板锁定。它每 2 秒重新读取一次档位、时基和采样率。如果 USB 设备暂时失效，工具会显示 `OFFLINE` 并每 3 秒尝试重连。

## 暂停 / 释放前面板

实时流运行时，示波器处于 `Rmt` 远程状态，物理按键和旋钮不可用。需要操作示波器时：

1. 点击网页顶部按钮“暂停 / 释放面板”，或让网页标签页获得焦点后按空格键。
2. 程序停止波形查询，发送 `:KEY:LOCK DISable` 和 `:KEY:FORCe` 释放前面板；PC 画面冻结，并显示 `PAUSED · FRONT PANEL RELEASED`。
3. 在示波器上调整 div、时基、触发等。
4. 再按空格键或点击“恢复采集”，程序发送 `:RUN` 并继续实时流。

实时时按钮显示“暂停 / 释放面板”，暂停后变为“恢复采集”并黄色高亮。按钮状态和 `/status.json` 里的 `paused` / `pause_requested` 字段一致。正常退出程序时也会自动释放前面板。

持续实时取数和前面板始终可操作在 DS1052E 上无法同时满足，所以采用这种暂停/恢复的分时方式。

## 数据格式

`/frame.json` 每次返回最新一帧，主要字段：

```json
{
  "sequence": 131,
  "timestamp_utc": "2026-12-14T12:50:00.0000000Z",
  "connected": true,
  "paused": false,
  "model": "DS1152E",
  "serial": "DS1ET163363271",
  "points": 600,
  "fps": 21.6,
  "sample_rate_sa_s": 250000000,
  "timebase_s_per_div": 2e-7,
  "seconds_per_point": 4e-9,
  "zero_code": 125,
  "codes_per_div": 25,
  "channels": [
    {
      "channel": 1,
      "enabled": true,
      "volts_per_div": 2.0,
      "offset_v": -0.16,
      "probe": 10.0,
      "raw": [ ... 600 个 0..255 的整数 ... ],
      "volts": [ ... 600 个由 raw 换算出的电压 ... ]
    },
    {
      "channel": 2,
      "...": "..."
    }
  ]
}
```

- `raw` 是示波器返回的 8 位纵向码值；`volts` 已经按下面的公式换算好。
- 电压换算（与 DS1000E 的公开原始数据公式一致）：

  ```text
  volts = (125 - raw) * (volts_per_div / 25) - offset_v
  ```

  `125` 对应 8 格网格中心，`25` 个码值等于一格。`volts_per_div` 已经是示波器当前显示的档位，`probe` 不要再次相乘。
- 时间轴：`seconds_per_point = timebase_s_per_div * 12 / points`，索引 0 对应屏幕最左侧；相对时间可以用 `index * seconds_per_point`。
- `fps` 是实际输出帧率，不代表示波器内部波形刷新率。
- 页面中的 `seq` 就是 `sequence`。

如果只需要解析原始数据，可以循环请求 `/frame.json`，用 `sequence` 去重。JSON 里同时有原始码值和换算后的电压，便于直接分析。

## 已验证的 SCPI 命令

```text
*IDN?
:RUN
:KEY:LOCK DISable
:KEY:FORCe
:CHAN1:SCAL?      :CHAN1:OFFS?      :CHAN1:PROB?      :CHAN1:DISP?
:CHAN2:SCAL?      :CHAN2:OFFS?      :CHAN2:PROB?      :CHAN2:DISP?
:TIM:SCAL?
:ACQ:SAMP?
:WAV:DATA? CHAN1
:WAV:DATA? CHAN2
```

本机结果为约 4–10 ms 读取双通道一帧；`/frame.json` 的 600 点双通道数据可正常解出。`*IDN?` 返回 `Rigol Technologies,DS1152E,...`，这是 DS1052E 刷 150MHz 固件后的正常型号上报。

## 限制

- 本工具不是原厂屏幕的像素级镜像，它显示的是**波形数据重绘**，不含示波器菜单、自动测量栏和光标。
- 连续流针对 RUN 模式下的 600 点记录；在 STOP + 长存储在模式下，点数和传输量会变化，本工具没有做优化，建议保持 RUN。
- MJPEG 和 JSON 服务只监听 `127.0.0.1`，不对局域网或公网开放。
- Windows 需要 .NET Framework 4.8（Windows 10/11 自带）。程序本身不需要额外 DLL。
- 波形到电压的换算按 DS1000E 公开公式实现；如果需要计量级精度，请以仪器的校准和测量结果为准。

## 文件与来源

- `RigolWaveStream.exe`：本机编译好的可执行文件，目标框架 .NET Framework 4.8。
- `src/`：完整源码，包含 WinUSB/USBTMC 访问层、采集线程、渲染器和 HTTP 服务。
- `docs/live-view.jpg`：本次真机测试截图。

USB 访问和 USBTMC 收发都在 `src/ScopeLink.cs` 中实现，使用 Windows WinUSB API 和标准 USBTMC 协议。项目不依赖 VISA、厂商 DLL 或第三方运行时。文本中的 `:WAV:DATA?` 命令格式和电压换算公式参考了 DS1000E 的公开资料。
