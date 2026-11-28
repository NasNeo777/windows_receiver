# HALCON 26.05 虚拟相机接入

Windows 端使用 Windows 11 Media Foundation 虚拟相机，而不是旧 DirectShow Filter。当前机器的 HALCON 26.05 已安装 `hAcqMediaFoundation.dll`，可把 `Ant Mobile Camera` 作为标准 RGB 摄像头枚举和采集。

## 构建与安装

正常使用时直接在 Windows 主程序左下角点击“一键安装”，确认一次 UAC 即可；同一位置也可以卸载。以下命令仅用于开发和故障排查：

```powershell
powershell -ExecutionPolicy Bypass -File .\virtual_camera\scripts\Build-VirtualCamera.ps1
powershell -ExecutionPolicy Bypass -File .\virtual_camera\scripts\Install-VirtualCamera.ps1
```

第二条命令会弹出 UAC。安装脚本把自包含 x64 AOT 媒体源复制到 `C:\Program Files\Ant Mobile Camera\Virtual Camera`，注册 COM 源，并配置 `%ProgramData%\Ant Mobile Camera` 共享帧目录权限。

虚拟相机采用会话生命周期：启动 Windows 接收端后注册为 `Ant Mobile Camera`，关闭接收端后从设备列表移除。这样卸载程序时不会留下失效设备。

## 输出尺寸

接收端把手机真实采集尺寸写入 `%ProgramData%\Ant Mobile Camera\camera-v1.txt`，虚拟相机在创建媒体源时读取该文件，因此输出分辨率与手机采集分辨率一致（横屏 1280×720、竖屏 720×1280 等）。

## 尺寸变更需要重开采集句柄

Media Foundation 在消费者打开设备时协商一次媒体类型，之后不再改变。因此：

- 换分辨率或切横竖屏后，接收端会重建虚拟相机会话，强制 Windows Frame Server 丢弃缓存的旧媒体类型。
- **已经打开的 HALCON 采集句柄不会自动改变尺寸**，必须 `close_framegrabber` 后重新 `open_framegrabber` 才能生效。
- 接收端界面会在尺寸变化时给出提示，状态栏显示当前发布给虚拟相机的尺寸。

重建会短暂打断正在采集的句柄，这是 Media Foundation 媒体类型不能原地改变的限制；HALCON 重新打开设备后会取得手机真实尺寸。

## HDevelop 验证

```hdevelop
info_framegrabber ('MediaFoundation', 'device', Information, DeviceList)
* 在 DeviceList 中选择包含 Ant Mobile Camera 的条目
Device := DeviceList[0]
open_framegrabber ('MediaFoundation', 0, 0, 0, 0, 0, 0, \
                   'default', -1, 'default', -1, 'false', \
                   'default', Device, 0, -1, AcqHandle)
grab_image_start (AcqHandle, -1)
while (true)
    grab_image_async (Image, AcqHandle, -1)
    dev_display (Image)
endwhile
close_framegrabber (AcqHandle)
```

若电脑还有其他摄像头，不要固定使用 `DeviceList[0]`；应按返回项中的 `unique_name` 或显示名称筛选 `Ant Mobile Camera`。

## 输出约定

- Media Foundation 输出：RGB32，分辨率跟随手机真实采集尺寸，30 fps。
- 手机输入：BGR24，使用实际采集尺寸；支持 3840×2160、2268×4032、4032×2268 等手机高分辨率帧。单边上限 4096，总像素上限 4096×3072。
- 虚拟相机按比例缩放并黑边适配到输出尺寸，不拉伸画面。
- 手机断流时保持虚拟相机句柄有效并输出等待画面。
- 共享帧文件：`%ProgramData%\Ant Mobile Camera\frame-v2.bin`。
- 写入端与读取端都以 `FileShare.ReadWrite` 打开该文件；写入端独占会导致相机侧读帧失败、退回占位画面。

## 卸载

```powershell
powershell -ExecutionPolicy Bypass -File .\virtual_camera\scripts\Uninstall-VirtualCamera.ps1
```

卸载前关闭 HALCON、Windows 相机和接收端，避免 Frame Server 仍持有媒体源 DLL。
