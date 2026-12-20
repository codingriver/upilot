// SPDX-License-Identifier: MIT
using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotUiTraceProbe : MonoBehaviour
    {
        private int _value;
        public int Calls;
        public Exception Failure;
        public int Value
        {
            get => _value;
            [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
            set
            {
                Calls++;
                if (Failure != null) throw Failure;
                _value = value;
            }
        }
        public int OtherValue
        {
            get => _value;
            [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
            set { Calls++; if (Failure != null) throw Failure; _value = value; }
        }
        public int ThirdValue
        {
            get => _value;
            [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
            set { Calls++; if (Failure != null) throw Failure; _value = value; }
        }
    }
}
