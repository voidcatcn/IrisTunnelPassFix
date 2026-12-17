using System;
using System.Reflection;
using HarmonyLib;
using Game.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.Rendering.RendererUtils;

namespace IrisTunnelPassFix
{
    /// <summary>
    /// 针对 Game.Rendering.UndergroundPass 的安全修复补丁。
    ///
    /// 原生逻辑（反编译 + DXBC 分析结论）：
    ///   1. contourLinesOn 时执行地形等高线 Compute，直接写 cameraColorBuffer。
    ///   2. 把 Tunnel/Moving/Marker/Pipeline/SubPipeline 层的几何画到
    ///      customColorBuffer(R8G8B8A8/R16G16B16A16，取决于 HDRP 资产) 与
    ///      customDepthBuffer(Depth32) 上。
    ///   3. 用 UndergroundPass ComputeShader 做全屏深度线性化与合成：
    ///      - 对每像素执行 _XRInvViewProjMatrix 投影反算并除以 w；
    ///      - 用 _XRViewMatrix 计算地下深度与场景深度差；
    ///      - flag FadeCameraColor 对 cameraColorBuffer 执行 log(1+rgb) 全屏变换；
    ///      - 最终通过 u0 以 typed UAV 读改写 B10G11R11/R16G16B16A16 相机颜色。
    ///      这套精度/UAV/除法链路在 Intel Iris Xe 上会放大 NaN/INF，经 Bloom 形成白/黄屏。
    ///
    /// 安全直绘模式：
    ///   完整跳过原 Execute（等高线、地下材质绘制、全屏 Compute 都不执行），改用
    ///   HDRP/Unlit ForwardOnly 覆盖材质把地下网络几何直接绘制到 cameraColorBuffer：
    ///     - 不读取相机深度、不做深度除法、不读写 HDR UAV；
    ///     - 强制深度测试关闭、双面渲染、Max 混合（仅写 RGB），不会叠加超过源色，
    ///       从根源避免重叠几何累积成白/黄屏；
    ///     - 隧道/地铁=青色，主管网=琥珀色，子管网=绿色，标记使用原材质覆盖绘制。
    ///   覆盖材质只使用构建中已包含的不透明 HDRP/Unlit 变体，不依赖透明关键字变体。
    /// </summary>
    internal static class TunnelPassPatches
    {
        private const string PassTypeName = "Game.Rendering.UndergroundPass";
        private const string HarmonyId = "dev.voidcatcn.iristunnelpassfix";

        private static bool s_FieldsReady;
        private static FieldInfo s_ViewField;
        private static FieldInfo s_ShaderTagsField;
        private static FieldInfo s_TunnelMaskField;
        private static FieldInfo s_MarkerMaskField;
        private static FieldInfo s_PipelineMaskField;
        private static FieldInfo s_SubPipelineMaskField;

        private static bool s_MaterialsTried;
        private static bool s_MaterialsReady;
        private static int s_RetryCounter;
        private static Material s_TunnelMaterial;
        private static Material s_PipelineMaterial;
        private static Material s_SubPipelineMaterial;
        private static int s_ForwardPassIndex = 2;

        private static RenderStateBlock s_SafeOverlayState;
        private static RenderStateBlock s_MarkerOverlayState;

        private static int s_SkipLogCounter;
        private static int s_DirectLogCounter;
        private static bool s_LoggedSafeDetails;

        private static readonly ShaderTagId[] s_FallbackTags = new ShaderTagId[]
        {
            new ShaderTagId("Forward"),
            new ShaderTagId("ForwardOnly"),
            new ShaderTagId("SRPDefaultUnlit")
        };

        internal static bool Apply(Harmony harmony)
        {
            Type passType = AccessTools.TypeByName(PassTypeName);
            if (passType == null)
            {
                Mod.Log.Warn("未找到 " + PassTypeName + "，补丁未安装（游戏版本可能不兼容）。");
                return false;
            }

            // 只枚举本类型声明的方法，避免基类 CustomPass 同名 Execute 造成反射歧义。
            MethodInfo execute = FindDeclaredMethod(passType, "Execute");
            if (execute == null)
            {
                Mod.Log.Warn("未找到 UndergroundPass.Execute，补丁未安装。");
                return false;
            }

            harmony.Patch(execute, prefix: new HarmonyMethod(typeof(TunnelPassPatches), "ExecutePrefix"));
            BuildRenderStates();

            Mod.Log.Info("已接管 " + PassTypeName + ".Execute：默认完全禁用；安全直绘模式使用 HDRP/Unlit 覆盖材质重绘地下几何，绕过原生 Compute。");
            return true;
        }

