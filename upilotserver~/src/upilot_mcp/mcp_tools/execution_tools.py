from __future__ import annotations

from typing import Annotated, Any

from pydantic import Field

from .. import mcp_stdio_server as runtime
from ..tool_registry import register_public_tool

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_call = runtime._log_tool_call
_log_tool_result = runtime._log_tool_result
_reject_write_if_unapproved = runtime._reject_write_if_unapproved


async def _run(name: str, arguments: dict[str, Any], call):
    _log_tool_call(name, arguments)
    rejected = _reject_write_if_unapproved(name)
    if rejected is not None:
        return rejected
    return _log_tool_result(name, _payload(await call()))


async def _run_readonly(name: str, arguments: dict[str, Any], call):
    _log_tool_call(name, arguments)
    return _log_tool_result(name, _payload(await call()))


@mcp.tool(description="管理执行 session。open 创建持久对象、词法 closure、异步操作、类型和事件订阅生命周期；status 返回活动异步任务、订阅、callback 计数及有界诊断；close 会解绑事件、取消协作式异步操作并使 closure/delegate 失效，最后释放变量和句柄。已开始的项目方法不能强制中断。")
async def execution_session(
    action: Annotated[str, Field(description="生命周期动作：open、status 或 close。")],
    sessionId: Annotated[str, Field(description="open 时留空；status/close 时传 open 返回的 opaque session ID。")] = "",
    title: Annotated[str, Field(description="open 的可选诊断标题。")] = "",
    ttlSec: Annotated[int, Field(description="open 的空闲 TTL 秒数；默认 600，硬上限 3600。")] = 600,
    maxHandles: Annotated[int, Field(description="session 可持有的最大对象/type/delegate handle 数；默认 256。")] = 256,
    maxDynamicTypes: Annotated[int, Field(description="session 可登记的最大动态类型数；默认 32。")] = 32,
    maxCallbacks: Annotated[int, Field(description="session 可登记的最大 callback/accessor 数；默认 64。")] = 64,
    maxAsyncOperations: Annotated[int, Field(description="session 最大活动异步操作数；默认 64，硬上限 256。")] = 64,
):
    args = locals().copy()
    return await _run("execution_session", args, lambda: _get_facade().execution_session(
        action=action, session_id=sessionId, title=title, ttl_sec=ttlSec,
        max_handles=maxHandles, max_dynamic_types=maxDynamicTypes, max_callbacks=maxCallbacks,
        max_async_operations=maxAsyncOperations,
    ))


@mcp.tool(description="执行 UPilot 自有 C# 子集 V2。支持 try/catch/finally/throw、引用捕获 closure、block/async lambda、Task/ValueTask await、实用级泛型推断、??/??=/typeof/nameof/default(T)、隐式数组及 rank 1–4 多维数组。逃逸 closure/async delegate 和事件订阅必须使用 persistent session；禁止 async void。源码不支持 named/ref/out 参数；这类调用使用结构化 unity_reflection_call。\n\n后端：interpret 执行完整 V2 AST；emit 是兼容 DynamicMethod 入口缓存且仍执行 AST；compiled 将可静态绑定的同步有限子集 lowering 为 Expression Tree delegate，不支持时执行前失败且不回退；auto 在业务执行前准备 Emit，仅准备不可用/失败时回到语义等价解释器；语法、取消、资源拒绝不降级，开始执行后绝不切换后端或重放，不自动选择 compiled。显式 emit/compiled 保持严格。\n\n默认 import 命名空间：System、UnityEngine、UnityEditor。\n\n完整预算字段（默认值/硬上限）：timeoutMs(3000/30000)、maxStatements(10000/100000)、maxLoopIterations(10000/100000)、maxCalls(1000/100000)、maxAllocations(1000/100000)、maxRecursion(64/256)、maxResultBytes(1048576/1048576)、maxAwaits(1000/100000)、maxArrayElements(100000/1000000)。\n\n错误恢复结构：error.detail 含 stage（parse/bind/policy/runtime/budget/cancelled）、sourceSpan、candidates、sideEffectsMayHaveOccurred、nextAction、cleanupDiagnostics。取消与预算失败不回滚且不得自动重试。cancel 后 finally 获得 100ms/256-statement 清理预算。\n\n固定 LRU：emit 256 键、compiled 128 键。resourceDiagnostics 中 EVAL_BACKEND_FALLBACK 记录执行前准备失败的有界原始原因，须读取实际 backendUsed 与结果/错误；EVAL_CACHE_EVICTED 为 warning，不授权重放；失败时诊断在 error.detail.resourceDiagnostics，不覆盖原始错误。resourceDiagnosticsDroppedCount 报告截断。unity_capabilities_get.execution.resources 返回实时统计。\n\nauto 后端缓存 key 包含 code、mode、imports，变更任一组件即改变缓存键。不依赖 Roslyn、DLL 加载或 Unity 编译 API。")
async def csharp_eval(
    code: Annotated[str, Field(description="要执行的一条表达式或受支持的 C# 子集语句块。")],
    mode: Annotated[str, Field(description="解析模式：auto、expression 或 statements。")] = "auto",
    sessionId: Annotated[str, Field(description="可选 persistent session；跨调用变量、handle、事件订阅或非内联结果需要它。")] = "",
    variables: Annotated[dict[str, Any] | None, Field(description="名称到普通 JSON 或显式 TypedValue 的输入变量映射。")] = None,
    imports: Annotated[list[str] | None, Field(description="允许参与类型解析的命名空间列表；不会加载程序集。")] = None,
    executionBackend: Annotated[str, Field(description="执行后端：auto、interpret、emit 或 compiled；compiled 仅接受可静态绑定的同步子集且不静默回退；代码开始执行后不会切换后端重放。")] = "auto",
    limits: Annotated[dict[str, Any] | None, Field(description="可选整数预算；省略字段使用默认值，显式非法值拒绝而不截断。timeoutMs=1..30000；maxStatements/maxLoopIterations/maxCalls/maxAllocations/maxAwaits=1..100000；maxRecursion=1..256；maxArrayElements=1..1000000；maxResultBytes=1024..1048576。")] = None,
    resultMode: Annotated[str, Field(description="结果编码：auto、inline 或 handle；handle 结果需要 session。")] = "auto",
):
    args = locals().copy()
    return await _run("csharp_eval", args, lambda: _get_facade().csharp_eval(
        code=code, mode=mode, session_id=sessionId, variables=variables, imports=imports,
        execution_backend=executionBackend, limits=limits, result_mode=resultMode,
    ))


