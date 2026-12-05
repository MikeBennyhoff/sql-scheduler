using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// A Windows job object around a job's process. WHY: the service may not open another user's processes, so "kill the process
/// tree" cannot stop what a run-as job started. Ending the job object ends all of them. A child started in the instant before
/// the process is added escapes this.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ProcessGroup : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    private readonly SafeFileHandle _job = CreateJobObject(IntPtr.Zero, null);
    private bool _holds;

    /// <summary>False when Windows would not put the process in the group: its children would then outlive a timeout.</summary>
    public bool Add(Process process) => _holds = !_job.IsInvalid && AssignProcessToJobObject(_job, process.SafeHandle);

    public void Kill()
    {
        if (_holds) TerminateJobObject(_job, 1);
    }

    public void Dispose() => _job.Dispose();
}
