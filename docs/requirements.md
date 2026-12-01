# WordCompress 需求文档

> 版本：2026-11-30 ｜ 适用代码：`src/WordCompress.Core` + `src/WordCompress.App`
> 用途：重新接手时的单一事实来源。**策略类结论以本文为准，代码注释里的历史数据可能已被后续实测推翻。**

---

## 1. 产品目标

Windows 桌面程序，把 `.docx` 或 `.pdf` 压缩到用户指定的目标大小以内，并尽量接近该目标。

- 支持拖拽/多选批量处理，逐个文件显示进度百分比，取消需在约 1 秒内响应。
- 输出写在源文件同目录，命名 `<原名>_compressed.<原扩展名>`，重名自动追加序号。
- 技术形态：.NET 8 / WPF（`net8.0-windows`）+ 纯逻辑 Core（`net8.0`）+ 烟雾测试工程。
- 依赖：`SixLabors.ImageSharp` 3.1.11、`SixLabors.ImageSharp.Web` 3.2.0、`MozJpegSharp` 3.0.8（含原生 `turbojpeg.dll`，默认关闭）、`MuPDF.NET` 4.1.1（PDF 对象处理）。
- MuPDF.NET 按 Artifex Community License 用于个人非商业场景；商业用途必须另行取得 Artifex 商业授权。

---

## 2. 硬性约束（不可协商）

1. **文档内容不得变化**：文本、段落、表格、图片引用数量必须逐项一致，输出前由 `Validator.Fingerprint` 校验。
2. **带真实透明的 PNG 不得改变透明**：不得把透明合成到背景色上。透明图只能走无损档（PNG / 无损 WebP），除非用户显式开启 WebP 有损。
3. **所有 OPC 解析必须容忍非规范输入**：真实标书里有单引号属性、指向不存在部件的关系。任何媒体改名都必须同步所有 `.rels`，否则图片在 Word 里静默消失。
4. **不考虑动图**（用户明确说明文档中不会存在）：APNG/GIF 动图保护路径已按指示删除，不要擅自加回。
5. **资源占用自适应**：图间并行度按运行时可用物理内存计算，不接受写死核数。
6. **PDF 内容保留**：只替换 PDF 嵌入图像对象并清理/重压缩对象流；不把页面栅格化。输出前核对页数与逐页文本。

### PDF 支持范围

- 以 MuPDF.NET 读取页面上实际绘制的图片和边界框，xref 相同的共享图像取最大显示宽度作为档位几何基准。
- 复用第 0–3 步的无损清理、版面归一、保护地板、质量梯和逐图分配；PDF 不使用 WebP，不对子集化 PDF 字体。
- 当前仅替换 MuPDF 能提取且 ImageSharp 能解码的 JPEG、PNG、BMP、TIFF 图片对象。行内图片（无 xref）、带独立 `/SMask` 透明蒙版的图像、JPX/JBIG2 等未支持编码均原样保留。
- 保存 PDF 副本会使已有数字签名失效。加密/需密码的文件目前不支持。
- 目标大小无法达成时，报告实际最小结果；不可处理的对象不强制破坏或栅格化。

---

## 3. 压缩策略（当前生效的顺序）

核心原则：**尺寸由版面决定，质量负责达标。** 两者不再挤在同一个贪心池里自由取舍——那正是"某些图片被缩到看不清"的根因。

### 第 0 步：无损清理（与目标大小无关）
删除未被引用的部件、冗余关系；字体子集化与未引用字体清理（视觉无损）。

### 第 1 步：版面归一（几何）
- 解析每张图在页面上的**实际显示宽度**：取 `wp:inline` / `wp:anchor` 上的 `<wp:extent cx cy>`（EMU，914400/英寸），经 `r:embed` 的关系 Id 映射到 `word/media` 部件。
  - ⚠️ 不能匹配 `pic:pic` 内部的 `a:extent`——那是图片自身尺寸不是版面尺寸。曾因此真实文档命中 **0/336**，整条链路静默失效。
- 档位几何基准 `BaseWidth = min(原图宽, 版面显示宽)`，即**任何档位都不超过页面真正显示的大小**。
- 实测：本语料 642.7MP → 141.2MP，**仅这一步就消掉 78% 像素**，且页面上看不出来。

