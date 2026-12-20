# 编译回执

依[写入流程](../../../../skills/upilot-mcp/references/editor-operations.md)登记已保存的一批 C#、asmdef、asmref 或 rsp。保留原 writeBatchId、创建时间、compileRequestId、owner 和成员。对照[编译阶段](../../upilot-runtime-development/references/compile-writebatch.md)验证持久化终态、错误读回、关联和原期限。只完成编译回调或进入成员表均不足以确认成功。

记录开始和结束的源码与导入输入清单，说明并行变更及影响。哈希是诊断数据，不能单独代替原编译证据。未更改编译输入时按相应文档或脚本检查。
