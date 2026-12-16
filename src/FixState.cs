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
    /// 全局修复状态。渲染线程与更新线程都会访问，字段使用 volatile / Interlocked。
    /// </summary>
    internal static class FixState
    {
        // Game.Rendering.UndergroundPass/ComputeFlags 的真实枚举值（反编译得出）
        internal const int FadeCameraColor = 1;
        internal const int FadeNearSurface = 2;
        internal const int EmphasizeCustomColor = 4;

        private static int s_Mode = (int)FixMode.Disabled;

        internal static volatile bool SuppressContour;
        internal static int Switches;

        internal static FixMode Mode
        {
            get { return (FixMode)Thread.VolatileRead(ref s_Mode); }
        }

        internal static FixMode Cycle()
        {
            int next = (Thread.VolatileRead(ref s_Mode) + 1) % 3;
            Interlocked.Exchange(ref s_Mode, next);
            Interlocked.Increment(ref Switches);
            return (FixMode)next;
        }

        /// <summary>
        /// 由 Transpiler 注入到 Execute 的 ldc.i4.5 之后。
        /// 无损模式只裁掉 FadeCameraColor，保留 EmphasizeCustomColor。
        /// </summary>
        internal static int SanitizeFlags(int flags)
        {
            if (s_Mode == (int)FixMode.Lossless)
            {
                return flags & ~FadeCameraColor;
            }
            return flags;
        }

        internal static string Describe(FixMode mode)
        {
            switch (mode)
            {
                case FixMode.Lossless:
                    return "无损修复模式（保留隧道/地铁/管网几何，仅屏蔽等高线 Compute 与全屏颜色衰减）";
                case FixMode.Disabled:
                    return "完全禁用通道模式（跳过整个 UndergroundPass.Execute）";
                default:
                    return "原生模式（不干预游戏渲染）";
            }
        }
    }
}


