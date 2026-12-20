using System;
namespace CodingRiver.UPilot
{
    /// <summary>声明供 Case 独立计数的项目托管成员；解析时不调用 Provider 的构造器或安装回调。</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple=true, Inherited=false)]
    public sealed class UPilotFlowTraceTargetAttribute : Attribute
    {
        public string Key { get; }
        public UPilotFlowTraceTargetAttribute(string key) { Key=key; }
    }
}