### 第 2 步：保护地板
- 比例梯 `1.00 → 0.92 → 0.84 → 0.76 → 0.68 → P%`（P 默认 60）。
- **地板以下只有照片类还能退两档**（`P×0.75`、`P×0.5`），且是最后手段。
- **图形类（截图/示意图/带文字的图）根本不编码地板以下的档**——保护是结构性的，不依赖分配器自觉。
- **小图豁免**：若 `原图宽 < 版面宽 × P%`，说明它本来比地板还窄，**整条降采样轴对它跳过**，只走原尺寸质量档。否则地板会反噬：比例是相对 `BaseWidth` 算的，一张 120px 图放在 420px 框里会被按自己的比例缩到 64px。

### 第 3 步：质量压缩
- 质量梯 20 档：`95 92 89 86 83 80 76 72 68 64 60 56 52 48 44 40 36 32 28 25`（50 以下刻意加密）。
- 逐图分配（`TierAllocator`）：按 `感知劣化增量 / 省下字节` 贪心推进，再反向 `Trim()` 回退不必要的步骤，使结果贴近目标。
- 代价函数以**版面尺寸**为原点，不是原图尺寸——缩到版面尺寸几乎不计代价。
- 另设 `DownIdx = -1` 的"原尺寸"列（代价 `-0.06`，略优于版面尺寸），使宽松目标仍有地方花字节。

---

## 4. 可调参数

| 参数 | 默认 | UI | 说明 |
|---|---|---|---|
| `TargetBytes` | 0 = 仅无损 | 「压缩到不超过」输入框 + MB/KB | |
| `MinDisplayPct` | **60** | 「图片不小于页面显示尺寸的 __%」 | 保护地板，10–100。越大越清晰、越难达标 |
| `RenderDpi` | 96 | 未暴露 | Word 100% 缩放基准 |
| `AllowDownscale` | true | 「允许降采样（缩小图片尺寸）」 | 关闭时基准退回原图宽，第 1、2 步都不生效 |
| `AllowOpaqueLossy` | true | 「允许高质量有损兜底」 | |
| `AllowWebP` | true | 「允许 WebP（需 Word 2016+）」 | ⚠️ 见 §8 待决问题：用户实际**通常关闭** |
| `AllowRemoveUnusedFonts` / `AllowFontSubsetting` | true | 「允许字体子集化/清理」 | |
| `ImagePerf.UseMozJpeg` | **false** | 无 | 实测不划算，见 §5 |
| `ImagePerf.GraphicJpeg444` | true | 无 | 图形类 JPEG 关闭色度抽样 |

---

## 5. 已被实测否决的路线（**不要再试**）

| 路线 | 结论 |
|---|---|
| **LibJpeg.NET 做 4:4:4** | `CompressionParameters` 只有 `Quality/SmoothingFactor/SimpleProgressive`，抽样与量化表字段是 private。输出与 ImageSharp 差 0.5% 以内，SOF 仍是 2x2/1x1/1x1——同一套 libjpeg 算法的 C# 翻译，零增益。 |
| **WinRT `JpegImagingEncoder`** | .NET 8 Windows SDK 在 10.0.19041 与 22621 都**未投影**该类型，只有 `BitmapEncoder` 和枚举。 |
| **ImageSharp 无法 4:4:4**（早期错误结论） | 错。开关就在 `JpegEncoder.ColorType = JpegEncodingColor.YCbCrRatio444`，实测 SOF `1x1 1x1 1x1`。只有量化表确实不可控。 |
| **MozJPEG（原生）** | 单图微基准确实更强（同体积小 27–39%，同体积 Y/C 都更好），但整包同样压到 10MB：色度更好（0.9961/0.9714 vs 0.9949/0.9566），**亮度反而更差**（0.9883/0.8058 vs 0.9902/0.8766），耗时 **178s vs ~30s**、峰值内存 2.7GB vs 1.5GB。共享同一条质量梯时它的 trellis 只是把比特从亮度搬到色度。要重提必须先做 Moz 专用质量梯。 |
| **在"比例-原图"老档位上挂版面尺寸**（地板 / 天花板 / 额外档组 / 代价惩罚四种） | 四种全部更差（PSNR 35.7 → 33.0–33.7）。**但结论已被 §3 的结构化方案推翻**——问题不在版面数据没用，在于它和字节目标挤在同一个贪心池里。 |
| **重新加权杠杆（降采样代价 1.5→4.0）** | PSNR 38.7→33.2、SSIM 0.9919→0.9570、逐像素一致图 72→0、更慢。约束是总字节，改权重只决定谁被牺牲。 |
| **`WebpEncoder.NearLossless`** | 是 bool 且完全无效（任何设置输出逐字节相同）。 |
| **pngquant / libimagequant** | 按调色板重新量化 alpha，不满足"透明逐字节不变"，且是原生库。 |

