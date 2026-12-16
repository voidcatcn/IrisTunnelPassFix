using System;
using Colossal.Logging;
using Game;
using Game.Modding;
using HarmonyLib;

namespace IrisTunnelPassFix
{
    /// <summary>
    /// IrisTunnelPassFix 入口。
    /// 针对 Intel Iris Xe / DX12 下建造模式白屏/黄屏的“无损”兼容性修复：
    /// 保留地下隧道、地铁与管网的几何可见性，仅拦截引发全屏 NaN 溢出的全屏 Compute 分支。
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

                updateSystem.UpdateAt<HotkeySystem>(SystemUpdatePhase.MainLoop);
                Log.Info("F8 热键系统已注册（MainLoop 阶段）。按 F8 循环切换模式。");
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
