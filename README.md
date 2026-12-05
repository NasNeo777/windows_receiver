<div align="center">

<img src="Assets/Brand/app-icon-master.png" width="112" alt="Ant Camera 图标" />

# Ant Camera · Windows 接收端

**发现手机、实时监看、远程控制，并把画面送入 HALCON。**

Windows 11 · WPF · WebRTC · Media Foundation · HALCON

![Version](https://img.shields.io/badge/version-2.0.2-2bb7a9?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4?style=flat-square&logo=dotnet&logoColor=white)
![Windows](https://img.shields.io/badge/Windows-x64-1674ce?style=flat-square&logo=windows11&logoColor=white)
![HALCON](https://img.shields.io/badge/HALCON-26.05-e15a2b?style=flat-square)

</div>

---

> 配套项目：[Ant Camera · 手机采集端](https://github.com/NasNeo777/mobile_sender) — 使用 Android / iOS 摄像头采集画面并通过局域网低延迟推流。

Ant Camera Windows 接收端是一座连接手机摄像头与桌面视觉工作流的桥梁。它会自动发现同一局域网或可互通私有网络内的手机，接收低延迟视频，在一块简洁的控制台中完成预览、遥控、保存和诊断，并通过虚拟相机把真实采集尺寸发布给 HALCON。

![Ant Camera Windows 主界面](docs/images/main-1600x1000.png)

## 为“看得见，也接得上”而设计

界面采用深色仪表盘布局：设备与系统能力放在左侧，实时画面居中，链路指标和高频控制集中在底部。青绿色只用于连接、选中和健康状态，让用户在暗色环境中也能快速判断系统是否正常。

| 能力 | 体验 |
|---|---|
| **附近设备自动发现** | 支持局域网广播、私有子网单播以及 Tailscale 在线节点发现 |
| **低延迟实时预览** | WebRTC / VP8 收流，显示采集、解码与界面预览的真实状态 |
| **一站式遥控** | 切镜头、补光、横竖屏、分辨率、重新对焦与拍照集中在主界面 |
| **原尺寸画面保存** | 一键保存当前接收帧为 PNG，目录与全局快捷键均可配置 |
| **独立预览缩放** | `1×–4×` 数字缩放只影响 Windows 预览，不改变手机光学倍率 |
| **HALCON 虚拟相机** | 应用内一键安装 / 卸载，HALCON 可通过 Media Foundation 枚举 |
| **GPU 优先解码** | 可使用 NVIDIA NVDEC 解码 VP8，失败时自动回退 CPU |
| **可观察、可诊断** | 收流 / 解码 / 预览 FPS、最近帧龄、电量、带宽与日志一目了然 |

## 从手机到机器视觉

```text
Android / iOS 摄像头
          │
          │  WebRTC / VP8 + WebSocket
          ▼
┌───────────────────────────────┐
│       Ant Camera Windows      │
│  发现 · 解码 · 预览 · 控制 · 保存  │
└───────────────┬───────────────┘
                │ BGR24 共享帧
                ▼
     Media Foundation 虚拟相机
                │
                ▼
          HALCON 26.05 x64
```

这条链路把手机的便携摄像头能力接入桌面：既可以直接监看和保存，也可以作为 HALCON 采集源参与视觉算法验证、工位调试和轻量检测。

## 典型用途

- **机器视觉取景**：快速为 HALCON 提供一个可移动、易布置的视频输入；
- **实验与演示记录**：电脑端统一观察、拍照和保存关键画面；
- **桌面俯拍**：用手机支架搭建文档、零件或操作过程的实时视图；
- **远程辅助观察**：让手机靠近目标，电脑在舒适位置完成控制；
- **临时视觉工位**：无需采购额外采集卡，即可快速验证流程和构图。

## 快速开始

### 环境要求

- Windows 11 x64；
- .NET 10 SDK；
- 手机与电脑处于同一局域网，或位于可互通的私有网络 / VPN；
- 构建虚拟相机时需要 Visual Studio 的“使用 C++ 的桌面开发”工作负载；
- HALCON 接入需安装 HALCON 26.05 x64 与 MediaFoundation Image Acquisition Interface。

### 运行

在仓库根目录执行：

```powershell
dotnet restore .\windows_receiver\Ant.MobileCamera.Receiver.csproj
dotnet run --project .\windows_receiver\Ant.MobileCamera.Receiver.csproj
```

然后：

1. 在手机上启动 Ant Camera 手机采集端；
2. 确认手机与电脑连接到同一局域网，或位于可互通的私有网络 / VPN；
3. 在左侧“附近设备”中选择手机并连接；
4. 等待首帧出现，即可预览、控制或保存画面。

### 构建 Release

```powershell
dotnet build .\windows_receiver\Ant.MobileCamera.Receiver.csproj -c Release
```

Release 构建会发布并打包 x64 AOT 虚拟相机组件。虚拟相机的详细构建、注册和 HALCON 连接方法见 [docs/HALCON.md](docs/HALCON.md)。

## HALCON 接入

主界面左下角提供虚拟相机状态和“一键安装 / 卸载”操作。安装时确认一次 Windows UAC 即可，无需手动注册组件。

安装完成后，HALCON 可通过 `MediaFoundation` 接口枚举名为：

```text
Ant Mobile Camera
```

虚拟相机读取 Windows 应用发布的共享帧；手机未连接时保持可枚举，连接恢复后继续输出。切换采集方向或分辨率后，HALCON 需要重新打开采集句柄以获取新的真实尺寸。

## 主界面控制

| 区域 | 功能 |
|---|---|
| 附近设备 | 自动发现、选择、连接和断开手机 |
| 实时画面 | 查看视频、采集尺寸、预览尺寸和保存反馈 |
| 实时链路 | 查看收流、解码、预览 FPS 与最近帧龄 |
| 镜头 / 补光 | 切换前后镜头，关闭或开启常亮灯 |
| 方向 / 分辨率 | 在横竖屏及设备支持的采集尺寸之间切换 |
| 画面操作 | 重新对焦并锁定、遥控拍照、保存当前帧 |
| 预览缩放 | 在 `1×–4×` 范围内缩放本地预览 |
| 诊断详情 | 查看手机统计、解码器状态，复制诊断并打开日志目录 |

设置页还支持画面保存目录、全局快捷键、是否允许多开，以及 GPU 硬解码偏好。首个实例负责 HALCON 虚拟相机；全局快捷键仅在该实例的主窗口位于前台时注册，后台不会监听。后续实例可用于同时连接其他手机。

## 技术实现

```text
Services/
├── DeviceDiscoveryService.cs        # UDP 局域网设备发现
├── ControlClient.cs                 # WebSocket 命令与事件
├── WebRtcReceiverService.cs         # WebRTC / VP8 接收
├── GpuVp8Decoder.cs                 # NVDEC 优先、CPU 回退
├── CaptureSaveService.cs            # 原尺寸 PNG 保存
├── SharedFrameWriter.cs             # 跨进程共享帧发布
├── VirtualCameraService.cs          # 虚拟相机运行状态
├── VirtualCameraInstallerService.cs # 一键安装与卸载
└── ReceiverDiagnosticsLog.cs        # 诊断日志

virtual_camera/                      # Media Foundation 虚拟相机组件
MainWindow.xaml                      # 主控制台界面
SettingsDialog.xaml                  # 设置界面
```

## 设计原则

- 手机镜头始终保持 `1.0×`，确保取景与标定关系稳定；
- 预览缩放是 Windows 本地行为，不污染原始视频和照片；
- 不支持的补光、分辨率等能力由设备动态报告；
- GPU 解码不可用时自动回退，优先保证画面能够继续；
- 断流、重连和未连接状态都向用户明确展示，不让失败静默发生。

---

<div align="center">

**Ant Camera** — 从口袋里的镜头，到桌面上的视觉工作流。

</div>
