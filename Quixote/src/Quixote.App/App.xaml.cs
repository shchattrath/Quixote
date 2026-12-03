using Microsoft.UI.Xaml;

namespace Quixote.App;

public partial class App : Application
{
  private Window? _window;
  private EmbeddedAgentEngineHost? _agentEngineHost;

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
      _agentEngineHost = new EmbeddedAgentEngineHost();
      await _agentEngineHost.StartAsync();
      LocalHost = new LocalAppHost(
        _agentEngineHost.BaseUrl
          ?? throw new InvalidOperationException(
            "The embedded AgentEngine is unavailable."));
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
    if (LocalHost is null && _agentEngineHost is null)
    {
      return;
    }

    try
    {
      Task.Run(async () =>
      {
        if (LocalHost is not null)
        {
          await LocalHost.DisposeAsync();
        }
        if (_agentEngineHost is not null)
        {
          await _agentEngineHost.DisposeAsync();
        }
      }).Wait(TimeSpan.FromSeconds(5));
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
    }
  }
}
