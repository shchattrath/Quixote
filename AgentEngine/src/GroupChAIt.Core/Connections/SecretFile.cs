using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

namespace GroupChAIt.Core.Connections;

internal static class SecretFile
{
  public static async Task WriteAllTextAsync(
    string path,
    string contents,
    CancellationToken cancellationToken)
  {
    var directory = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(directory))
    {
      Directory.CreateDirectory(directory);
      RestrictDirectory(directory);
    }

    var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      await File.WriteAllTextAsync(temporaryPath, contents, cancellationToken);
      RestrictFile(temporaryPath);
      File.Move(temporaryPath, path, true);
      RestrictFile(path);
    }
    finally
    {
      File.Delete(temporaryPath);
    }
  }

  public static void RestrictExisting(string path)
  {
    var directory = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
    {
      RestrictDirectory(directory);
    }
    if (File.Exists(path))
    {
      RestrictFile(path);
    }
  }

  private static void RestrictDirectory(string path)
  {
    if (OperatingSystem.IsWindows())
    {
      var security = new DirectorySecurity();
      security.SetAccessRuleProtection(true, false);
      security.SetOwner(CurrentUserSid());
      security.AddAccessRule(new FileSystemAccessRule(
        CurrentUserSid(),
        FileSystemRights.FullControl,
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
        PropagationFlags.None,
        AccessControlType.Allow));
      new DirectoryInfo(path).SetAccessControl(security);
    }
    else
    {
      File.SetUnixFileMode(
        path,
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
  }

  private static void RestrictFile(string path)
  {
    if (OperatingSystem.IsWindows())
    {
      var security = new FileSecurity();
      security.SetAccessRuleProtection(true, false);
      security.SetOwner(CurrentUserSid());
      security.AddAccessRule(new FileSystemAccessRule(
        CurrentUserSid(),
        FileSystemRights.FullControl,
        AccessControlType.Allow));
      new FileInfo(path).SetAccessControl(security);
    }
    else
    {
      File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
  }

  [SupportedOSPlatform("windows")]
  private static SecurityIdentifier CurrentUserSid() =>
    WindowsIdentity.GetCurrent().User
    ?? throw new InvalidOperationException("The current Windows identity has no security identifier.");
}