---

## 6. 实测基线（语料 `35kv商务文件.docx`）

68,454,604 B ｜ 365 个 zip 条目 ｜ 336 张媒体图（**335 张拿到版面尺寸**）｜ 版心 553px @96dpi ｜ 源图中位宽 1268px，版面中位宽 553px。

### 保护地板扫描（目标 10MB，WebP 关，ImageSharp）

| P | PSNR | 亮度 SSIM 均值/最低 | 色度 SSIM 均值/最低 | 耗时 | 输出 |
|---|---|---|---|---|---|
| 50% | 40.0 | 0.9922 / 0.9340 | 0.9951 / 0.9595 | 27.3s | 3,131,614* |
| **60%（默认）** | 38.8 | 0.9902 / 0.8766 | 0.9949 / 0.9566 | ~30s | 10,477,708（99.92%） |
| 75% | 36.7 | 0.9851 / 0.8863 | 0.9937 / 0.9297 | 32.2s | 10,484,214 |
| 85% | 34.0 | 0.9713 / 0.7412 | 0.9901 / 0.9061 | 34.2s | 10,484,756 |
| 100%（锁死版面） | 34.6 | 0.9759 / 0.7836 | 0.9920 / 0.9124 | 33.7s | 10,485,661 |

\* 50% 行输出列为 3MB 目标下的结果。

**结论：地板越高画质越差，P=100 也差。** 把字节花在页面显示不出的分辨率上，质量只能更狠地降。地板是"清晰度底线"，不是画质旋钮。

### 其它已验证点
- WebP 开、P=60、10MB → 10,437,231（99.5%）达标。
- **3MB 目标在 P=60 下达不到**：停在 3,737,563，提示"在图片不小于页面显示尺寸 60% 的前提下，最小只能到约 3.56MB；需要更小请把保护值调低"。P≤50 可达标。
- 内容一致性校验通过；rels 校验 `entries=364 media=335 relTargetsChecked=353 broken=0`。
- 烟雾测试 **36 项全绿**。

---

## 7. 验收标准

1. **不越地板**：除豁免图外，任何输出图宽度 ≥ 其版面宽度 × P%（实测本语料最小值正好 60%，零越线）。
2. **豁免图保持原尺寸**：`原图宽 < 版面宽 × P%` 的图，所有档位宽度 == 原图宽。
3. **透明不被破坏**：不出现不透明↔全透明的状态翻转（见 §8 的已知例外）。
4. **内容一致**：文本/段落/表格/图片引用数逐项一致。
5. **达标或明确说明为什么达不到**：达不到时必须指出是保护值挡住，而不是静默超标。

### 测试与验证工具

**常驻**
| 命令 | 用途 |
|---|---|
| `dotnet build WordCompress.sln -c Release` | 全量构建（0 错误为门禁） |
| `dotnet run --project tests/WordCompress.Smoke -c Release --no-build` | **36 项快速门禁**，全绿才算改对 |

**临时探针——当前仓库里不存在，需要时按下表重建**（历史上被清理过两次；`tmp_*` 目录随时可能消失，不要假设它们还在）

| 探针 | 作用 | 重建要点 |
|---|---|---|
| `tmp_run` (wcrun.exe) | 真实文件端到端：`wcrun <目标MB> <P> [nowebp]`，`WCMOZ=1` 开 MozJPEG | `net8.0` 控制台，引用 Core；`CompressOptions{TargetBytes, MinDisplayPct, AllowWebP, AllowDownscale=true, AllowOpaqueLossy=true, AllowRemoveUnusedFonts, AllowFontSubsetting}`；语料用 `Directory.GetFiles(root,"*.docx")` 取最大那个，**别把中文文件名写进 .cmd/.ps1** |
| `tmp_probe/qa` | 分平面画质：PSNR、亮度/色度分块 SSIM、**宽度/版面比** | 只依赖 ImageSharp；参考图先缩到输出尺寸再比（量编码损失而非分辨率损失）；SSIM 用 8x8 分块、`c1=6.5025 c2=58.5225`、分子 `(2*m1*m2+c1)*(2*v12+c2)`；透明像素按白底合成后取 Y/Cb/Cr 三平面 |
| `tmp_probe/alphacheck` | alpha 差异像素、最大 \|ΔA\|、**透明状态翻转数** | 翻转判定 = `(a.A==0) != (b.A==0)`；只看亮度指标会漏掉色度/透明问题 |
| `tmp_disp` | 版面尺寸命中率、版心宽度、**豁免命中数**、像素总量 | 直接调 `ReferenceGraph.MediaDisplaySizes` / `ContentWidthPx` |
| `tmp_probe/smokediag` | 单张图落在哪个尺寸、档位实际宽度 | 用于诊断"检查为什么假通过" |

