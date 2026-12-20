using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>可选 UGUI 程序集提供真实实现，审计主程序集无需引用 Unity.ugui。</summary>
    public interface IAuditUiProvider
    {
        bool IsImage(Component component);
        bool IsText(Component component);
        bool TryReadText(Component component, out string text);
    }
    public static class AuditUiAccess
    {
        public static IAuditUiProvider Provider { get; set; }
        public static bool IsImage(Component component) => Provider != null && Provider.IsImage(component);
        public static bool IsText(Component component) => Provider != null && Provider.IsText(component);
        public static bool TryReadText(Component component, out string text)
        {
            text = null;
            return Provider != null && Provider.TryReadText(component, out text);
        }
    }
}