        private static MethodInfo FindDeclaredMethod(Type type, string name)
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            foreach (MethodInfo method in methods)
            {
                if (method.Name == name) return method;
            }
            return null;
        }

        private static void BuildRenderStates()
        {
            BlendState additiveOverlay = new BlendState(false, false);
            additiveOverlay.blendState0 = new RenderTargetBlendState(
                ColorWriteMask.Red | ColorWriteMask.Green | ColorWriteMask.Blue,
                BlendMode.One,
                BlendMode.One,
                BlendMode.One,
                BlendMode.Zero,
                BlendOp.Max,
                BlendOp.Max);

            s_SafeOverlayState = new RenderStateBlock(RenderStateMask.Depth | RenderStateMask.Blend | RenderStateMask.Raster)
            {
                depthState = new DepthState(false, CompareFunction.Always),
                blendState = additiveOverlay,
                rasterState = new RasterState(CullMode.Off, 0, 0.0f, true),
                stencilState = StencilState.defaultValue
            };

            s_MarkerOverlayState = new RenderStateBlock(RenderStateMask.Depth)
            {
                depthState = new DepthState(false, CompareFunction.Always),
                stencilState = StencilState.defaultValue
            };
        }

        /// <summary>
        /// 在主线程创建覆盖材质。由 Mod.OnLoad 和 HotkeySystem 调用，渲染回调中只读取缓存。
        /// </summary>
        internal static void EnsureMaterials()
        {
            if (s_MaterialsReady) return;

            // 如果首次加载时 Shader 尚未就绪，每 120 帧重试一次，避免日志和开销爆炸。
            if (s_MaterialsTried && (++s_RetryCounter % 120) != 0) return;
            s_MaterialsTried = true;

            Shader shader = Shader.Find("HDRP/Unlit");
            if (shader == null)
            {
                Mod.Log.Warn("未找到 HDRP/Unlit，安全直绘暂不可用（将保持跳过，防止黄屏）。");
                return;
            }

            Material probe = CreateOverlayMaterial(shader, new Color(0.06f, 0.48f, 0.78f, 1.0f));
            if (probe == null) return;

            s_ForwardPassIndex = probe.FindPass("ForwardOnly");
            if (s_ForwardPassIndex < 0) s_ForwardPassIndex = probe.FindPass("Forward");
            if (s_ForwardPassIndex < 0) s_ForwardPassIndex = 2;
            if (s_ForwardPassIndex < 0 || s_ForwardPassIndex >= probe.passCount)
            {
                Mod.Log.Error("HDRP/Unlit ForwardOnly pass 解析失败（passCount=" + probe.passCount + "），安全直绘不可用。");
                UnityEngine.Object.Destroy(probe);
                return;
            }

            s_TunnelMaterial = probe;
            s_PipelineMaterial = CreateOverlayMaterial(shader, new Color(0.78f, 0.34f, 0.03f, 1.0f));
            s_SubPipelineMaterial = CreateOverlayMaterial(shader, new Color(0.08f, 0.60f, 0.20f, 1.0f));
            if (s_PipelineMaterial == null || s_SubPipelineMaterial == null)
            {
                Mod.Log.Error("安全直绘覆盖材质创建不完整，已禁用该模式。");
                s_TunnelMaterial = null;
                s_PipelineMaterial = null;
                s_SubPipelineMaterial = null;
                return;
            }

            s_MaterialsReady = true;
            Mod.Log.Info("安全直绘材质就绪：HDRP/Unlit ForwardOnly pass=" + s_ForwardPassIndex + "，RGB Max 混合 + 不写相机 alpha / 深度。");
        }

