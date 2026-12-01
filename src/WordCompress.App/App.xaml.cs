using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WordCompress.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 部分显卡驱动/远程桌面下 WPF 硬件加速首帧不合成，界面要等窗口尺寸变化才绘制
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);
    }
}
