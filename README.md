# WordCompress

WordCompress 是一款适用于 Windows 的 Word（`.docx`）和 PDF 文档压缩工具。用户可以设置目标文件大小，并在压缩图片时控制图片相对于页面显示尺寸的最小比例。

## 功能

- 支持 `.docx` 和 `.pdf` 文件，可批量添加或拖放文件。
- 可设置目标大小；留空或设为 0 时仅执行无损优化。
- 支持设置图片尺寸保护比例，默认值为页面显示尺寸的 60%。
- 保留文档文本、段落、表格和图片引用；压缩完成前会进行内容校验。
- 保留 PNG 透明通道，不将透明图片合成到背景色。
- 显示处理进度，支持取消任务。
- 压缩文件输出到源文件所在目录，文件名为 `<原名>_compressed.<扩展名>`；如文件名冲突，会自动追加序号。

## 系统要求

- Windows 10 或 Windows 11，x64
- 开发和构建需要 .NET 8 SDK
- 使用依赖框架版运行时需要 .NET 8 Windows Desktop Runtime

PDF 功能由 MuPDF.NET 提供。该依赖采用 Artifex Community License，仅适用于个人及非商业用途；商业使用需向 Artifex 获取相应授权。

## 获取与构建

```powershell
git clone <本仓库地址>
cd WordCompress
dotnet build WordCompress.sln -c Release
dotnet run --project src/WordCompress.App -c Release
```

## 使用方法

1. 通过“添加文档”选择 `.docx` 或 `.pdf` 文件，也可以将文件拖入窗口。支持批量处理。
2. 设置“压缩到不超过”的目标大小，单位可选 MB 或 KB。留空或输入 0 表示仅执行无损优化。
3. 根据需要调整“图片不小于页面显示尺寸的”百分比。比例越高，图片尺寸保护越严格，也越可能无法达到目标大小。
4. 点击“开始压缩”。处理过程中可查看进度或取消任务。
5. 在源文件所在目录查看生成的压缩文件。

## 文件格式说明

### Word 文档（DOCX）

工具会清理未使用的部件，并根据图片在页面上的显示尺寸生成压缩档位。默认保护比例为 60%。页面中含有文字的截图和示意图会遵循保护下限；本身小于下限的图片不会继续缩小。可选项包括有损压缩、降采样、WebP 和字体清理/子集化。WebP 需要 Word 2016 或更新版本支持。

### PDF 文档

工具会清理未引用对象、压缩对象流，并尝试压缩可识别的嵌入图片；不会将页面栅格化。文字和矢量内容会保留，并在处理后核对页数和文本。

目前无法处理的图片对象会原样保留，因此输出文件可能无法达到目标大小。PDF 中的数字签名会在保存修改后的副本时失效。加密或需要密码的 PDF 暂不支持。

## 压缩结果与限制

当目标大小低于图片保护设置所允许的最小体积时，程序会说明未能达到目标的原因。可适当降低保护比例，或提高目标大小。

缩放带透明通道的图片时，透明边缘可能因插值产生轻微变化；透明内容不会被合成到背景色。若要求透明像素完全不变，请避免缩放相关图片。

## 验证

运行冒烟测试：

```powershell
dotnet run --project tests/WordCompress.Smoke -c Release
```

当前测试覆盖内容一致性、透明通道、关系引用、字体处理、图片尺寸保护和并行度等功能。

## 发布构建

### 自包含单文件（推荐）

目标计算机无需预装 .NET：

```powershell
dotnet publish src/WordCompress.App -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

### 依赖框架版本

体积较小，目标计算机需安装 .NET 8 Windows Desktop Runtime：

```powershell
dotnet publish src/WordCompress.App -c Release --self-contained false -o publish/fd
```

分发时请勿包含 `.pdb` 调试符号文件。未签名的 Windows 程序可能显示 SmartScreen 提示。

## 项目结构

```text
src/WordCompress.Core/     文档压缩与校验逻辑
src/WordCompress.App/      WPF 桌面应用
 tests/WordCompress.Smoke/ 冒烟测试
 docs/requirements.md      需求、参数与实现约束
```

## 许可证

请在发布前补充本项目的许可证信息。PDF 支持所用 MuPDF.NET 另受 Artifex Community License 约束，详见上文。
