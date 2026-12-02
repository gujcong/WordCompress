# WordCompress · Word / PDF 文档压缩工具

把 `.docx` 或 `.pdf` 压缩到指定大小以内的 Windows 桌面程序，**保留文档文字和结构，并保护透明图片**。

面向的场景是投标文件、商务标书这类"图片很多很大、必须压到邮件附件限制以内，但图片和文字都必须还能看清"的文档。

---

## 它解决什么问题

常规做法是"所有图片按同一个比例压"，结果是小图（logo、公式截图、图标）被压到没法辨认，大图还是糊。

这个工具的思路是**尺寸由版面决定，质量负责达标**：

1. 先做无损清理——删除未被引用的部件、嵌入字体子集化。
2. 读取每张图**在页面上实际显示的大小**（`wp:extent`），把档位基准设成这个尺寸。页面显示不出来的分辨率不会浪费字节——这一步在真实语料上单独消掉了 78% 的像素，而页面上看不出任何差别。
3. 保护下限：任何图片都不会被缩到小于其页面显示尺寸的一定比例（默认 60%，界面可调）。截图/示意图这类带文字的图**根本不会生成越过下限的档位**，是结构性保证而非算法自觉；本来就已经比下限小的图整条缩放轴跳过。
4. 剩下的体积差由**降低编码质量**逐图分摊，按"每单位画质损失省下多少字节"择优推进，再回退掉不必要的步骤让结果贴近目标。

## 硬性保证

- 文本、段落、表格、图片引用数量逐项一致，输出前做指纹校验。
- 带真实透明的 PNG 不会被合成到背景色上，透明通道保留。
- 能容忍真实文档里不规范的结构（单引号属性、指向缺失部件的关系）；媒体改名时同步所有 `.rels`，不会让图片在 Word 里静默消失。

---

## 环境要求

- 构建：.NET 8 SDK（Windows）
- 运行：Windows 10/11 x64；用自包含包时**不需要**装 .NET
- PDF 支持由 MuPDF.NET 4.1.1 提供，按 Artifex Community License 仅限个人/非商业使用；商业用途需另行取得授权。

## 构建与运行

```
git clone https://github.com/gujcong/WordCompress.git
cd WordCompress
dotnet build WordCompress.sln -c Release
dotnet run --project src/WordCompress.App -c Release
```

## 测试

```
dotnet run --project tests/WordCompress.Smoke -c Release
```

36 项门禁：内容一致性、透明保真、rels 可达、字体子集化、版面保护下限不被越过、小图豁免、缩放不得补边、内存自适应并行度等。

端到端基线测试需要基准语料 `35kv商务文件.docx`（68MB 真实投标文件，**不入库**，含商务敏感内容）。把它放到仓库根目录即可，工具按"最大的 `*.docx`"自动发现。

## 打包分发

```
# 自包含单文件，约 81MB，对方免装 .NET（推荐）
dotnet publish src/WordCompress.App -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish/win-x64

# 依赖框架，约 6.9MB，对方需装 .NET 8 Windows Desktop Runtime
dotnet publish src/WordCompress.App -c Release --self-contained false -o publish/fd
```

发出去之前删掉同目录的 `.pdb`。未签名 exe 会触发 SmartScreen 提示，需要提前告知对方点「更多信息 → 仍要运行」。

---

## 使用

1. 「添加文档…」选择 `.docx` / `.pdf`，或直接拖文件进窗口，支持批量。
2. 填「压缩到不超过」的目标大小（MB/KB；留空或 0 = 只做无损优化）。
3. 按需调整「图片不小于页面显示尺寸的 __%」——越大越清晰但越难达标。
4. 点「开始压缩」，逐个文件显示进度百分比，可随时取消。
5. 输出写在源文件同目录，命名 `<原名>_compressed.<原扩展名>`，重名自动追加序号。

PDF 采用对象级压缩：清理未引用对象并压缩流，再提取可处理的嵌入图片，按图片在页面上的最大显示宽度套用保护下限和质量档。文字、矢量绘图和页面结构保留，输出前逐页核对文本与页数。PDF 图片格式不支持 WebP，因此该选项仅作用于 DOCX。带独立透明蒙版的图片、行内图片和不支持解码的图像对象保留原样；PDF 中若含数字签名，保存修改后的副本会使原签名失效。

选项说明：

| 选项 | 默认 | 影响 |
|---|---|---|
| 允许高质量有损兜底 | 开 | 不透明图片可用 JPEG 有损档 |
| 允许降采样 | 开 | 关掉则完全不改变图片尺寸 |
| 允许 WebP | 开 | 体积更小但需 Word 2016+ 才能正常显示 |
| 允许字体子集化/清理 | 开 | 视觉无损 |

## 已知取舍

- **保护下限优先于目标大小。** 守住 60% 下限时，68MB 语料最小只能到约 3.56MB，压不进 3MB 目标——此时会明确提示是保护值挡住了，而不是静默超标或谎报达标。
- **透明图片被缩放时，alpha 边缘会被插值。** 不会把透明合成到背景上、也没有像素从全透明直接跳到不透明（实测最大单像素变化 ΔA=22），但确实存在少量"全透明 → 极淡不透明"的边缘羽化。严格逐字节一致的 alpha 只在图片尺寸未变时成立。
- MozJPEG 已接入但默认关闭：单图微基准更强，整包实测却是用亮度收益和约 6 倍耗时换色度收益，不划算。
- PDF 压缩不会做 PDF 字体子集化；无法安全修改的图像对象会原样保留，因此可能达不到目标大小。数字签名在任何 PDF 保存修改后都会失效。

---

## 详细文档

**[docs/requirements.md](docs/requirements.md)** 是单一事实来源：完整参数与默认值、实测基线数据、保护值扫描曲线、验收标准、以及**已被实测否决的路线清单**（LibJpeg.NET、WinRT 编码器、四种版面尺寸接法、重新加权杠杆等）。改动这个项目前请先读它，尤其是第 5 节和第 9 节——跳过它们是本项目最大的时间浪费来源。

## 项目结构

```
src/WordCompress.Core/    压缩逻辑（不依赖 UI）
  Compressor.cs           管线编排、档位表构建、达标判定
  PdfCompressor.cs        PDF 对象清理、图片替换和文本校验（MuPDF.NET）
  ImageLadder.cs          版面几何、档位编码、内容分类、代价函数
  ReferenceGraph.cs       .rels 解析、版面显示尺寸提取
  TierAllocator.cs        逐图档位分配
src/WordCompress.App/     WPF 界面
tests/WordCompress.Smoke/ 烟雾测试（36 项）
docs/requirements.md      需求与决策记录
```
