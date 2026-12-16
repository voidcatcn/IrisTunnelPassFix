using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace IrisTunnelPassFix
{
    /// <summary>
    /// 针对 Game.Rendering.UndergroundPass 的精确拆步补丁。
    ///
    /// 反编译结论（Game.dll / Cities Skylines II）：
    ///   Execute(CustomPassContext ctx) 内部有三个彼此独立的阶段：
    ///     1) contourLinesOn 为真时：RenderTerrainSurfaceCBT 把地形高度写进 customColorBuffer，
    ///        随后 DispatchCompute(m_ContourPassKernel) 生成等高线并直接写入 cameraColorBuffer。
    ///     2) 用 RendererListDesc（Tunnel / Marker / Pipeline / SubPipeline 层）绘制地下几何，
    ///        目标为 customColorBuffer + customDepthBuffer。
    ///     3) DispatchCompute(m_UndergroundPassKernel) 把地下几何合成回 cameraColorBuffer，
    ///        ComputeFlags = undergroundOn ? 5 : 0（5 = FadeCameraColor | EmphasizeCustomColor）。
    ///
    /// 第 1、3 阶段的 color fade 是全屏运算，在 Intel Iris Xe / DX12 上最容易把 NaN 放大为白屏；
    /// 第 2 阶段才是玩家想保留的地下透视内容。因此这里只拦截 1 与 3 的全屏部分。
    /// </summary>
    internal static class TunnelPassPatches
    {
        private const string PassTypeName = "Game.Rendering.UndergroundPass";
        private const string ViewTypeName = "Game.Rendering.UndergroundViewSystem";
        private const string HarmonyId = "dev.voidcatcn.iristunnelpassfix";

        private static MethodInfo s_SanitizeFlags;
        private static int s_SkipLogCounter;

        internal static bool Apply(Harmony harmony)
        {
            Type passType = AccessTools.TypeByName(PassTypeName);
            if (passType == null)
            {
                Mod.Log.Warn("未找到 " + PassTypeName + "，补丁未安装（游戏版本可能不兼容）。");
                return false;
            }

            // 不能用 AccessTools.Method(passType, "Execute")：
            // 它会连基类 CustomPass 一起搜索，基类也有 Execute，导致 AmbiguousMatchException。
            // 这里只枚举本类型声明的方法，精确锁定 override。
            MethodInfo execute = FindDeclaredMethod(passType, "Execute");
            if (execute == null)
            {
                Mod.Log.Warn("未找到 UndergroundPass.Execute，补丁未安装。");
                return false;
            }

            s_SanitizeFlags = typeof(FixState).GetMethod("SanitizeFlags", BindingFlags.Static | BindingFlags.NonPublic);
            if (s_SanitizeFlags == null)
            {
                Mod.Log.Error("无法定位 SanitizeFlags，补丁未安装。");
                return false;
            }

            harmony.Patch(
                execute,
                prefix: new HarmonyMethod(typeof(TunnelPassPatches), "ExecutePrefix"),
                postfix: new HarmonyMethod(typeof(TunnelPassPatches), "ExecutePostfix"),
                finalizer: new HarmonyMethod(typeof(TunnelPassPatches), "ExecuteFinalizer"),
                transpiler: new HarmonyMethod(typeof(TunnelPassPatches), "ExecuteTranspiler"));

            PatchContourGetter(harmony);

            Mod.Log.Info("已接管 " + PassTypeName + ".Execute：等高线 Compute 与 FadeCameraColor 将按模式拦截。");
            return true;
        }

        private static MethodInfo FindDeclaredMethod(Type type, string name)
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            foreach (MethodInfo method in methods)
            {
                if (method.Name == name)
                {
                    return method;
                }
            }
            return null;
        }
        private static void PatchContourGetter(Harmony harmony)
        {
            Type viewType = AccessTools.TypeByName(ViewTypeName);
            if (viewType == null)
            {
                Mod.Log.Warn("未找到 " + ViewTypeName + "，等高线抑制将不可用。");
                return;
            }

            PropertyInfo prop = viewType.GetProperty("contourLinesOn", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo getter = prop == null ? null : prop.GetGetMethod(false);
            if (getter == null)
            {
                Mod.Log.Warn("未找到 contourLinesOn getter，等高线抑制将不可用。");
                return;
            }

            harmony.Patch(getter, prefix: new HarmonyMethod(typeof(TunnelPassPatches), "ContourGetterPrefix"));
        }

        /// <summary>返回 false 即完全跳过原始 Execute。</summary>
        private static bool ExecutePrefix()
        {
            FixMode mode = FixState.Mode;
            if (mode == FixMode.Disabled)
            {
                if ((++s_SkipLogCounter % 600) == 1)
                {
                    Mod.Log.Info("通道已完全禁用，UndergroundPass.Execute 被跳过（日志已节流）。");
                }
                return false;
            }

            FixState.SuppressContour = (mode == FixMode.Lossless);
            return true;
        }

        private static void ExecutePostfix()
        {
            FixState.SuppressContour = false;
        }

        private static Exception ExecuteFinalizer(Exception __exception)
        {
            FixState.SuppressContour = false;
            return __exception;
        }

        /// <summary>
        /// 在 Execute 唯一的 ldc.i4.5（ComputeFlags = FadeCameraColor | EmphasizeCustomColor）
        /// 之后插入 SanitizeFlags 调用，实现按模式动态降级 flags。
        /// </summary>
        private static IEnumerable<CodeInstruction> ExecuteTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            bool patched = false;
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;
                if (!patched && instruction.opcode == OpCodes.Ldc_I4_5)
                {
                    yield return new CodeInstruction(OpCodes.Call, s_SanitizeFlags);
                    patched = true;
                }
            }

            if (!patched)
            {
                Mod.Log.Warn("Execute 中未找到 ldc.i4.5，ComputeFlags 降级未生效。");
            }
        }

        /// <summary>只在 Execute 执行期间把 contourLinesOn 视为 false。</summary>
        private static bool ContourGetterPrefix(ref bool __result)
        {
            if (FixState.SuppressContour && FixState.Mode == FixMode.Lossless)
            {
                __result = false;
                return false;
            }
            return true;
        }

        internal static void Revert(Harmony harmony)
        {
            try
            {
                harmony.UnpatchAll(HarmonyId);
                FixState.SuppressContour = false;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("撤销 Harmony 补丁时出错: " + ex.Message);
            }
        }

        internal static string Id
        {
            get { return HarmonyId; }
        }
    }
}


