using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

Win32Platform.Register();
MewVGWin32Backend.Register();

var window = new Window
{
    Title = "Layeron",
    WindowSize = WindowSize.Resizable(1000, 700),
    Content = new TextBlock { Text = "Layeron v2 skeleton", FontSize = 16 },
};

Application.Run(window);
