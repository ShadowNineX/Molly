using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace Molly;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        var assetsDirectory = Path.GetDirectoryName(typeof(MainWindow).Assembly.Location) ?? AppContext.BaseDirectory;
        var icon = Path.Combine(assetsDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        RootFrame.Loaded += SizeForDisplay;
        RootFrame.Navigate(typeof(MainPage));
        var titleBar = ((MainPage)RootFrame.Content).WindowTitleBar;
        var titleBarIcon = Path.Combine(assetsDirectory, "Assets", "Square44x44Logo.scale-200.png");
        if (File.Exists(titleBarIcon))
        {
            titleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(titleBarIcon)) };
        }

        SetTitleBar(titleBar);
    }

    private void SizeForDisplay(object sender, RoutedEventArgs e)
    {
        RootFrame.Loaded -= SizeForDisplay;

        RectInt32 workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = RootFrame.XamlRoot?.RasterizationScale ?? 1;
        int inset = (int)Math.Round(16 * scale);
        int width = Math.Min((int)Math.Round(1180 * scale), Math.Max(1, workArea.Width - 2 * inset));
        int height = Math.Min((int)Math.Round(780 * scale), Math.Max(1, workArea.Height - 2 * inset));

        AppWindow.MoveAndResize(new RectInt32(
            workArea.X + (workArea.Width - width) / 2,
            workArea.Y + (workArea.Height - height) / 2,
            width,
            height));
    }
}
