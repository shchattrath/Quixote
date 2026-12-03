using Microsoft.UI.Xaml;

namespace Quixote.App;

public sealed partial class MainWindow : Window
{
  public MainWindow()
  {
    InitializeComponent();
    ExtendsContentIntoTitleBar = true;
    SetTitleBar(AppTitleBar);
    RootFrame.Navigate(typeof(MainPage));
  }
}
