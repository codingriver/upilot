using System;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 资产审计子页面的最小公共契约。
    /// </summary>
    public interface IAuditPage : IDisposable
    {
        AuditPageId PageId { get; }
        AuditMode Mode { get; }
        AuditResultSet CurrentResult { get; }
        bool IsRunning { get; }
        Action RepaintRequested { get; set; }
        void Draw(float height);
    }
}
