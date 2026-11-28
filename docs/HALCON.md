# HALCON 虚拟相机接入

首个目标是让 HALCON 通过 DirectShow Image Acquisition Interface 枚举 `Ant Mobile Camera`。

Windows 主程序负责 WebRTC 解码，并把 BGR24 帧写入命名共享内存。DirectShow Source Filter 负责读取最新完整帧、转换输出尺寸并维护稳定的采集时钟。手机断线时，过滤器输出带状态文字的等待帧，不关闭 HALCON 的采集句柄。

## 计划输出格式

| 像素格式 | 分辨率 | 帧率 |
|---|---:|---:|
| BGR24 | 640×480 | 30 |
| BGR24 | 1280×720 | 30 |
| BGR24 | 1920×1080 | 30 |

## 待确认

- HALCON 具体版本。
- 已安装的 DirectShow Image Acquisition Interface 版本。
- HALCON 进程位数；首版仅构建 x64。
- 部署电脑的 Windows 版本与代码签名策略。

