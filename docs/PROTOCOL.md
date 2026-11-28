# Windows 端协议摘要

- 协议版本：`1.0`
- Windows 每两秒向 UDP `45888` 发送 `ant.discovery.request`。
- 手机以 `ant.discovery.response` 单播回复来源端口。
- 控制地址：`ws://设备地址:设备声明端口/control`。
- 所有命令使用唯一 `requestId` 关联响应。
- Windows 的画面放大缩小是本地预览功能，不发送摄像头变焦命令。

