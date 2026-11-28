# Windows 端协议摘要

- 协议版本：`1.0`
- Windows 每两秒向 UDP `45888` 发送 `ant.discovery.request`。
- 手机以 `ant.discovery.response` 单播回复来源端口。
- 控制地址：`ws://设备地址:设备声明端口/control`。
- 所有命令使用唯一 `requestId` 关联响应。
- Windows 的画面放大缩小是本地预览功能，不发送摄像头变焦命令。

## 命令

- `device.getCapabilities`：返回镜头、档位、方向与真实采集尺寸（`captureWidth` / `captureHeight`）。
- `camera.switch`：切换镜头，`{"lens": "back" | "front"}`。
- `camera.setResolution`：切换分辨率档位，`{"preset": "low" | "recommended" | "max"}`。
- `camera.setOrientation`：切换画面方向，`{"orientation": "portrait" | "landscape"}`；手机会按方向重开摄像头。
- `camera.setFlash`：设置补光，`{"mode": "off" | "auto" | "always" | "torch"}`。
- `camera.capture`：拍照，可选 `{"returnImage": true}` 返回 base64 图像。
- `stream.start` / `stream.stop`：启停 WebRTC 视频。
- `ping`：连通性探测。

## 手机主动事件

- `event.notify`（`event` 为 `frame.save`）：手机请求电脑保存当前画面。Windows 保存后用 `event.ack` 回执，`requestId` 与请求一致，`success` 表示是否真的写入了文件。

