using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScrcpyGui;

// 실행 파일만 받은 사용자도 외부 구성 요소의 라이선스 원문을 볼 수 있게 한다.
public partial class MainWindow
{
    private Button CreateNoticesButton()
    {
        var button = new Button { Content = "외부 구성 요소 라이선스 보기", HorizontalAlignment = HorizontalAlignment.Left, Background = (Brush)FindResource("SurfaceRaised"), Padding = new Thickness(14, 7, 14, 7) };
        button.Click += (_, _) => ShowNotices();
        return button;
    }

    private void ShowNotices()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("THIRD-PARTY-NOTICES.txt");
        if (stream is null) { SetStatus("라이선스 고지가 포함되지 않은 실행 파일입니다."); return; }
        using var reader = new StreamReader(stream);
        var dialog = CreateDarkDialog("외부 구성 요소 라이선스", 760, 620);
        var close = new Button { Content = "닫기", IsCancel = true, MinWidth = 96, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Background = (Brush)FindResource("SurfaceRaised") };
        var text = new TextBox { Text = reader.ReadToEnd(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(text, "외부 구성 요소 라이선스 원문");
        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close); panel.Children.Add(text);
        dialog.Content = panel;
        dialog.ShowDialog();
    }
}
