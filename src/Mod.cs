using System;
using Colossal.Logging;
using Game;
using Game.Modding;
using HarmonyLib;

namespace IrisTunnelPassFix
{
    /// <summary>
    /// IrisTunnelPassFix 入口。
    /// 针对 Intel Iris Xe / D3D11 下建造模式白屏/黄屏的兼容性修复：
    /// 默认完全禁用 UndergroundPass；可用 F8 切到安全直绘模式，
    /// 绕开原生 Compute，用去光照覆盖材质分色重绘地下隧道/地铁/管网。
    /// </summary>
    public sealed class Mod : IMod
    {
        private static ILog s_Log;
        private Harmony m_Harmony;

        internal static ILog Log
        {
            get
            {
                if (s_Log == null)
                {
                    s_Log = LogManager.GetLogger("IrisTunnelPassFix");
                }
                return s_Log;
            }
        }

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info("IrisTunnelPassFix 正在加载，默认策略: " + FixState.Describe(FixState.Mode));

            try
            {
                m_Harmony = new Harmony(TunnelPassPatches.Id);
                TunnelPassPatches.Apply(m_Harmony);
                TunnelPassPatches.EnsureMaterials();

                updateSystem.UpdateAt<HotkeySystem>(SystemUpdatePhase.MainLoop);
                Log.Info("F8 热键系统已注册（MainLoop 阶段）。循环顺序：完全禁用 -> 安全直绘 -> 原生。");
            }
            catch (Exception ex)
            {
                Log.Error("加载失败: " + ex);
            }
        }

        public void OnDispose()
        {
            try
            {
                if (m_Harmony != null)
                {
                    TunnelPassPatches.Revert(m_Harmony);
                    m_Harmony = null;
                }
                Log.Info("IrisTunnelPassFix 已卸载，累计切换 " + FixState.Switches + " 次。");
            }
            catch (Exception ex)
            {
                Log.Warn("卸载时出错: " + ex.Message);
            }
        }
    }
}
