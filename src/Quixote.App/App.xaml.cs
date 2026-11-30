using Microsoft.UI.Xaml;

namespace Quixote.App;

public partial class App : Application
{
  private Window? _window;

  public App()
  {
    InitializeComponent();
  }

  internal LocalAppHost? LocalHost { get; private set; }
  internal string? HostStartupError { get; private set; }

  protected override async void OnLaunched(LaunchActivatedEventArgs args)
  {
    try
    {
      LocalHost = new LocalAppHost();
      await LocalHost.StartAsync();
    }
    catch (Exception error)
    {
      HostStartupError = error.Message;
      Console.Error.WriteLine(error);
    }

    _window = new MainWindow();
    _window.Closed += OnWindowClosed;
    _window.Activate();
  }

  private void OnWindowClosed(object sender, WindowEventArgs args)
  {
    if (LocalHost is null)
    {
      return;
    }

    try
    {
      Task.Run(() => LocalHost.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
    }
  }
}
