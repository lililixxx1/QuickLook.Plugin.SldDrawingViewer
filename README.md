# QuickLook.Plugin.SldDrawingViewer

[QuickLook](https://github.com/QL-Win/QuickLook) 插件:在资源管理器里选中 SOLIDWORKS 工程图(`.slddrw`)按空格,直接预览图纸。

不依赖 SolidWorks,不启动它的进程,只读文件本身:把工程图保存时写进文件的内嵌图像解出来显示,并读出幅面、比例等属性。插件结构参考了 [Mostafa214/QuickLook.Plugin.StepViewer](https://github.com/Mostafa214/QuickLook.Plugin.StepViewer)。

## 功能

- **预览图纸**:显示 SOLIDWORKS 保存工程图时生成的内嵌图像,自动裁掉四周的空白边。窗口按图的大小打开,开窗就是 1:1(一个图像像素对一个屏幕像素)。
- **缩放平移**:滚轮缩放(围绕鼠标位置,一格 1.2 倍,经过"适应窗口"和"100%"时先停一档),按住左键拖动平移,双击图纸在"适应 / 1:1"之间切换。
- **工具条**:适应、1:1、反色(白线黑底)、属性;反色和属性的选择会记住,下次打开沿用。
- **属性面板**:幅面(按文件里的图纸宽高识别成 A4 / A3 / ANSI 等)、比例、图纸张数和名称、引用的模型、视图数、保存者、修改 / 创建时间、文件大小、自定义属性。
- **"更多"菜单**:复制图像、导出为 PNG(固定 96 DPI,不随屏幕缩放变化)。
- **窗口标题**带上幅面和比例,例如 `A3 · 420×297 mm · 1:1 - 阀体.SLDDRW`。
- 跟随 QuickLook 的深色 / 浅色主题;界面有英文、简体中文、繁体中文。
- 打不开时说明原因:不是工程图、文件里没有预览图像、文件不存在、没有权限、读取失败、解析失败。

## 安装

要求 QuickLook 4.x(在 4.6.0 上开发验证,.NET Framework 4.8)。

双击 `dist\QuickLook.Plugin.SldDrawingViewer.qlplugin`,QuickLook 会自己装好。也可以手动:把 `bin\` 里的三个文件放进

```
%APPDATA%\pooi.moe\QuickLook\QuickLook.Plugin\QuickLook.Plugin.SldDrawingViewer\
```

然后重启 QuickLook。卸载就是删掉这个目录。

## 构建

不需要 .NET SDK、MSBuild 工程或 NuGet。脚本直接调用 Visual Studio 2022 / Build Tools 自带的 Roslyn 编译器(`csc.exe`),引用本机已安装的 QuickLook 自带的 `QuickLook.Common.dll`。

- Visual Studio 2022 Build Tools,勾选".NET 桌面生成工具"工作负载
- 已安装的 QuickLook(找不到时用 `-QuickLookPath <QuickLook 目录>` 指定)

```powershell
.\build.ps1                                  # 编译到 .\bin
.\build.ps1 -SelfTest -SampleDir <目录或文件>  # 再跑离线自测(不给样本时只跑合成用例)
.\build.ps1 -UiSmoke -SampleDir <目录或文件>   # 再跑 UI 冒烟测试(取前 5 个和最后 1 个样本)
.\build.ps1 -Package                         # 生成 dist\QuickLook.Plugin.SldDrawingViewer.qlplugin
.\build.ps1 -Install [-Launch]               # 停掉 QuickLook,装进它的插件目录,再启动
```

## 测试

| 脚本 | 做什么 |
| --- | --- |
| `build.ps1 -SelfTest` | 不开窗口。解出每个样本的预览,核对尺寸、裁剪框、像素哈希,合成各种属性组合验证幅面识别,用截断 / 伪造的文件验证不会崩溃。 |
| `build.ps1 -UiSmoke` | 把查看器控件放进真实的 WPF 窗口,按脚本缩放、切换按钮、换主题、挪到另一块缩放比例不同的屏幕,逐步断言并截图到 `build\uismoke\shots\`。 |
| `tools\QuickLookHostTest.ps1` | 装好之后在**真实的 QuickLook** 里回归:通过 QuickLook 的命名管道打开预览,用 UI Automation 读状态、切换按钮,用真实鼠标滚轮 / 拖动 / 点"更多"菜单,每一步截图。 |

```powershell
.\tools\QuickLookHostTest.ps1 -OutDir <截图目录> -SampleList <清单文件> [-More]
```

清单文件每行一个工程图路径(UTF-8)。第一个样本走完整的交互流程;清单末尾可以放一个损坏的文件和一个 `~$` 开头的锁定文件,用来覆盖错误提示和交回默认查看器这两条路径。脚本会移动鼠标,结束时放回原处。

## 原理

- 新版 SolidWorks 的 `.slddrw` 是一个扁平的压缩块容器:若干成员,每个成员带固定长度的块头,内容是压缩过的。旧版的是 OLE 复合文档(流 `Preview`、`PreviewPNG`、`Images\Sheet_N` 等)。两种都能读。
- 预览图像是保存时的图形区截图(DIB),不是矢量数据;属性来自文档里的 `SW-` 属性集(自定义属性流)和摘要信息。
- 幅面不直接信任文件里的文字标签:样本里英文名的"图纸宽度"永远是陈旧的值,所以按宽高(米)反查标准幅面,再和标签核对。

## 限制

- **预览是保存时的截图**,清晰度取决于保存时的设置,放大后会糊。文件里没有预览图像时(保存时关掉了生成预览)无法显示,面板里会提示。要高清输出得在 SolidWorks 里打印或导出 PDF。
- 查看器显示的是文件的主预览(保存时激活的那张图纸)。手头的样本全是单图纸,多图纸工程图没有实测。
- 混合 DPI 的多显示器环境里,QuickLook 按主屏的缩放比例换算窗口尺寸。实测鼠标放在副屏上时预览窗仍然开在主屏、是 1:1;预览窗落到另一块缩放比例不同的屏上的情形没有实测,那时开窗不一定正好是 1:1。
- `~$` 开头的锁定文件(工程图在 SolidWorks 里打开时产生)不接管,留给 QuickLook 的默认文件信息面板。
- 只在 Windows 10 + QuickLook 4.6.0 + 125% / 100% 双屏上验证过。
