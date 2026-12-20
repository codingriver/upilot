# 进程、端口和退出

Manager 的 StopTargets、StopProtection、MacStop 与 UPilotDarwinProcessEvidence 对照 Server process_identity、darwin_process 和 managed_stop。按工程绝对路径、启动入口、PID、创建时间与实际监听端口绑定原进程，区分进程存在、请求送达、退出与端口释放。身份不确定时保留证据，禁止按 PID 或端口猜测所有者。

Windows 检查进程复用、外部监听和缺少退出回执。Darwin 检查受管凭据、原期限内丢失 HTTP 应答、Bridge 先退出及挂起 worker。见[Darwin 运行说明](../../../../upilotserver~/deploy/MACOS.md#running-from-source-and-stopping-a-managed-worker)。独立候选 ZIP 与 Python 服务各有证据范围，分别选 [Mac 安装测试](../../../../Tests~/MacDistribution.Tests~/README.md)、test_darwin_process.py、test_managed_stop.py 和真实 Editor 验收。

## Darwin 只读身份

复合查询前后核对同一进程创建身份、可执行文件真实路径、argv 原始边界和 IPv4/IPv6 监听者。遵守 POSIX 大小写，区分通配地址与目标监听。权限不足、句柄消失或读取不完整时保留未知。工作线程沿用原预算，分别验证 Python、原生 ABI 和真实 Unity Mono。

保留现存两种时间编码，不能统一改成FILETIME：Bridge/Python wire使用FILETIME，值为 `(unixSeconds + 11644473600) * 10000000 + microseconds * 10`；Manager的 `ServerProcessIdentity.createdAt`、`*CreatedAtTicks` 和Stop/Recovery receipt仍使用.NET ticks，值为 `unixSeconds * 10000000 + microseconds * 10 + 621355968000000000`。边界显式转换，两种原始long禁止直接比较；Windows旧记录不迁移。用整数checked运算，校验 `0 <= microseconds < 1000000`，新增转换回归。Darwin各消费者取同一native微秒来源，避免与不同精度的Process.StartTime混比。路径使用真实路径语义，保留POSIX大小写区分；argv用真实数组，展示command line只作日志。

仅对 Manager 已受理的操作按原身份提交受管停止。凭据仅随子进程环境传入，在 Editor 会话内跨换域保存，不进入命令行、URL、日志与持久记录。进程退出和端口释放都需要证据。新 Editor 或缺少凭据时由原所有者处理。测试断开、应答丢失、延迟接收、无关监听者与重启前身份变化。按平台分别保存操作及回执，Mac 无法沿用 Windows 持久句柄。
