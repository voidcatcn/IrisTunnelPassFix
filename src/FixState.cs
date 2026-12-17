using System.Threading;

namespace IrisTunnelPassFix
{
    /// <summary>通道修复的三种运行模式。</summary>
    internal enum FixMode
    {
        Lossless = 0,
        Disabled = 1,
        Native = 2
    }

    /// <summary>
    /// 全局修复状态。渲染线程与更新线程都会访问，字段使用 Thread.VolatileRead / Interlocked。
    /// 默认保持“完全禁用通道”，这是已经实机确认不会黄屏的保守基线。
    /// </summary>
    internal static class FixState
    {
        private static int s_Mode = (int)FixMode.Disabled;

        internal static int Switches;

        internal static FixMode Mode
        {
            get { return (FixMode)Thread.VolatileRead(ref s_Mode); }
        }

        /// <summary>
        /// F8 循环：完全禁用 -> 安全直绘 -> 原生 -> 完全禁用。
        /// 从默认的禁用状态按一次即可进入修复模式，不必先经过可能黄屏的原生模式。
        /// </summary>
        internal static FixMode Cycle()
        {
            FixMode next;
            switch (Mode)
            {
                case FixMode.Disabled:
                    next = FixMode.Lossless;
                    break;
                case FixMode.Lossless:
                    next = FixMode.Native;
                    break;
                default:
                    next = FixMode.Disabled;
                    break;
            }

            Interlocked.Exchange(ref s_Mode, (int)next);
            Interlocked.Increment(ref Switches);
            return next;
        }

        internal static string Describe(FixMode mode)
        {
            switch (mode)
            {
                case FixMode.Lossless:
                    return "安全直绘模式（绕过原生 Compute，使用去光照覆盖材质分色重绘地下隧道/地铁/管网）";
                case FixMode.Disabled:
                    return "完全禁用通道模式（跳过整个 UndergroundPass.Execute，消除黄屏）";
                default:
                    return "原生模式（不干预游戏渲染，可能触发黄屏，仅用于对比验证）";
            }
        }
    }
}