> 重建后这些目录属于临时产物，用完可删；**指标定义以本表为准**，否则不同轮次的数字没法比较。

---

## 8. 已知取舍与待决问题

1. **透明图缩放会插值 alpha 边缘。** 关掉 WebP 的 10MB 输出里有 2 张 alpha 有变化：一张无害（664 像素，最大 ΔA=4，零翻转）；另一张 image313 有 13,274 像素变化、最大 ΔA=22，其中 **3,733 个像素从"完全透明"变成"极淡不透明"**。没有像素从 0 跳到 255，属于边缘羽化而非透明被抹掉，但"不能改变透明"严格按字面读的话，只要缩放就做不到逐字节一致。**待决：是否让带真实的透明的图禁止缩放。**
2. **UI 的 WebP 默认勾选，但用户说实际通常关闭。** 主测试路径是 WebP 关。建议把默认改为不勾选，或记住上次选择。
3. **`GraphicJpeg444` 的收益是在旧"比例-原图"档位下测的**（当时 PSNR 38.7→39.2、色度最低 0.8644→0.9529）。版面驱动重构后**未重新 A/B**，默认仍为 true。
4. **小图豁免在 35kv 语料上命中 0 张**，输出逐字节未变。逻辑已由单元级测试证明有效（关掉豁免会报 `64/72/82/91/101/110/120`），但**尚未在真实用户文件上观察到触发**。需要在含大量行内小图（logo、公式截图、图标）的文档上验证。
5. **达标不再无条件可达**：这条推翻了早期"无论如何都需要达到目标大小"的约定，改为"分层让步"。

---

## 9. 工程环境陷阱（本项目反复踩到）

- **分离进程执行**：后台化的 Bash 运行会被限到约 3.9/16 核，长任务要用 `Start-Process` 起独立窗口再等。
- **构建锁**：WordCompress.App 窗口开着时 `dotnet build` 报 MSB3027。
- **PowerShell 读 .ps1 用 ANSI**：脚本里写中文字面量会解析失败（连注释都不行）。改用 ASCII，或把中文放进数据文件。
- **控制台日志是 GBK**：读时用 `iconv -f GBK -t UTF-8` 或 PowerShell `-Encoding UTF8`。
- **bash 里 `"$f"` 混在转义反斜杠路径中会静默失效**，导致工具拿到字面量路径。
- **`python3` 在本机是空壳**：脚本"成功"但什么都没改。用 node 或 Edit 工具。
- **`DocxArchive.TryGet` 只认完整部件路径**：`TryGet("photo.jpeg")` 永远查不到，会让检查静默空过。按不含扩展名的文件配对来查。
- **无桌面会话**：`CopyFromScreen` 报"参数无效"、UIAutomation 读 TextBox 值恒为空。UI 视觉验证只能人工做。

### 验证纪律（血泪教训）
**任何新的保真/回归检查，必须先证明它在旧行为下会失败，才可信。** 本项目三次写出"假通过"的检查：
1. 配对方式错（`TryGet` 裸文件名）→ 覆盖数 0；
2. 端到端目标太宽松，分配器根本不碰那张图；
3. 测试图是纯色 PNG（几百字节），任何 JPEG 档都更大，被"档位不得大于原样保留"的钳制全部打回，几何差异被完全掩盖。

最终能判真假的做法：**直接构造档位表断言每档实际宽度**，用随机噪声图，并配一个"对照组必须会缩"的断言。合成资产无法触发缺陷时，就把 helper 提成 public static 直接测真实几何。

---

## 10. 打包与分发

### 推荐：自包含单文件（目标机不需要装 .NET）

