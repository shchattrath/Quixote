namespace GroupChAIt.Core.Profiles;

public sealed class ProfileConflictException(string displayName)
  : Exception($"An active profile named '{displayName}' already exists.")
{
  public string DisplayName { get; } = displayName;
}
