using System;
using UnityEngine;

namespace CodingRiver.UPilot.Tests.Automation
{
    public enum AutomationCapabilityMatrixChoice { Baseline, Changed }

    /// <summary>Native serialization callbacks are observed independently of Step result records.</summary>
    public sealed class AutomationCapabilityMatrixProbe : MonoBehaviour
    {
        public bool booleanValue;
        public int integer32 = 7;
        public long integer64 = 9007199254740993L;
        public float fraction = .25f;
        public double preciseFraction = .125;
        public string text = "baseline";
        public AutomationCapabilityMatrixChoice choice;
        public Vector2 vector2 = new(1, 2);
        public Vector3 vector3 = new(1, 2, 3);
        public Vector4 vector4 = new(1, 2, 3, 4);
        public Color color = Color.white;
        public Quaternion rotation = Quaternion.identity;
        public UnityEngine.Object reference;

        [NonSerialized] public int validationCalls;
        [NonSerialized] public int enableCalls;
        [NonSerialized] public int disableCalls;
        [NonSerialized] public int clrGetterCalls;
        [NonSerialized] public int clrSetterCalls;
        [NonSerialized] public bool rewriteInteger;

        public int ClrProperty
        {
            get { clrGetterCalls++; return integer32; }
            set { clrSetterCalls++; integer32 = value; }
        }

        public bool ThrowingClrProperty
        {
            get { clrGetterCalls++; throw new InvalidOperationException("A serialized query must never call this getter."); }
        }

        private void OnValidate()
        {
            validationCalls++;
            if (rewriteInteger && integer32 > 10) integer32 = 10;
        }

        private void OnEnable() => enableCalls++;
        private void OnDisable() => disableCalls++;
    }
}