```
dotnet publish src/WordCompress.App -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

实测产物：`publish/win-x64/WordCompress.App.exe` **84,164,317 B（约 81MB）**，另有 2 个 `.pdb`（调试符号，**分发时删掉**，会泄露源码结构）。已验证双击即可启动（950x700 主窗口、5 个按钮），机器上没装 .NET 8 也能跑。

要点：
- `IncludeNativeLibrariesForSelfExtract=true` **必须加**——MozJpegSharp 的原生 `turbojpeg.dll` / `vcruntime140.dll` 在 `runtimes/` 下，不加就不会进单文件，运行时 P/Invoke 直接失败（MozJPEG 会静默回退到 ImageSharp，功能不坏但你以为开了其实没开）。
- 单文件首次运行会把原生库解包到 `%TEMP%\.net\WordCompress.App\`，属正常行为，不是残留垃圾。
- 32 位系统改 `-r win-x86`；要一份包兼容两者就分别发两个 exe，别用 `AnyCPU`（WPF 自包含不支持）。
- 想减小体积可以把 `ImagePerf.UseMozJpeg` 默认关掉的同时移除 `MozJpegSharp` 包引用，能省约 2MB 原生库——但目前它已默认关闭且随时可开，留着更灵活。

### 备选：依赖框架（体积小，但要装运行时）

```
dotnet publish src/WordCompress.App -c Release --self-contained false -o publish/fd
```

实测 **6.9MB、7 个文件**（exe 仅 151KB + 6 个 dll）。代价是目标机必须装 **.NET 8 Windows Desktop Runtime**（注意是 Desktop 运行时，普通 ASP.NET/Core 运行时跑不了 WPF）。适合内部机器已经装过、或者要反复更新换版本的场景——升级只换 6.9MB，不用重下 81MB。

### 分发时必须提醒对方的两件事

1. **没有代码签名 → SmartScreen 拦截。** 未签名的 exe 在 Windows 10/11 上会弹"Windows 已保护你的电脑"，需要点"更多信息 → 仍要运行"。这是缺签名的正常表现，不是文件有问题；**务必在发给别人时说清楚，否则对方会以为中了病毒**。要彻底消除需要代码签名证书（OV 或 EV），属外部采购，本项目当前没有。
2. **首次启动会被杀软/EDR 扫描**，单文件解包行为有时会触发额外关注；如果公司环境有终端管控，建议改用依赖框架版（多文件、不解包）通常更顺。

> 打好的 `publish/` 已在 `.gitignore` 里，不要提交进仓库。

---

## 11. 代码地图

| 文件 | 职责 |
|---|---|
| `src/WordCompress.Core/Compressor.cs` | 管线编排、质量梯与 `DisplayLadder`、档位搜索、达标判定与提示 |
| `src/WordCompress.Core/PdfCompressor.cs` | MuPDF.NET PDF 清理、页面图像几何、图像替换与逐页文本校验 |
| `src/WordCompress.Core/ImageLadder.cs` | `MediaImage` 档位与编码、版面几何（`BaseWidth`/`SizeProtected`/`DownscaleTargetW`）、`TierCost`、内容分类、`SlotLayout`、`ImagePerf`/`ImageMemory` |
| `src/WordCompress.Core/ReferenceGraph.cs` | `.rels` 解析、部件可达性、**`MediaDisplaySizes`（版面尺寸）**、`ContentWidthPx`（版心） |
| `src/WordCompress.Core/TierAllocator.cs` | 逐图档位贪心分配 + `Trim` + `Calibrate` |
| `src/WordCompress.Core/LosslessCleaner.cs` | 未引用部件清理 |
| `src/WordCompress.Core/FontProcessor.cs` / `TtfSubsetter.cs` | 字体清理与子集化 |
| `src/WordCompress.Core/Validator.cs` | 内容一致性指纹 |
| `src/WordCompress.Core/ZipUtil.cs` | zip 构建、deflate 长度缓存（峰值内存关键） |
| `src/WordCompress.App/MainWindow.xaml(.cs)` | 文件列表、目标大小、保护值输入、进度与取消 |

---

## 12. 其它

- **仓库根目录有 3 个我的残留文件**：`mj.json`、`s.json`、`search.json`（NuGet 查询的空/失败输出），以及 `35kv商务文件.docx`（基准语料，**不要删**）。前三个可以随手删掉，本次因权限层拦截未能删除。
- **本文与自动记忆的关系**：`~/.qoder-cn/projects/.../memory/` 下的四份记忆卡片记录了同样的结论与更细的踩坑过程。两者若冲突，**以本文为准并同步更新本文**；记忆卡片可能停留在某次实验当时的状态。
- **改动前必读顺序**：§2 硬性约束 → §3 策略 → §5 已否决路线 → §9 环境陷阱。跳过 §5 是本项目最大的时间浪费来源。
