using System;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using NativeInputSystem = UnityEngine.InputSystem.InputSystem;

namespace CodingRiver.UPilot.Flow.Providers.InputSystem
{
    internal interface IInputSystemBackend
    {
        Keyboard Keyboard { get; }
        Mouse Mouse { get; }
        void SetUpFixture();
        void CreateDevices();
        void PressKey(Key key);
        void SendText(string text);
        void TearDownFixture();
    }

    internal sealed class NativeInputSystemBackend : IInputSystemBackend
    {
        private readonly InputTestFixture _fixture = new InputTestFixture();
        private KeyboardState _keyboardState;

        public Keyboard Keyboard { get; private set; }
        public Mouse Mouse { get; private set; }

        public void SetUpFixture() => _fixture.Setup();

        public void CreateDevices()
        {
            Keyboard = NativeInputSystem.AddDevice<Keyboard>();
            Mouse = NativeInputSystem.AddDevice<Mouse>();
            Mouse?.MakeCurrent();
            Keyboard?.MakeCurrent();
            if (Keyboard == null || Mouse == null)
                throw new InvalidOperationException("InputSystem did not create both requested keyboard and mouse devices.");
            _keyboardState = new KeyboardState();
        }

        public void PressKey(Key key)
        {
            _keyboardState.Press(key);
            NativeInputSystem.QueueStateEvent(Keyboard, _keyboardState);
            NativeInputSystem.Update();
            _keyboardState.Release(key);
            NativeInputSystem.QueueStateEvent(Keyboard, _keyboardState);
            NativeInputSystem.Update();
        }

        public void SendText(string text)
        {
            foreach (char character in text)
            {
                NativeInputSystem.QueueTextEvent(Keyboard, character);
                NativeInputSystem.Update();
            }
        }

        public void TearDownFixture()
        {
            try
            {
                _fixture.TearDown();
            }
            finally
            {
                Keyboard = null;
                Mouse = null;
                _keyboardState = default;
            }
        }
    }
}