@mcp.tool(description="只读验证 UPilot C# 子集源码，不执行代码。interpret 检查词法/语法；emit 接受完整 V2 Eval AST（含 lambda/closure/await）并检查缓存的运行时能力，不套用动态类型方法体的同步限制；compiled 额外完成静态绑定、Expression Tree lowering 与 delegate 编译。不会调用 getter、构造器、用户转换或业务方法，预检成功不保证运行成功。compiled 预检共用 128 键 LRU；resourceDiagnostics 中 EVAL_CACHE_EVICTED 是成功 warning，不是验证失败，无需重试；resourceDiagnosticsDroppedCount 报告截断。")
async def csharp_validate(
    code: Annotated[str, Field(description="要验证的一条表达式或 C# 子集语句块。")],
    mode: Annotated[str, Field(description="解析模式：auto、expression 或 statements。")] = "auto",
    backend: Annotated[str, Field(description="验证目标：interpret、emit 或 compiled。")] = "interpret",
    imports: Annotated[list[str] | None, Field(description="参与类型解析的命名空间列表；不会加载程序集。")] = None,
    variableTypes: Annotated[dict[str, str] | None, Field(description="compiled 验证使用的变量名到 CLR 类型名映射，不传业务对象。")] = None,
):
    args = locals().copy()
    return await _run_readonly("csharp_validate", args, lambda: _get_facade().csharp_validate(
        code=code, mode=mode, backend=backend, imports=imports, variable_types=variableTypes,
    ))


