# Ant Mobile Camera Receiver

C# WPF Windows 拉流和控制端，以及供 HALCON 使用的 Windows 11 Media Foundation 虚拟相机。本仓库与 Flutter 手机端保持独立 Git 历史。

## 当前实现

- 周期性发送 UDP 发现请求并维护设备列表。
- 连接手机 `ws://地址:端口/control` 控制通道。
- 查询能力、切换前后摄像头、切分辨率、控制闪光灯和远程拍照。
- WebRTC/VP8 拉流、软件解码与实时预览。
- 把手机返回的 PNG 原图保存到用户图片目录。
- Windows 预览支持 1×～4×数字缩放，不改变手机固定的 1.0× 光学倍率。
- 把 BGR24 解码帧发布给自包含 x64 AOT 虚拟相机，供 HALCON 26.05 `MediaFoundation` 接口采集。
- 主程序内置虚拟相机“一键安装 / 卸载”，只需确认系统 UAC，无需手动执行注册命令。

## 构建

```powershell
dotnet build .\Ant.MobileCamera.Receiver.csproj
dotnet run --project .\Ant.MobileCamera.Receiver.csproj
```

目标框架为 .NET 10 Windows x64。虚拟相机构建与 HALCON 接入见 [`docs/HALCON.md`](docs/HALCON.md)。

