using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace GroupChAIt.Core.Transport;

public static class PipeNameProvider
{
  private const int MaxUnixSocketFileNameLength = 56;

  public static string GetCurrentUserName()
  {
    if (OperatingSystem.IsWindows())
    {
      var sid = WindowsIdentity.GetCurrent().User?.Value
        ?? throw new InvalidOperationException("The current Windows user SID is unavailable.");

      return CreateForUserSid(sid);
    }

    return CreateForUserSid($"unix-uid:{GetEffectiveUserId()}");
  }

  public static string CreateForUserSid(string userSid)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(userSid);

    var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userSid));
    var suffix = Convert.ToHexString(bytes.AsSpan(0, 8));
    return $"groupchait-v1-{suffix}".ToLowerInvariant();
  }

  /// <summary>
  /// Resolves a pipe name to a platform endpoint. On Unix, relative pipe names are placed inside
  /// a short user-private directory under /tmp so macOS's long TMPDIR never exceeds sun_path limits.
  /// </summary>
  public static string ResolveEndpoint(string pipeName)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

    if (OperatingSystem.IsWindows() || Path.IsPathRooted(pipeName))
    {
      return pipeName;
    }

    var runtimeDir = EnsurePrivateUnixRuntimeDirectory();
    var fileName = IsSafeShortSocketName(pipeName)
      ? pipeName
      : "p-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pipeName)).AsSpan(0, 12))
          .ToLowerInvariant();
    return Path.Combine(runtimeDir, fileName);
  }

  private static bool IsSafeShortSocketName(string name)
  {
    if (name.Length > MaxUnixSocketFileNameLength)
    {
      return false;
    }

    foreach (var ch in name)
    {
      if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_' and not '.')
      {
        return false;
      }
    }

    return name is not "." and not "..";
  }

  [UnsupportedOSPlatform("windows")]
  private static string EnsurePrivateUnixRuntimeDirectory()
  {
    var uid = GetEffectiveUserId();
    var dir = Path.Combine("/tmp", $"gc-{uid}");
    var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    if (File.Exists(dir))
    {
      throw new UnauthorizedAccessException($"Pipe runtime path '{dir}' is not a directory.");
    }

    if (!Directory.Exists(dir))
    {
      Directory.CreateDirectory(dir, privateMode);
    }

    var info = new DirectoryInfo(dir);
    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
    {
      throw new UnauthorizedAccessException($"Pipe runtime directory '{dir}' must not be a symbolic link.");
    }

    // chmod enforces that the current effective UID owns the directory and keeps mode 0700.
    File.SetUnixFileMode(dir, privateMode);
    if (File.GetUnixFileMode(dir) != privateMode)
    {
      throw new UnauthorizedAccessException($"Pipe runtime directory '{dir}' does not have private permissions.");
    }

    return dir;
  }

  [DllImport("libc", EntryPoint = "geteuid")]
  private static extern uint GetEffectiveUserId();
}