        private static Material CreateOverlayMaterial(Shader shader, Color color)
        {
            Material material = new Material(shader);
            material.name = "IrisSafeUndergroundOverlay";
            material.SetColor("_UnlitColor", color);
            material.SetTexture("_UnlitColorMap", Texture2D.whiteTexture);
            material.SetFloat("_AlphaRemapMin", 0.0f);
            material.SetFloat("_AlphaRemapMax", 1.0f);
            material.SetColor("_EmissiveColor", Color.black);
            material.SetFloat("_OffScreenRendering", 0.0f);
            material.SetFloat("_SurfaceType", 0.0f);
            material.SetFloat("_SrcBlend", (float)BlendMode.One);
            material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            material.SetFloat("_AlphaSrcBlend", (float)BlendMode.One);
            material.SetFloat("_AlphaDstBlend", (float)BlendMode.Zero);
            material.SetFloat("_ZWrite", 0.0f);
            material.SetFloat("_ZTestDepthEqualForOpaque", (float)CompareFunction.Always);
            material.SetFloat("_CullMode", (float)CullMode.Off);
            material.SetFloat("_CullModeForward", (float)CullMode.Off);
            material.SetFloat("_EnableFogOnTransparent", 0.0f);
            material.SetFloat("_AlphaCutoffEnable", 0.0f);
            // 不使用 _SURFACE_TYPE_TRANSPARENT：该 Shader 在游戏构建里只打包了不透明变体。
            material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.DisableKeyword("_ALPHATEST_ON");
            material.DisableKeyword("_ENABLE_FOG_ON_TRANSPARENT");
            return material;
        }

        private static bool ExecutePrefix(object __instance, CustomPassContext ctx)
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

            if (mode == FixMode.Native)
            {
                return true; // 原样执行，仅用于对比
            }

