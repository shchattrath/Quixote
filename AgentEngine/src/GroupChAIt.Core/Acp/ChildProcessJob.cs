using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GroupChAIt.Core.Acp;

// Windows Job Object with KILL_ON_JOB_CLOSE: children assigned to it die when this process exits or crashes.
// Every member is a no-op off Windows or when the job could not be created.
public sealed class ChildProcessJob : IDisposable
{
  private const int ExtendedLimitInformationClass = 9;
  private const uint KillOnJobClose = 0x2000;

  private readonly SafeFileHandle? _job;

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

  public bool IsActive => _job is { IsClosed: false };

  public bool TryAssign(Process process)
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

  public void Dispose()
  {
    _job?.Dispose();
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
