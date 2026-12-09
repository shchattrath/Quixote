using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GroupChAIt.Core.Acp;

// Windows Job Object with KILL_ON_JOB_CLOSE on Windows; stdin-EOF parent-death guardian on Unix.
// Assigned children and their descendants die when this job is disposed or the host process crashes/SIGKILLs.
public sealed class ChildProcessJob : IDisposable
{
  private const int ExtendedLimitInformationClass = 9;
  private const uint KillOnJobClose = 0x2000;

  // Reads "<pid>|<lstart>" lines until stdin EOF (dispose or parent death), then kills verified trees.
  private const string UnixGuardianScript = """
    entries=""
    while IFS= read -r line; do
      if [ -n "$line" ]; then
        entries="${entries}${line}
    "
      fi
    done
    [ -z "$entries" ] && exit 0
    targets=""
    old_ifs="$IFS"
    IFS='
    '
    for line in $entries; do
      pid="${line%%|*}"
      expected="${line#*|}"
      [ -n "$pid" ] && [ -n "$expected" ] || continue
      current=$(/bin/ps -o lstart= -p "$pid" 2>/dev/null | /usr/bin/sed 's/^[[:space:]]*//;s/[[:space:]]*$//')
      [ -n "$current" ] && [ "$current" = "$expected" ] || continue
      tree=$(/bin/ps -eo pid=,ppid= 2>/dev/null | /usr/bin/awk -v root="$pid" '
        { kids[$2] = kids[$2] " " $1 }
        function walk(p,   n, a, i) {
          print p
          n = split(kids[p], a, " ")
          for (i = 1; i <= n; i++) if (a[i] != "") walk(a[i])
        }
        END { walk(root) }
      ')
      targets="${targets} ${tree}"
    done
    IFS="$old_ifs"
    [ -z "$targets" ] && exit 0
    /bin/kill -TERM $targets 2>/dev/null || true
    alive=""
    for p in $targets; do
      if /bin/kill -0 "$p" 2>/dev/null; then
        alive=1
        break
      fi
    done
    if [ -n "$alive" ]; then
      /bin/sleep 0.2 2>/dev/null || true
      /bin/kill -KILL $targets 2>/dev/null || true
    fi
    """;

  private readonly SafeFileHandle? _job;
  private readonly object _unixGate = new();
  private Process? _unixGuardian;
  private bool _disposed;

  public ChildProcessJob()
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    try
    {
      var job = CreateJobObject(IntPtr.Zero, null);
      if (job.IsInvalid)
      {
        job.Dispose();
        return;
      }

      var info = new ExtendedLimitInformation
      {
        BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose }
      };
      var length = Marshal.SizeOf<ExtendedLimitInformation>();
      var buffer = Marshal.AllocHGlobal(length);
      try
      {
        Marshal.StructureToPtr(info, buffer, false);
        if (!SetInformationJobObject(job, ExtendedLimitInformationClass, buffer, (uint)length))
        {
          job.Dispose();
          return;
        }
      }
      finally
      {
        Marshal.FreeHGlobal(buffer);
      }

      _job = job;
    }
    catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
    {
    }
  }

  public bool IsActive => OperatingSystem.IsWindows()
    ? _job is { IsClosed: false }
    : !_disposed && File.Exists("/bin/sh");

  public bool TryAssign(Process process)
  {
    if (OperatingSystem.IsWindows())
    {
      if (_job is not { IsClosed: false })
      {
        return false;
      }

      try
      {
        return AssignProcessToJobObject(_job, process.SafeHandle);
      }
      catch (Exception error) when (
        error is InvalidOperationException or System.ComponentModel.Win32Exception)
      {
        return false;
      }
    }

    return TryAssignUnix(process);
  }

  public void Dispose()
  {
    if (OperatingSystem.IsWindows())
    {
      _job?.Dispose();
      return;
    }

    Process? guardian;
    lock (_unixGate)
    {
      if (_disposed)
      {
        return;
      }

      _disposed = true;
      guardian = _unixGuardian;
      _unixGuardian = null;
    }

    if (guardian is null)
    {
      return;
    }

    try
    {
      guardian.StandardInput.Close();
      if (!guardian.WaitForExit(2000))
      {
        guardian.Kill(entireProcessTree: true);
        guardian.WaitForExit(1000);
      }
    }
    catch (Exception error) when (
      error is InvalidOperationException or IOException or ObjectDisposedException or System.ComponentModel.Win32Exception)
    {
    }
    finally
    {
      guardian.Dispose();
    }
  }

  private bool TryAssignUnix(Process process)
  {
    int pid;
    try
    {
      if (process.HasExited)
      {
        return false;
      }

      pid = process.Id;
    }
    catch (InvalidOperationException)
    {
      return false;
    }

    var startToken = ReadUnixProcessStartToken(pid);
    if (string.IsNullOrWhiteSpace(startToken))
    {
      return false;
    }

    lock (_unixGate)
    {
      if (_disposed)
      {
        return false;
      }

      var guardian = EnsureUnixGuardianLocked();
      if (guardian is null)
      {
        return false;
      }

      try
      {
        guardian.StandardInput.WriteLine($"{pid}|{startToken}");
        guardian.StandardInput.Flush();
        return true;
      }
      catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
      {
        return false;
      }
    }
  }

  private Process? EnsureUnixGuardianLocked()
  {
    if (_unixGuardian is { HasExited: false })
    {
      return _unixGuardian;
    }

    _unixGuardian?.Dispose();
    _unixGuardian = null;

    try
    {
      var psi = new ProcessStartInfo("/bin/sh")
      {
        RedirectStandardInput = true,
        RedirectStandardOutput = false,
        RedirectStandardError = false,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardInputEncoding = new UTF8Encoding(false)
      };
      psi.ArgumentList.Add("-c");
      psi.ArgumentList.Add(UnixGuardianScript);
      _unixGuardian = Process.Start(psi);
      return _unixGuardian;
    }
    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
    {
      return null;
    }
  }

  private static string? ReadUnixProcessStartToken(int pid)
  {
    try
    {
      var psi = new ProcessStartInfo("/bin/ps")
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
      };
      psi.ArgumentList.Add("-o");
      psi.ArgumentList.Add("lstart=");
      psi.ArgumentList.Add("-p");
      psi.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
      using var ps = Process.Start(psi);
      if (ps is null)
      {
        return null;
      }

      var output = ps.StandardOutput.ReadToEnd().Trim();
      ps.WaitForExit(1000);
      return ps.ExitCode == 0 && output.Length > 0 ? output : null;
    }
    catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
    {
      return null;
    }
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetInformationJobObject(
    SafeFileHandle job,
    int informationClass,
    IntPtr information,
    uint length);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

  [StructLayout(LayoutKind.Sequential)]
  private struct BasicLimitInformation
  {
    public long PerProcessUserTimeLimit;
    public long PerJobUserTimeLimit;
    public uint LimitFlags;
    public UIntPtr MinimumWorkingSetSize;
    public UIntPtr MaximumWorkingSetSize;
    public uint ActiveProcessLimit;
    public UIntPtr Affinity;
    public uint PriorityClass;
    public uint SchedulingClass;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct IoCounters
  {
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ExtendedLimitInformation
  {
    public BasicLimitInformation BasicLimitInformation;
    public IoCounters IoInfo;
    public UIntPtr ProcessMemoryLimit;
    public UIntPtr JobMemoryLimit;
    public UIntPtr PeakProcessMemoryUsed;
    public UIntPtr PeakJobMemoryUsed;
  }
}