            // Lossless: 安全直绘，完全绕开原始 Execute（含等高线、地下材质绘制与问题 Compute）
            try
            {
                DirectRenderSafe(__instance, ctx);
            }
            catch (Exception ex)
            {
                Mod.Log.Error("安全直绘失败（已跳过原始 Pass 防止黄屏）: " + ex);
            }
            return false;
        }

        private static void DirectRenderSafe(object pass, CustomPassContext ctx)
        {
            if (!EnsureFields(pass)) return;

            UndergroundViewSystem view = s_ViewField.GetValue(pass) as UndergroundViewSystem;
            if (view == null) return;

            bool tunnelsOn = view.tunnelsOn;
            bool pipelinesOn = view.pipelinesOn;
            bool subPipelinesOn = view.subPipelinesOn;
            bool markersOn = view.markersOn;

            if (!tunnelsOn && !pipelinesOn && !subPipelinesOn)
            {
                return;
            }

            if (!s_MaterialsReady)
            {
                // 不在渲染线程创建 UnityEngine.Object；由 HotkeySystem 在主线程重试初始化。
                if ((++s_DirectLogCounter % 600) == 1)
                {
                    Mod.Log.Warn("安全直绘材质尚未就绪，本帧继续跳过地下几何（不会回退到可能黄屏的 Compute）。");
                }
                return;
            }

            int tunnelMask = (int)s_TunnelMaskField.GetValue(pass);
            int markerMask = s_MarkerMaskField != null ? (int)s_MarkerMaskField.GetValue(pass) : 0;
            int pipelineMask = (int)s_PipelineMaskField.GetValue(pass);
            int subPipelineMask = s_SubPipelineMaskField != null ? (int)s_SubPipelineMaskField.GetValue(pass) : 0;
            ShaderTagId[] tags = s_ShaderTagsField != null ? s_ShaderTagsField.GetValue(pass) as ShaderTagId[] : null;
            if (tags == null || tags.Length == 0) tags = s_FallbackTags;

            // 隧道与地铁（Tunnel + Moving），使用青色叠加。
            if (tunnelsOn && tunnelMask != 0)
            {
                DrawOverlayList(ctx, tags, tunnelMask, s_TunnelMaterial, true);
            }

            // 主管网：只有 pipelinesOn 开启时才画，使用琥珀色叠加。
            if (pipelinesOn && pipelineMask != 0)
            {
                DrawOverlayList(ctx, tags, pipelineMask, s_PipelineMaterial, true);
            }

            // 子管网：原逻辑在 subPipelinesOn 时单独画第二组，使用绿色叠加。
            if (subPipelinesOn && subPipelineMask != 0)
            {
                DrawOverlayList(ctx, tags, subPipelineMask, s_SubPipelineMaterial, true);
            }

            // 标记层保留游戏原本的图标材质，只关闭深度测试叠加到主画面。
            if (tunnelsOn && markersOn && markerMask != 0)
            {
                DrawOverlayList(ctx, tags, markerMask, null, false);
            }

            if ((++s_DirectLogCounter % 600) == 1)
            {
                Mod.Log.Info("安全直绘模式激活：已绕过原生 Compute，直接重绘地下几何（隧道=" + tunnelsOn + "，主管网=" + pipelinesOn + "，子管网=" + subPipelinesOn + "）。");
            }

            if (!s_LoggedSafeDetails)
            {
                s_LoggedSafeDetails = true;
                Mod.Log.Info("安全直绘首次绘制详情：pass=" + s_ForwardPassIndex + "，tunnelMask=" + tunnelMask + "，pipelineMask=" + pipelineMask + "，subPipelineMask=" + subPipelineMask + "，markerMask=" + markerMask + "。");
            }
        }

        private static void DrawOverlayList(CustomPassContext ctx, ShaderTagId[] tags, int layerMask, Material overrideMaterial, bool safeOverlay)
        {
            if (layerMask == 0) return;

            CommandBuffer cmd = ctx.cmd;
            ScriptableRenderContext rc = ctx.renderContext;
            Camera cam = ctx.hdCamera.camera;

            RendererListDesc desc = new RendererListDesc(tags, ctx.cullingResults, cam);
            desc.rendererConfiguration = (PerObjectData)13;
            desc.renderQueueRange = RenderQueueRange.all;
            desc.sortingCriteria = (SortingCriteria)59;
            desc.excludeObjectMotionVectors = false;
            desc.layerMask = layerMask;

            if (safeOverlay)
            {
                desc.overrideMaterial = overrideMaterial;
                desc.overrideMaterialPassIndex = s_ForwardPassIndex;
                desc.stateBlock = s_SafeOverlayState;
            }
            else
            {
                desc.stateBlock = s_MarkerOverlayState;
            }

            cmd.EnableShaderKeyword("DECALS_OFF");
            cmd.DisableShaderKeyword("DECALS_4RT");

            // 只绑定颜色缓冲，不绑定相机深度；再叠加 RenderStateBlock 的 Depth=Always，确保地下几何
            // 不会与地表深度冲突，也不会写入相机深度。
            CoreUtils.SetRenderTarget(cmd, ctx.cameraColorBuffer, ClearFlag.None, 0, CubemapFace.Unknown, -1);

            RendererList list = rc.CreateRendererList(desc);
            CoreUtils.DrawRendererList(rc, cmd, list);

            cmd.EnableShaderKeyword("DECALS_4RT");
            cmd.DisableShaderKeyword("DECALS_OFF");
        }

        private static bool EnsureFields(object pass)
        {
            if (s_FieldsReady) return true;

            Type t = pass.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            s_ViewField = t.GetField("m_UndergroundViewSystem", flags);
            s_ShaderTagsField = t.GetField("m_ShaderTags", flags);
            s_TunnelMaskField = t.GetField("m_TunnelMask", flags);
            s_MarkerMaskField = t.GetField("m_MarkerMask", flags);
            s_PipelineMaskField = t.GetField("m_PipelineMask", flags);
            s_SubPipelineMaskField = t.GetField("m_SubPipelineMask", flags);

            if (s_ViewField == null || s_TunnelMaskField == null || s_PipelineMaskField == null)
            {
                Mod.Log.Error("UndergroundPass 字段反射失败，安全直绘不可用。");
                return false;
            }
            s_FieldsReady = true;
            return true;
        }

        internal static void Revert(Harmony harmony)
        {
            try
            {
                harmony.UnpatchAll(HarmonyId);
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
