# 队列和服务维护

按[维护契约](../../upilot-runtime-development/references/service-maintenance.md)对照 queue_service、queue_bulk、queue_audit、maintenance_admission 和 status_service。预览绑定目标、操作、理由、工程和确认令牌。force_clear_all 在原 60 秒预算内协作停止冻结项，force_clear_status 查询原 requestId。后续新任务不得被捎带停止。失败或不支持不触发重启。

软重启等待已有任务自然结束、保留准入后再次核对空闲，硬重启由显式维护请求进入 Manager。验证身份变化、旧 Bridge、同 ID 不同模式、超时、迟到完成与重复请求。选 test_queue_bulk.py、test_queue_cleanup.py 和 test_restart_modes.py。
