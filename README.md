# IrisTunnelPassFix

> 《都市：天际线 2》（Cities: Skylines II）Intel Iris Xe 核显「建造模式白屏 / 黄屏」兼容性修复 Mod
>
> A compatibility fix for the build-mode white/yellow screen on Intel Iris Xe iGPUs.

[![License: MPL 2.0](https://img.shields.io/badge/License-MPL%202.0-blue.svg)](LICENSE)

---

## 中文说明

### 1. 修复目标

在 Intel Iris Xe 核显上进入地下建造/地下视图时，游戏的 `UndergroundPass` 会出现全屏白屏或黄屏。
本 Mod 提供三种可切换状态：

- **完全禁用通道模式（默认）**：直接跳过整个 `UndergroundPass.Execute`。已经在 Iris Xe 实机验证可消除黄屏，作为稳定保底。
- **安全直绘模式（实验）**：不使用游戏原本的全屏 Compute，而是把隧道、地铁、主管网、子管网几何用安全的无光照覆盖材质重新绘制到主画面，尽量保留地下拓扑可见性。
- **原生模式**：不干预游戏渲染，仅用于对比验证；在 Iris Xe 上可能重新出现黄屏。

---

### 2. 逆向分析结论

#### 2.1 真实类型与注入点

社区常说的 `TunnelPass`，在当前版本 `Game.dll` 中真实类型是：

```text
Game.Rendering.UndergroundPass : UnityEngine.Rendering.HighDefinition.CustomPass
```

它不是直接挂在相机上的普通 MonoBehaviour，而是通过场景中的 `CustomPassVolume` 序列化注入（见 `Cities2_Data/level0`）：

| 属性 | 值 |
|---|---|
| CustomPassVolume 名称 | `Tunnel Pass` |
| injectionPoint | `BeforePostProcess` (`2`) |
| targetColorBuffer | `Camera` (`0`) |
| targetDepthBuffer | `Camera` (`0`) |
| clearFlags | `None` (`0`) |

也就是说，它运行在 HDRP 主场景颜色生成之后、Bloom/Tonemap 等后处理之前，直接操作相机颜色缓冲，因此异常像素会被后处理继续放大。

#### 2.2 `Execute(CustomPassContext)` 的三个阶段

反编译 `Game.dll`（`UndergroundPass.Execute`，546 条 IL 指令）与 `resources.assets` 中内嵌的 DXBC 后，可以确认有三个阶段：

**阶段 1：地形等高线全屏 Compute**

- 条件：`UndergroundViewSystem.contourLinesOn == true`。
- 用 `HDRenderPipeline.RenderTerrainSurfaceCBT` 把地形写到 `customColorBuffer`。
- 绑定 `_CameraColorBuffer`、`_UndergroundColorBuffer`、`_UndergroundDepthBuffer`，执行 `m_ContourPassKernel`。

**阶段 2：地下几何离屏绘制**

- 构造 `RendererListDesc` 绘制 Tunnel / Moving / Marker / Pipeline / SubPipeline 层：
  - `m_ShaderTags = { Forward, ForwardOnly, SRPDefaultUnlit }`
  - `rendererConfiguration = 13`
  - `renderQueueRange = all`
  - `sortingCriteria = 59`
  - `depthState = DepthState.defaultValue`
  - `DECALS_OFF` 开启，`DECALS_4RT` 关闭
  - 渲染到 `customColorBuffer` + `customDepthBuffer`，清屏为 `ClearFlag.All`
- 这里只是几何离屏绘制，真正的全屏合成在阶段 3。

**阶段 3：地下视图全屏合成 Compute**

- `ComputeShader` 资源名：`UndergroundPass`（在 `resources.assets` 内，两个 kernel：`ContourPass`、`UndergroundPass`）。
- 绑定资源：
  - `u0` = `_CameraColorBuffer`（相机 HDR 颜色，typed UAV 读改写）
  - `t0` = `_CameraDepthTexture`
  - `t1` = `_UndergroundColorBuffer`（`customColorBuffer`）
  - `t2` = `_UndergroundDepthBuffer`（Depth32 的自定义深度）
  - `_UndergroundFlags`：`FadeCameraColor=1`、`FadeNearSurface=2`、`EmphasizeCustomColor=4`
- DXBC 中的核心链路：
  1. 使用 `_XRInvViewProjMatrix` 对场景深度和地下深度做投影反算，除以齐次 `w`；
  2. 用 `_XRViewMatrix` 计算两者的线性视深差；
  3. 根据深度差做 `saturate` / `smoothstep` / fade；
  4. `FadeCameraColor` 会对整张相机颜色执行 `log(1 + rgb)` 变换；
  5. 最终以 `lerp(cameraColor, undergroundColor, alpha)` 写回 `u0`；
  6. `EmphasizeCustomColor` 会把 alpha 做平方增强。

#### 2.3 为什么黄屏出现在这个 Pass，以及为什么“只改 flags”无效

- `UndergroundPass` 位于 `BeforePostProcess`，输出会进入 Bloom/Tonemap；只要少量像素出现 `NaN/INF` 或异常的高亮值，Bloom 就可能把整个屏幕染成白/黄色。
- 该 Compute 不仅是“叠加地下颜色”：它每一帧都会对全屏像素执行深度反算、齐次除法、`log(1+rgb)`、typed UAV 读改写。即使把 `FadeCameraColor` 去掉，全屏深度/合成路径依然存在，Intel 驱动仍可能在该链路上产生坏值。
- HDRP 的相机颜色通常是 `B10G11R11_UFloatPack32` / `R16G16B16A16_SFloat` 等 HDR 格式，`UndergroundPass` Compute 需要对其进行 UAV 读改写；自定义通道颜色和深度则来自 `HDRP` 的 `customColorBuffer`（默认 `R8G8B8A8_UNorm`，也可能配置为 `R16G16B16A16`）与 `Depth32`。不同驱动对这些 typed UAV、`log`、深度线性化边界值的处理并不一致。
- 同时，地下几何使用原始 HDRP 材质；这些材质原本是为该自定义通道准备的，直接画到主相机缓冲而不经过完整合成链路，也可能引入无效光照/透明数据。

因此本 Mod 不再尝试“只去掉其中一两个 flag”：**安全直绘模式直接完全绕开原始 `Execute`，不执行任何全屏 Compute。**

---

### 3. 安全直绘模式如何重新渲染地下视图

`TunnelPassPatches.ExecutePrefix` 在安全直绘模式下直接返回 `false`，然后自己绘制地下几何：

1. 从 `UndergroundPass` 反射读取：
   - `m_UndergroundViewSystem`
   - `m_ShaderTags`
   - `m_TunnelMask` / `m_MarkerMask` / `m_PipelineMask` / `m_SubPipelineMask`
2. 按层分别绘制：
   - **Tunnel + Moving（隧道/地铁）**：青色 HDRP/Unlit 覆盖材质
   - **Pipeline（主管网）**：琥珀色 HDRP/Unlit 覆盖材质
   - **SubPipeline（子管网）**：绿色 HDRP/Unlit 覆盖材质
   - **Marker（标记）**：保留原材质，仅把深度测试关闭后叠加显示
3. 覆盖材质关键点：
   - 使用构建中实际打包的 **`HDRP/Unlit` 不透明变体**（通过 `Material.FindPass("ForwardOnly")` 定位 pass；本版本为 pass 2）。不使用 `_SURFACE_TYPE_TRANSPARENT` 变体，避免触发未打包的变体或透明混合问题。
   - 通过 `RenderStateBlock` 强制：
     - `DepthState(false, CompareFunction.Always)`：不做深度测试、不写深度；
     - `RasterState(CullMode.Off, ...)`：双面渲染，地下壳体不会被剔除；
     - `BlendState`：`One/One` + `BlendOp.Max`，只写 RGB，不写相机 alpha；
     - `ColorWriteMask.Red | Green | Blue`。
   - `Max` 混合保证重叠几何不会累加超过源颜色，避免 Bloom 再次把多层地下网格累加成白/黄屏。
   - 不绑定相机深度纹理，也不绑定任何 HDR UAV；几何顶点仍使用 HDRP 现有相机矩阵，因此位置正确。
4. 整个过程没有任何全屏 Pass、深度除法、`log(1+rgb)` 或相机颜色 UAV 读改写。

> 说明：构建中的 `HDRP/Unlit` 只打包了不透明变体，因此覆盖材质采用实体颜色 + `Max` 混合，而不是透明 Alpha 混合。它的目标是“稳定可见、绝不黄屏”，不是逐像素复刻原版地下透视的柔和透明效果。

---

### 4. F8 快捷键

由 `HotkeySystem`（`GameSystemBase`，`SystemUpdatePhase.MainLoop`）监听 `F8`，同时兼容旧版 `UnityEngine.Input` 与新版 `UnityEngine.InputSystem`。

**默认模式**：完全禁用通道（Iris Xe 实机确认不黄屏）。

按 `F8` 循环：

| 顺序 | 模式 | 说明 |
|---|---|---|
| 1 | **完全禁用通道（默认）** | 前缀直接跳过 `UndergroundPass.Execute`，彻底消除黄屏 |
| 2 | **安全直绘（实验）** | 绕过 Compute，以覆盖材质分色重绘隧道/地铁/管网，尽量保留地下可见性 |
| 3 | **原生模式** | 不干预渲染，仅用于对比；可能重新黄屏 |

首次从默认模式按一次 `F8` 就会进入安全直绘，不需要先经过原生模式。日志通过 `Colossal.Logging.LogManager.GetLogger("IrisTunnelPassFix")` 输出。

---

### 5. 安装

从 Releases 下载 `IrisTunnelPassFix.dll` 与 `0Harmony.dll`，放到：

```text
%LOCALAPPDATA%Low\Colossal Order\Cities Skylines II\Mods\IrisTunnelPassFix\
```

完整示例：

```text
C:\Users\<用户名>\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\IrisTunnelPassFix\
```

重新启动游戏后在内容管理器中确认 Mod 已启用。本 Mod 不包含、也不复制任何游戏本体 DLL。

---

### 6. 使用系统 `csc.exe` 编译

无需 `dotnet` CLI 或 Visual Studio。仓库自带 `build.ps1`，也可以直接执行：

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /nologo /target:library /optimize+ /warn:2 `
  /out:dist\IrisTunnelPassFix.dll `
  /r:lib\0Harmony.dll `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Game.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Colossal.Logging.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Colossal.Core.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.Entities.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.RenderPipelines.Core.Runtime.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.RenderPipelines.HighDefinition.Runtime.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\UnityEngine.CoreModule.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\UnityEngine.InputLegacyModule.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.InputSystem.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\netstandard.dll" `
  src\FixState.cs src\TunnelPassPatches.cs src\HotkeySystem.cs src\Mod.cs
```

或者直接：

```powershell
.\build.ps1
```

若 `lib\0Harmony.dll` 不存在，可从 NuGet 的 `Lib.Harmony` net48 包提取到 `lib/`。

---

### 7. 兼容性与限制

- 适配游戏版本：`1.7.0f1`（`Game.dll` 中 `Game.Rendering.UndergroundPass` 签名）。
- 默认的完全禁用模式在 Intel Iris Xe 实机确认可消除黄屏。
- 安全直绘模式使用 `HDRP/Unlit` 覆盖材质，绕过原生 Compute 和原始地下材质；因本机测试需由用户重新启动游戏后进行，该模式在 README 中标记为实验模式。若仍需最稳妥结果，请保持默认的完全禁用模式。
- 游戏更新若改变 `UndergroundPass` 字段或 `HDRP/Unlit` pass 结构，Mod 会记录错误并保持跳过，不会把异常 Pass 放回渲染链路。

---

## English Summary

`TunnelPass` is actually named `Game.Rendering.UndergroundPass` in the shipped `Game.dll`.
It is a serialized HDRP `CustomPass` (`CustomPassVolume` name `Tunnel Pass`) injected at
`BeforePostProcess`, targeting the camera color and depth buffers.

`Execute(CustomPassContext)` has three stages:

1. An optional terrain-contour compute pass when `contourLinesOn` is enabled.
2. An offscreen `RendererList` draw for `Tunnel`, `Moving`, `Marker`, `Pipeline` and
   `SubPipeline` layers into `customColorBuffer` + `customDepthBuffer`.
3. A full-screen compute composite (`UndergroundPass` kernel) that reconstructs depths using
   `_XRInvViewProjMatrix`, divides by homogeneous `w`, computes view-depth differences with
   `_XRViewMatrix`, optionally applies `log(1 + rgb)` (`FadeCameraColor`), emphasizes alpha, and
   reads/writes the HDR camera color buffer through a typed UAV (`u0`). The pass runs before
   post-processing, so `NaN`/`INF` or extreme pixels can be amplified by Bloom into a full-screen
   white/yellow image on Intel Iris Xe.

Simply clearing `FadeCameraColor` flags is not enough because the full-screen depth/composite and
typed-UAV math still run. The mod therefore keeps the proven **Disabled** mode as the default and
adds an experimental **Safe Direct** mode:

- Completely skips the original `Execute` (no contour compute, no original underground material
  draw, no full-screen compute).
- Redraws `Tunnel/Moving`, `Pipeline` and `SubPipeline` layers directly into the camera color
  buffer with an opaque `HDRP/Unlit` `ForwardOnly` override material in distinct colors.
- Forces depth test disabled, depth write off, culling off, RGB-only `One/One` `BlendOp.Max`
  blending (so overlapping geometry can never accumulate above the source color and Bloom cannot
  blow the frame out).
- Draws the `Marker` layer with its original material and depth test disabled.

Press `F8` to cycle: **Disabled (default) → Safe Direct (experimental) → Native → Disabled**.
Logging uses `Colossal.Logging.LogManager` logger `IrisTunnelPassFix`.

## License

Mozilla Public License 2.0 — see [LICENSE](LICENSE).