@mcp.tool(description="根据结构化 spec 使用 Reflection.Emit 创建 session 绑定的临时 CLR Type。\n\nSpec 完整字段：typeName、visibility(public/internal)、baseType、interfaces、isSealed、bodyBackend(interpret/compiled)；fields[name/typeName/visibility(isStatic/isReadonly)]；properties[name/typeName/visibility/hasGetter/hasSetter/backingField/getterBody/setterBody/bodyBackend]；constructors[visibility/parameters/baseConstructorParameterTypeNames/baseArgumentNames/body/bodyBackend]；methods[name/returnType/parameters/visibility(isStatic/isVirtual/isFinal)/implements/overrides/body/bodyBackend/callbackHandle/callbackPolicy]。成员 bodyBackend 覆盖类型默认值。\n\ninterpret body 使用支持 try/catch/finally、泛型和 rank 1–4 数组的同步 V2 profile；compiled body 在类型发布前直接 lowering，边界外节点失败且不回退。两者都拒绝 lambda/closure/await/async。\n\nCallback policy：exceptionMode(isolate 返回默认值 / propagate 用 ExceptionDispatchInfo 重抛原始异常堆栈)、maxInvocations(默认10000/上限100000)、maxReentrancy(默认8/上限64/ThreadStatic)、diagnosticsCapacity(默认32/上限128)。非 callback 方法始终 propagate。\n\ncachePolicy 仅支持 specHash，Server 自动计算 spec SHA-256。缓存命中跨 session 复用同一 Engine 的 CLR Type，实例与 callback 状态仍隔离。未提供 constructors 时生成公开无参构造器，要求基类也有无参构造。\n\nDomain 固定 256 次生成配额，DefineType 开始后失败不退还；满额仍可命中已有类型。超限返回 EMIT_DOMAIN_TYPE_LIMIT_EXCEEDED；Session 提前预留 type/instance 槽，超限返回 SESSION_LIMIT_EXCEEDED。失败后的 EMIT_GENERATION_SLOT_CONSUMED 位于 error.detail.resourceDiagnostics，不覆盖原始错误。compiled 缓存淘汰可随成功响应返回 EVAL_CACHE_EVICTED warning，不得因此重试。关闭 session、重连不释放类型配额，不自动 Reload。\n\n仅支持 Editor/JIT，不保存/加载 DLL、不接受 raw IL、不替换已有程序集方法、不降级到源码编译。REFLECTION_EMIT_UNAVAILABLE 时应改用 unity_reflection_call 或项目现有编译类型。")
async def reflection_emit_type(
    sessionId: Annotated[str, Field(description="必填 persistent session ID；type/instance/callback/accessor 生命周期绑定到该 session。")],
    spec: Annotated[dict[str, Any], Field(description="动态类型结构化 spec：typeName、base/interfaces、fields/properties/constructors/methods 及受限同步 body。")],
    cachePolicy: Annotated[str, Field(description="缓存策略；V2 使用 specHash，同一 Domain 只复用 canonical spec 对应的 CLR Type。")] = "specHash",
    nameConflictPolicy: Annotated[str, Field(description="同名不同 spec 策略：reject 或 hashSuffix。")] = "reject",
    createInstance: Annotated[bool, Field(description="是否立即创建绑定当前 session 的实例并返回 instanceHandle。")] = False,
    constructorArguments: Annotated[list[Any] | None, Field(description="createInstance=true 时使用的普通 JSON 或 TypedValue 构造参数。")] = None,
):
    args = locals().copy()
    return await _run("reflection_emit_type", args, lambda: _get_facade().reflection_emit_type(
        session_id=sessionId, spec=spec, cache_policy=cachePolicy,
        name_conflict_policy=nameConflictPolicy, create_instance=createInstance,
        constructor_arguments=constructorArguments,
    ))


@mcp.tool(description="递归查看 execution_session 对象 handle 的字段/属性，返回 .root JSON 树和 .text 文本。必须显式 allowUserCode=true；该参数确认已授权的可信对象执行范围，不另授予项目写权限。\n\n展开会执行属性 getter、集合枚举器、ToString/IFormattable，以及可能的静态类型初始化代码；这些代码可有副作用或阻塞 Unity 主线程。不是纯只读、幂等调用或沙箱。深度/节点数量仅限制遍历量，等待超时、取消和关闭 session 均不能强制中断已开始的同步代码；结果未知时不得自动重放。\n\nUnity 值类型默认叶子摘要，expandUnityValueTypes=true 时展开字段；Delegate/Assembly/Module/MemberInfo 默认摘要，expandReflectionTypes=true 时展开。includeTypeNames 控制文本类型注记，JSON 类型始终保留。ignoreTypes 与内置跳过集取并集。索引器、const 和特殊字段跳过，循环引用有标记。成员读取失败记录错误节点并输出含原始堆栈的红色 Console 日志，不静默返回 null；根集合枚举或格式化失败可使请求失败。outputFormat 指定首选视图，两种视图仍同时返回。maxDepth 上限 64、maxFieldsPerNode 上限 500、maxTotalNodes 上限 20000。")
async def csharp_object_dump(
    sessionId: Annotated[str, Field(description="persistent execution session ID。")],
    handle: Annotated[str, Field(description="来自 session 的对象 handle（如 csharp_eval resultMode=handle 返回的 handle）。")],
    allowUserCode: Annotated[bool, Field(description="必须显式 true：确认在已有授权范围内对可信对象执行 getter、集合枚举、格式化及可能的静态初始化代码。不是只读或沙箱；深度/节点限制无法中断阻塞代码。")] = False,
    maxDepth: Annotated[int, Field(description="最大递归深度，默认 3（0 不展开子对象，上限 64）。")] = 3,
    maxFieldsPerNode: Annotated[int, Field(description="每个对象节点最多展开的字段数，默认 100（上限 500）。")] = 100,
    maxTotalNodes: Annotated[int, Field(description="全局最大节点数限制防膨胀，默认 5000（上限 20000）。")] = 5000,
    includeStatic: Annotated[bool, Field(description="是否包含静态字段/属性；默认 false。")] = False,
    includeTypeNames: Annotated[bool, Field(description="是否在 .text 中显示 (Type) 和 (DeclaredType -> RuntimeType) 类型注记；默认 false。.root 中的 declaredType/runtimeType 始终保留。")] = False,
    expandUnityValueTypes: Annotated[bool, Field(description="是否递归展开常见 Unity 值类型；默认 false，仅返回有界叶子摘要。")] = False,
    expandReflectionTypes: Annotated[bool, Field(description="是否递归展开 Delegate、Assembly、Module、MemberInfo 等反射基础类型；默认 false，仅返回有界摘要，普通成员值不受影响。")] = False,
    ignoreTypes: Annotated[list[str] | None, Field(description="不展开子字段的完整类型名列表，如 ['System.String', 'UnityEngine.Vector3']；匹配时仅显示类型名。")] = None,
    outputFormat: Annotated[str, Field(description="输出格式：json 返回结构化树，text 返回缩进文本。默认 json。")] = "json",
    indentation: Annotated[str, Field(description="text 模式缩进字符串，默认两个空格。")] = "  ",
):
    args = locals().copy()
    return await _run("csharp_object_dump", args, lambda: _get_facade().csharp_object_dump(
        session_id=sessionId, handle=handle, allow_user_code=allowUserCode, max_depth=maxDepth,
        max_fields_per_node=maxFieldsPerNode, max_total_nodes=maxTotalNodes,
        include_static=includeStatic, include_type_names=includeTypeNames,
        expand_unity_value_types=expandUnityValueTypes,
        expand_reflection_types=expandReflectionTypes,
        ignore_types=ignoreTypes,
        output_format=outputFormat, indentation=indentation,
    ))


