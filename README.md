# IrisTunnelPassFix

> 都市：天际线 2（Cities: Skylines II）Intel Iris Xe 核显「建造模式白屏 / 黄屏」无损兼容性修复 Mod
>
> A lossless compatibility fix for the build-mode white/yellow screen on Intel Iris Xe iGPUs.

[![License: MPL 2.0](https://img.shields.io/badge/License-MPL%202.0-blue.svg)](LICENSE)

---

## 中文说明

### 1. 它解决什么问题 / What it fixes

在 Intel Iris Xe 核显 + DX12 环境下，进入建造模式并开启「地下视图」时，游戏会出现全屏白屏或黄屏。
本 Mod 的目标不是简单粗暴地关掉地下通道，而是**在消除全屏异常的同时，最大限度保留地下隧道、地铁与管网的可见性**。

### 2. 逆向分析结论 / Reverse-engineering findings

分析目标：`D:\Games\Cities - Skylines II\Cities2_Data\Managed\Game.dll`（约 13 MB）。

> **重要命名差异**：社区常说的 `TunnelPass` 在当前游戏版本中的真实类型名是
> **`Game.Rendering.UndergroundPass`**。它继承自
> `UnityEngine.Rendering.HighDefinition.CustomPass`，是一个 HDRP 自定义通道。
> 本 Mod 按真实类型名打补丁。

#### 2.1 类型结构

`Game.Rendering.UndergroundPass` 的字段：

| 字段 | 类型 | 用途 |
|---|---|---|
| `m_UndergroundViewSystem` | `Game.Rendering.UndergroundViewSystem` | 地下视图开关状态源 |
| `m_ShaderTags` | `ShaderTagId[3]` | `Forward` / `ForwardOnly` / `SRPDefaultUnlit` |
| `m_ComputeShader` | `ComputeShader` | `Resources.Load<ComputeShader>("UndergroundPass")` |
| `m_ContourMaterial` | `Material` | 由 `Resources.Load<Shader>("TerrainHeights")` 创建 |
| `m_TunnelMask` / `m_MarkerMask` / `m_PipelineMask` / `m_SubPipelineMask` | `int` | `LayerMask.NameToLayer("Tunnel"/"Marker"/"Pipeline"/"SubPipeline")` 生成的层掩码 |
| `m_CameraColorBuffer` / `m_UndergroundColorBuffer` / `m_UndergroundDepthBuffer` / `m_UndergroundFlags` | `int` | `Shader.PropertyToID("_CameraColorBuffer")` 等四个属性 ID |
| `m_UndergroundPassKernel` / `m_ContourPassKernel` | `int` | `ComputeShader.FindKernel("UndergroundPass")` / `FindKernel("ContourPass")` |

`Setup()` 里还会构造三个 ShaderTagId、加载 ComputeShader 与地形高度 Shader，并解析四个层掩码。

#### 2.2 `Execute(CustomPassContext ctx)` 的三个独立阶段

反编译 IL（共 546 条指令）显示 `Execute` 由三段彼此独立的绘制组成：

**阶段 1 — 地形等高线（全屏 Compute）**
- 条件：`UndergroundViewSystem.contourLinesOn == true`
- `CoreUtils.SetRenderTarget(cmd, ctx.customColorBuffer, ctx.customDepthBuffer, ClearFlag.All, ...)`
- `HDRenderPipeline.RenderTerrainSurfaceCBT(...)` 用 `m_ContourMaterial`（Shader `TerrainHeights`）把地形高度写进 `customColorBuffer`
- 绑定 `_CameraColorBuffer` = `ctx.cameraColorBuffer`（**直接写可见画面**）、`_UndergroundColorBuffer` = `customColorBuffer`、`_UndergroundDepthBuffer` = `customDepthBuffer`
- `DispatchCompute(m_ContourPassKernel, (w+15)>>4, (h+15)>>4, 1)`

**阶段 2 — 地下几何绘制（真正需要保留的部分）**
- 构造 `RendererListDesc`，`layerMask` 由 `Tunnel` / `Marker` / `Pipeline` / `SubPipeline` 位组合，`renderQueueRange = all`，`sortingCriteria = 59`
- 切换关键字：`EnableShaderKeyword("DECALS_OFF")` + `DisableShaderKeyword("DECALS_4RT")`
- `CoreUtils.SetRenderTarget(cmd, customColorBuffer, customDepthBuffer, ClearFlag.All, ...)`
- `CoreUtils.DrawRendererList(ctx.renderContext, cmd, rendererList)`，使用三个 ShaderTag
- 结束时恢复 `DECALS_4RT`

**阶段 3 — 合成回主画面（全屏 Compute）**
- 绑定 `_CameraColorBuffer` = `ctx.cameraColorBuffer`、`_UndergroundColorBuffer` = `customColorBuffer`、`_UndergroundDepthBuffer` = `customDepthBuffer`
- `SetComputeIntParam(..., _UndergroundFlags, flags)`，其中：
  ```
  flags = undergroundOn ? 5 : 0
  // ComputeFlags: FadeCameraColor = 1, FadeNearSurface = 2, EmphasizeCustomColor = 4
  // 5 = FadeCameraColor | EmphasizeCustomColor
  ```
- `DispatchCompute(m_UndergroundPassKernel, ...)`

#### 2.3 根因判断

阶段 1 与阶段 3 都是**直接对 `cameraColorBuffer` 做全屏 Compute 写入**，并且读取浮点深度 / 地形高度数据。
在 Intel Iris Xe 的 DX12 驱动上，这类全屏浮点运算最容易产生 `NaN` / `INF` 像素，随后被 Bloom 放大成整屏白/黄。
阶段 2 只是把地下几何画到离屏缓冲，**本身不涉及全屏颜色写入**，因此可以安全保留。

### 3. 采用的方案 / The fix

采用 **方案 B（精确拆步）**，而不是粗暴跳过整个 Pass：

1. **Transpiler** 在 `Execute` 中唯一的 `ldc.i4.5`（即 `flags = 5`）之后插入 `FixState.SanitizeFlags(int)`。
   无损模式下返回 `flags & ~FadeCameraColor`（= 4），只裁掉会做全屏颜色衰减的分支，保留
   `EmphasizeCustomColor`，让地下几何依然可见。
2. **Prefix / Postfix / Finalizer** 在 `Execute` 执行期间临时把 `UndergroundViewSystem.contourLinesOn`
   视为 `false`，从而跳过阶段 1 的地形等高线 Compute；执行结束后立即恢复原值，不影响游戏设置或 UI。
3. 阶段 2 的 `DrawRendererList` 与阶段 3 的合成 Compute **完全保留** —— 这是「无损」的关键。

### 4. F8 快捷键 / Hotkey

按 `F8` 循环切换三种模式（由 `GameSystemBase` 在 `SystemUpdatePhase.MainLoop` 每帧监听，支持旧版 Input 与新版 Input System）。**默认模式为「完全禁用通道」**（实机确认可消除 Iris Xe 黄屏）；「无损修复」为实验模式：

| 顺序 | 模式 | 说明 |
|---|---|---|
| 1 | **完全禁用通道模式**（默认，Iris Xe 已知可用） | `Execute` 前缀直接返回 `false`，整个地下 Pass 跳过，消除黄屏 |
| 2 | **无损修复模式**（实验） | 保留隧道/地铁/管网几何，屏蔽等高线 Compute 与 `FadeCameraColor`（Iris Xe 上仍可能黄屏） |
| 3 | **原生模式** | 不干预游戏渲染，用于对比验证 |

日志通过 `Colossal.Logging.LogManager.GetLogger("IrisTunnelPassFix")` 输出，记录加载、补丁状态、模式切换与跳过次数（节流）。

### 5. 安装 / Installation

1. 从 Releases 下载 `IrisTunnelPassFix.dll` 与 `0Harmony.dll`。
2. 放到：
   ```
   %LOCALAPPDATA%Low\Colossal Order\Cities Skylines II\Mods\IrisTunnelPassFix\
   ```
   完整路径示例：`C:\Users\<你>\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\IrisTunnelPassFix\`
3. 启动游戏，在内容管理器中启用 Mod，进入建造模式后按 `F8` 切换模式确认效果。

> 本 Mod 不含、也不会复制任何游戏本体 DLL。

### 6. 编译 / Build

无需 `dotnet` CLI 或 Visual Studio，直接使用 Windows 自带的 .NET Framework 编译器：

```powershell
# 1) 准备 0Harmony.dll（若 lib/ 中已存在可跳过）
#    从 https://www.nuget.org/packages/Lib.Harmony 下载 net48/0Harmony.dll 放到 lib/

# 2) 编译
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /nologo /target:library /optimize+ /warn:2 `
  /out:dist\IrisTunnelPassFix.dll `
  /r:lib\0Harmony.dll `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Game.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Colossal.Core.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Colossal.Logging.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.Entities.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\UnityEngine.CoreModule.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\UnityEngine.InputLegacyModule.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\Unity.InputSystem.dll" `
  /r:"D:\Games\Cities - Skylines II\Cities2_Data\Managed\netstandard.dll" `
  src\FixState.cs src\TunnelPassPatches.cs src\HotkeySystem.cs src\Mod.cs

# 或直接运行仓库自带脚本（游戏路径写在脚本里）
.\build.ps1
```

### 7. 兼容性 / Compatibility

- 已按 `Game.dll` 中 `Game.Rendering.UndergroundPass` 的真实签名验证编译。
- 若游戏更新后类型名或 `Execute` IL 变化，`Apply()` 会写警告日志并安全退化为不干预状态，不会崩溃。

---

## English Summary

`TunnelPass` is actually named `Game.Rendering.UndergroundPass` in the shipped `Game.dll`.
Its `Execute(CustomPassContext)` has three separable stages: (1) a full-screen terrain-contour
compute writing straight into `cameraColorBuffer`, (2) an offscreen `DrawRendererList` for
Tunnel/Marker/Pipeline/SubPipeline layers, and (3) a full-screen composite compute with
`ComputeFlags = FadeCameraColor(1) | EmphasizeCustomColor(4) = 5`.

Stages 1 and 3 are the full-screen float operations that can produce `NaN`/`INF` pixels on
Intel Iris Xe DX12 drivers and get blown up by Bloom. This mod uses a Harmony transpiler to
strip only `FadeCameraColor` from the flags and a scoped prefix to suppress `contourLinesOn`
during `Execute`, while **keeping stage 2 and the composite intact** — so tunnels, metros and
utility networks remain visible. Press `F8` to cycle Lossless / Disabled / Native modes.

## License

Mozilla Public License 2.0 — see [LICENSE](LICENSE).

