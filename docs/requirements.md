# WordCompress 需求与实现说明

本文记录 WordCompress 的产品需求、当前实现约束、参数、验证方法和发布配置，供维护者参考。面向用户的安装与使用说明请参见仓库根目录的 `README.md`。

## 1. 产品目标

WordCompress 是 Windows 桌面程序，用于将 `.docx` 或 `.pdf` 文档压缩到用户指定的目标大小以内，并尽可能接近目标。

- 支持拖放、多选和批量处理；逐文件显示进度，并支持取消。
- 输出写入源文件所在目录，命名为 `<原名>_compressed.<原扩展名>`；文件名冲突时追加序号。
- 技术架构：.NET 8 / WPF（`net8.0-windows`）、独立逻辑库（`net8.0`）及冒烟测试工程。
- 主要依赖：`SixLabors.ImageSharp` 3.1.11、`SixLabors.ImageSharp.Web` 3.2.0、`MozJpegSharp` 3.0.8、`MuPDF.NET` 4.1.1。
- MuPDF.NET 使用 Artifex Community License；商业用途需取得 Artifex 商业授权。

## 2. 产品约束

1. 文档文本、段落、表格和图片引用数量在处理前后保持一致；输出前由 `Validator.Fingerprint` 校验。
2. 真实透明 PNG 不合成到背景色。透明图片使用无损格式；用户显式允许 WebP 有损时除外。缩放可能因插值改变透明边缘。
3. OPC 解析兼容真实文档中的非规范属性及指向缺失部件的关系。媒体改名时同步更新相关 `.rels` 文件。
4. 不支持动图；此类输入不在产品需求范围内。
5. 图片并行度依据运行时可用物理内存调整。
6. PDF 仅替换嵌入图片对象并清理或重压缩对象流，不对页面栅格化；输出前核对页数与逐页文本。

### PDF 支持范围

- 使用 MuPDF.NET 获取页面中图片及其边界框；共享图像以最大显示宽度作为几何基准。
- 使用与 DOCX 相同的无损清理、版面归一、保护下限、质量梯及逐图分配策略。PDF 不支持 WebP，也不进行字体子集化。
- 当前可替换 MuPDF 可提取且 ImageSharp 可解码的 JPEG、PNG、BMP、TIFF 图片。无 xref 的行内图片、带独立 `/SMask` 的图片及 JPX/JBIG2 等编码保持原样。
- 保存修改后的 PDF 副本会使现有数字签名失效；加密或需要密码的文件暂不支持。
- 若无法达到目标大小，报告可实现的结果；不支持的对象不强制栅格化或破坏。

## 3. 压缩策略

核心策略是先依据版面显示尺寸控制像素，再通过编码质量调整文件大小。

### 3.1 无损清理

删除未被引用的部件和冗余关系；可清理未引用字体并对子集化字体进行处理。

### 3.2 版面归一

- 从 `wp:inline` 或 `wp:anchor` 的 `<wp:extent cx cy>` 读取图片在页面上的显示尺寸，经 `r:embed` 关系映射到 `word/media` 部件。
- 图片几何基准为 `BaseWidth = min(原图宽, 版面显示宽)`，不超过实际显示所需尺寸。
- 当前基准语料处理前为 642.7MP，归一后为 141.2MP。该数据仅用于实现性能跟踪，不代表所有文档的结果。

### 3.3 图片尺寸保护

- 常规比例档位为 `1.00、0.92、0.84、0.76、0.68` 及用户设置的保护比例 P（默认 60%）。
- 仅照片类图像可在保护比例以下使用两个兜底档位（P×0.75、P×0.5）。
- 截图、示意图等图形类图像不生成低于保护比例的档位。
- 原图宽度小于版面宽度乘以 P 的图片跳过降采样，仅使用原尺寸质量档。

### 3.4 质量压缩

- 质量档位：`95、92、89、86、83、80、76、72、68、64、60、56、52、48、44、40、36、32、28、25`。
- `TierAllocator` 根据感知劣化增量与节省字节数分配逐图档位，并通过回退不必要步骤使结果接近目标。
- 代价函数以版面尺寸为基准；另有原尺寸档位，供目标较宽松时使用。

## 4. 可调参数

