using System;
using Game;
using UnityEngine;
using UnityEngine.InputSystem;

namespace IrisTunnelPassFix
{
    /// <summary>
    /// 每帧在 MainLoop 阶段监听 F8，循环切换三种修复模式。
    /// 使用 GameSystemBase 是为了接入游戏自身的 UpdateSystem 调度。
    /// </summary>
    internal sealed class HotkeySystem : GameSystemBase
    {
        private bool m_LastPressed;

        public HotkeySystem() { }

        protected override void OnUpdate()
        {
            // 在主线程确保覆盖材质已创建，渲染回调中不创建任何 UnityEngine.Object。
            TunnelPassPatches.EnsureMaterials();

            bool pressed = ReadLegacyInput();
            if (!pressed)
            {
                pressed = ReadNewInput();
            }

            // 边沿检测：按住 F8 只切换一次
            bool justPressed = pressed && !m_LastPressed;
            m_LastPressed = pressed;
            if (!justPressed)
            {
                return;
            }

            FixMode mode = FixState.Cycle();
            Mod.Log.Info("[F8] 已切换模式 -> " + FixState.Describe(mode));
        }

        private static bool ReadLegacyInput()
        {
            try
            {
                return Input.GetKeyDown(KeyCode.F8);
            }
            catch (Exception)
            {
                // 游戏使用新输入系统时将抛出 InvalidOperationException，交由下面的后备方案处理
                return false;
            }
        }

        private static bool ReadNewInput()
        {
            try
            {
                Keyboard keyboard = Keyboard.current;
                return keyboard != null && keyboard.f8Key.wasPressedThisFrame;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