@mcp.tool(description="显式 opt-in 的完整 C# 临时诊断模块；与受限 Eval/Emit 分开。通过 Unity 自带 AssemblyBuilder 编译单个完整源码，在 .upilot 非导入目录保存。固定入口 public static string 或 Task<string> Run(DiagnosticModuleContext, string argsJson)。compile 返回原编译身份，status 只观察，run 仅调用一次，close 收尾；不重发。必须复用精确 session、project/domain/play-session。无新增依赖，不安装编译器；配置了 Analyzer/Generator 或缺既有元数据读取能力时明确拒绝。旧 DLL 驻留至 Domain Reload，不承诺沙箱、物理卸载、回滚或强制停止同步/异步代码。只有登记到 context 的资源保证由此入口收尾。首次实际支持仍须现场验收。")
async def diagnostic_module(
    action: Annotated[str, Field(description="compile、run、status 或 close；默认 status 不编译、不加载、不运行。")] = "status",
    sessionId: Annotated[str, Field(description="精确 owning execution_session ID。")] = "",
    moduleId: Annotated[str, Field(description="1-64 字符逻辑模块 ID；新 revision 只替换该模块入口。")] = "",
    source: Annotated[str, Field(description="一个完整普通 C# 源码，最多 1 MiB；仅 compile 使用。")] = "",
    entryType: Annotated[str, Field(description="候选 Assembly 内入口类型的精确全名；不使用全局类型缓存。")] = "",
    argsJson: Annotated[str, Field(description="传给 Run 的有限 JSON 文本，最多 1 MiB。")] = "{}",
    expectedProjectPath: Annotated[str, Field(description="status 返回的精确当前工程路径。")] = "",
    expectedDomainGeneration: Annotated[str, Field(description="status 返回的 execution session 域身份字符串；不使用 Bridge sessionId。")] = "",
    expectedPlaySessionId: Annotated[str, Field(description="status 返回的 PlayMode 现场身份；模式退出/切换后旧入口失效。")] = "",
    referenceTypeNames: Annotated[list[str] | None, Field(description="最多 32 个已加载引用类型的精确全名；不接受外部 DLL 路径、不自动解析依赖图。")] = None,
    allowFullCSharp: Annotated[bool, Field(description="修改动作必须显式 true；运行的是可信代码，不是真正安全沙箱。")] = False,
):
    args = locals().copy()
    return await _run("diagnostic_module", args, lambda: _get_facade().diagnostic_module(
        action=action, session_id=sessionId, module_id=moduleId, source=source,
        entry_type=entryType, args_json=argsJson, expected_project_path=expectedProjectPath,
        expected_domain_generation=expectedDomainGeneration,
        expected_play_session_id=expectedPlaySessionId, reference_type_names=referenceTypeNames,
        allow_full_csharp=allowFullCSharp,
    ))


for _name in ("execution_session", "csharp_validate", "csharp_eval", "reflection_emit_type", "csharp_object_dump", "diagnostic_module"):
    register_public_tool(
        _name,
        public_handler=globals()[_name],
        facade_method=_name,
        category="execution",
        destructive=_name != "csharp_validate",
        idempotent=_name == "csharp_validate",
        requires_write_access=_name != "csharp_validate",
        play_mode_policy="allowed",
        feature="core",
        timeout_ms=60000 if _name == "csharp_object_dump" else 35000,
        capability_requirements=("unity-bridge", "execution-core"),
    )
