# Media Foundation Virtual Camera

该组件与 C# 接收端同属一个 Git 仓库和一个产品，不是第三个应用。

- `vcam_net_upstream/`：基于 MIT 许可的 VCamNetSample AOT Media Foundation 源，已改为读取 Ant 共享帧。
- `include/AntSharedFrame.h`：C++ 侧可复用的 48 字节共享帧 ABI 定义。
- `scripts/Build-VirtualCamera.ps1`：发布自包含 x64 AOT COM 媒体源。
- `scripts/Install-VirtualCamera.ps1`：管理员安装、权限配置和 `regsvr32` 注册。
- `scripts/Uninstall-VirtualCamera.ps1`：安全注销并移除固定安装目录。

媒体源固定暴露 RGB32 30 fps，分辨率跟随手机真实采集尺寸（读取 `%ProgramData%\Ant Mobile Camera\camera-v1.txt`）。C# 接收端将最新 BGR24 解码帧写入 `%ProgramData%\Ant Mobile Camera\frame-v1.bin`；源按比例缩放并转换为 BGRA/RGB32。原项目的 MIT 许可证随发布目录一并输出。

共享帧文件由接收端写入、相机进程读取，两端都必须用 `FileShare.ReadWrite` 打开；写入端独占会让相机读帧失败并显示上游示例的占位画面。

详细 HALCON 操作见 [`../docs/HALCON.md`](../docs/HALCON.md)。
