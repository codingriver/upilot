# Python Server 发布

UPM 包提供 Python Server 源码、`run_upilot_mcp.py` 入口和含哈希的运行依赖锁。Windows x64、macOS Intel 和 Apple Silicon 共用这份依赖锁，使用 CPython 3.11–3.14。

`发布版本` 工作流准备版本和 tag，并触发 `Publish UPilot Python Server Release`。下游工作流验证三个平台上的四个 Python 版本，覆盖锁定 wheel 安装、`pip check`、依赖导入和入口的 `--version`。

`write_python_release.py` 比对包内依赖锁与 uv 的锁定导出，在 `upilotserver~/dist/` 生成两个 Release 资产：

- `manifest.json` 记录 UPM 与 Server 版本、更新协议 2、tag 提交和依赖锁的字节数与 SHA-256。
- `requirements-runtime.lock` 是 UPM 包内同名依赖锁的原样副本。

旧版 Windows 独立服务用户可以通过 Unity Package Manager 升级 UPilot，再准备 Python 环境。独立 macOS 候选包的非发布验证见 [MACOS.md](MACOS.md)。发布核验步骤见 [发布手册](../../.agents/skills/upilot-development/references/release-workflow.md)。
