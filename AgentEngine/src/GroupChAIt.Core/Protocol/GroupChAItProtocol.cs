namespace GroupChAIt.Core.Protocol;

public static class GroupChAItProtocol
{
  public const int Version = 1;
  public const string ClientKindEnvironmentVariable = "GROUPCHAIT_CLI_KIND";
  public const string ProfileTokenEnvironmentVariable = "GROUPCHAIT_PROFILE_TOKEN";
  public const string PipeNameEnvironmentVariable = "GROUPCHAIT_PIPE_NAME";
  public const string SignalPathEnvironmentVariable = "GROUPCHAIT_SIGNAL_PATH";
  public const int MaximumFrameBytes = 1024 * 1024;
}
