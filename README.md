# Ant Mobile Camera Receiver

C# WPF Windows 拉流和控制端，以及供 HALCON 使用的 DirectShow 虚拟相机组件。本仓库与 Flutter 手机端保持独立 Git 历史。

## 当前实现

- 周期性发送 UDP 发现请求并维护设备列表。
- 连接手机 `ws://地址:端口/control` 控制通道。
- 查询能力、切换前后摄像头、切分辨率、控制闪光灯和远程拍照。
- 把手机返回的 JPEG 保存到用户图片目录。
- 预览区域包含本地数字缩放状态；WebRTC 视频接入后复用该视图。

## 构建

```powershell
dotnet build .\Ant.MobileCamera.Receiver.csproj
dotnet run --project .\Ant.MobileCamera.Receiver.csproj
```

目标框架为 .NET 10 Windows x64。虚拟相机原生组件后续需要 Visual Studio 的“使用 C++ 的桌面开发”工作负载。

