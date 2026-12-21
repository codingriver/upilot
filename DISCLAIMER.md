# Disclaimer

## 中文

UPilot 通过 AI Agent 与 Unity Editor 交互。使用者负责确认 Agent 连接的 Unity 项目、授予的权限以及提交给 Agent 的提示和上下文。Agent 生成的代码、建议及操作结果可能不完整或不符合项目需求，应在使用前检查和验证。

UPilot 工具可能读取、创建、覆盖或删除项目内容，并可运行测试、构建和其他获授权的操作。执行前请核对目标并妥善保存项目。任何软件工具都不能替代项目备份、代码审查和变更验证。

UPilot 默认在本机回环地址提供 MCP 服务。所用 Agent 客户端如何保存或处理请求、提示词、项目上下文及代码，取决于对应客户端、服务商和其适用的隐私条款。UPilot 本身需要连接 GitHub 获取公开发布信息和资产，准备 Python 运行时或依赖时还会连接 Astral 和 PyPI。网络服务是否可用以及它们的数据处理方式由各服务提供者决定。

UPilot 按 [MIT License](LICENSE.md) 提供，按“现状”提供，不作明示或默示保证，包括但不限于适销性、特定用途适用性和不侵权保证。在适用法律允许的范围内，Codingriver 和贡献者不对因使用软件或无法使用软件而产生的索赔、损害或其他责任负责。此说明不限制适用法律规定不能排除的权利或责任。

Unity、各 Agent 产品和其他第三方名称或商标分别属于其权利人。UPilot 与这些产品或权利人无隶属、认可或赞助关系，除非另有明确说明。仓库中第三方组件的来源和许可见 [NOTICE.md](NOTICE.md)，其各自许可继续适用于对应组件。

## English

UPilot connects AI agents to the Unity Editor. You are responsible for selecting the Unity project, reviewing granted permissions, and deciding what prompts and project context to provide to an agent. Agent-generated code, recommendations, and actions may be incomplete or unsuitable for your project. Review and verify them before use.

UPilot tools can read, create, overwrite, or delete project content and can run tests, builds, and other authorized operations. Confirm targets and preserve your project before execution. No software tool replaces project backups, code review, or verification of changes.

By default, UPilot exposes its MCP service on a local loopback address. How an agent client stores or processes requests, prompts, project context, and code depends on that client, its provider, and their applicable privacy terms. UPilot connects to GitHub for public release information and assets. Preparing Python or installing dependencies also connects to Astral and PyPI. Availability and data handling for these external services are controlled by their providers.

UPilot is provided under the [MIT License](LICENSE.md), "as is," without express or implied warranties, including warranties of merchantability, fitness for a particular purpose, and noninfringement. To the extent permitted by applicable law, Codingriver and contributors are not liable for claims, damages, or other liability arising from use of, or inability to use, the software. This statement does not limit rights or liabilities that cannot be excluded by applicable law.

Unity, agent products, and other third-party names and marks belong to their respective owners. UPilot is not affiliated with, endorsed by, or sponsored by those products or owners unless expressly stated. Third-party components and their licenses are listed in [NOTICE.md](NOTICE.md), and their respective licenses continue to govern those components.