| 参数 | 默认值 | 用户界面 | 说明 |
|---|---:|---|---|
| `TargetBytes` | 0 | 压缩到不超过（MB/KB） | 0 表示仅无损优化 |
| `MinDisplayPct` | 60 | 图片不小于页面显示尺寸的百分比 | 保护下限，范围 10–100 |
| `RenderDpi` | 96 | 未开放 | Word 100% 缩放基准 |
| `AllowDownscale` | true | 允许降采样 | 关闭时不缩小图片尺寸 |
| `AllowOpaqueLossy` | true | 允许高质量有损兜底 | 允许不透明图片使用 JPEG 有损档 |
| `AllowWebP` | true | 允许 WebP | Word 2016 或更新版本支持 |
| `AllowRemoveUnusedFonts` / `AllowFontSubsetting` | true | 允许字体子集化/清理 | 视觉无损处理 |
| `ImagePerf.UseMozJpeg` | false | 未开放 | 原生 MozJPEG 编码器 |
| `ImagePerf.GraphicJpeg444` | true | 未开放 | 图形类 JPEG 使用 4:4:4 色度采样 |

## 5. 当前验证基线

基准语料为 `35kv商务文件.docx`（68,454,604 B，365 个 ZIP 条目，336 张媒体图，其中 335 张取得版面尺寸）。该文件含商务内容，不纳入仓库；测试需由维护者自行提供。

保护比例扫描结果和质量指标属于内部性能基线，不作为面向用户的画质承诺。关键观察：保护比例为 60% 时，基准文件可压缩至约 10 MB；3 MB 目标在该保护比例下无法达到，程序应明确说明原因。不同输入文件的结果会有差异。

## 6. 验收标准与验证命令

1. 除豁免图及明确的照片类兜底档位外，输出尺寸符合保护规则。
2. 小于保护下限的图片保持原始宽度。
3. 透明图片不合成背景；缩放插值可能改变边缘 alpha 值。
4. 文本、段落、表格和图片引用数量一致。
5. 无法达到目标时明确说明原因及可实现结果。

```powershell
dotnet build WordCompress.sln -c Release
dotnet run --project tests/WordCompress.Smoke -c Release
```

冒烟测试覆盖内容一致性、透明通道、关系可达性、字体处理、版面保护规则、降采样行为和内存自适应并行度等。端到端基准验证需提供上述基准语料。

## 7. 已知限制

- 图片保护优先于目标大小；较高保护比例可能导致输出超过目标。
- 透明图片缩放可能使透明边缘出现轻微插值变化；透明通道不会被合成到背景色。
- MozJPEG 默认关闭。当前基准中其处理耗时和峰值内存较高，尚未针对独立质量档重新评估。
- PDF 不进行字体子集化；不可处理的图片保持原样，可能影响压缩幅度。修改后的 PDF 数字签名失效。
- WebP 默认值当前为开启；如需调整产品默认行为，应同步更新界面、本文及 README。

## 8. 发布配置

### 自包含单文件

```powershell
dotnet publish src/WordCompress.App -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

`IncludeNativeLibrariesForSelfExtract=true` 用于将原生依赖纳入发布包。单文件首次运行时会将原生库解压到临时目录。

### 依赖框架版本

```powershell
dotnet publish src/WordCompress.App -c Release --self-contained false -o publish/fd
```

目标计算机需安装 .NET 8 Windows Desktop Runtime。发布前应从分发目录移除 `.pdb` 调试符号文件。未签名程序可能显示 Windows SmartScreen 提示。

## 9. 主要代码模块

| 文件 | 职责 |
|---|---|
| `src/WordCompress.Core/Compressor.cs` | 压缩流程、档位构建与目标判断 |
| `src/WordCompress.Core/PdfCompressor.cs` | PDF 对象处理、图片替换与文本校验 |
| `src/WordCompress.Core/ImageLadder.cs` | 图片档位、版面几何、代价函数与内容分类 |
| `src/WordCompress.Core/ReferenceGraph.cs` | `.rels` 解析、部件可达性及版面尺寸 |
| `src/WordCompress.Core/TierAllocator.cs` | 逐图档位分配及结果校准 |
| `src/WordCompress.Core/LosslessCleaner.cs` | 未引用部件清理 |
| `src/WordCompress.Core/FontProcessor.cs` / `TtfSubsetter.cs` | 字体清理与子集化 |
| `src/WordCompress.Core/Validator.cs` | 内容一致性指纹校验 |
| `src/WordCompress.Core/ZipUtil.cs` | ZIP 构建与压缩数据缓存 |
| `src/WordCompress.App/MainWindow.xaml(.cs)` | 文件列表、参数、进度和取消界面 |
