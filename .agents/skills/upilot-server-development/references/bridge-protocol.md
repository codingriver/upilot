# Bridge 消息

按[认证顺序](../../upilot-runtime-development/references/bridge-bootstrap.md)对照 server.py、connection/controller.py、bootstrap_receipt 和 dispatcher。分片解码验证多字节边界，匹配请求、工程、连接代次与活动会话。ACK 绑定已保存的完整 bootstrap。Editor 事实按生产者 epoch 与序号接收。

检查发送前失败、已发送无回执、迟到旧会话、认证失败、重载和普通网络重连。仅按协议允许的只读调用恢复，未知写入保留原请求。测试见 test_bridge_frame_boundaries.py、test_request_origin.py 与 test_editor_freshness.py。
