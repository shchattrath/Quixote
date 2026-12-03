namespace GroupChAIt.Core.Connections;

public sealed class ExternalIntegrationBootstrapper
{
  private readonly bool _enabled;
  private readonly Action _installCopilotDoorbell;

  public ExternalIntegrationBootstrapper(
    bool enabled,
    Action? installCopilotDoorbell = null)
  {
    _enabled = enabled;
    _installCopilotDoorbell =
      installCopilotDoorbell ??
      (() => CopilotDoorbellExtensionInstaller.Install());
  }

  public void Install()
  {
    if (_enabled)
    {
      _installCopilotDoorbell();
    }
  }
}
