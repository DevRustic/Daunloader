// Loads runtime dependencies before restricting the Linux worker’s system calls with seccomp.
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Daunloader.PluginContracts;

namespace Daunloader.Hosting;

[SupportedOSPlatform("linux")]
internal static class LinuxSandbox
{
    // Load trusted framework assemblies before removing access to files and sockets.
    internal static void Enter()
    {
        // Load the runtime's native libraries before file access is restricted.
        _ = SHA256.HashData([]);
        using var decoder = new DeflateStream(Stream.Null, CompressionMode.Decompress);
        _ = System.Globalization.CultureInfo.GetCultureInfo("en-US").TextInfo.ToLower("A");
        _ = typeof(IGameProvider).Assembly;
        _ = typeof(Core.Game).Assembly;
        foreach (var file in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(':'))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name != "System.Private.CoreLib")
                Assembly.Load(new AssemblyName(name));
        }
        const uint allow = 0x7fff0000, deny = 0x00050001;
        var filter = seccomp_init(deny);
        if (filter == 0) throw new InvalidOperationException();
        try
        {
            // TSYNC applies the restrictions to the runtime threads already running.
            Check(seccomp_attr_set(filter, 4, 1));
            foreach (var syscall in Allowed)
            {
                var number = seccomp_syscall_resolve_name(syscall);
                if (number >= 0) Check(seccomp_rule_add(filter, allow, number, 0));
            }
            // Keep runtime threads working while refusing new processes.
            var threads = new Comparison { Argument = 0, Operation = 7, Mask = 0x10000, Value = 0x10000 };
            Check(seccomp_rule_add_array(filter, allow, seccomp_syscall_resolve_name("clone"), 1, ref threads));
            // The runtime resets the current thread's CPU affinity when creating timers.
            var self = new Comparison { Argument = 0, Operation = 4, Mask = 0 };
            Check(seccomp_rule_add_array(filter, allow, seccomp_syscall_resolve_name("sched_setaffinity"), 1, ref self));
            self.Mask = (ulong)Environment.ProcessId;
            Check(seccomp_rule_add_array(filter, allow, seccomp_syscall_resolve_name("tgkill"), 1, ref self));
            var clone3 = seccomp_syscall_resolve_name("clone3");
            if (clone3 >= 0) Check(seccomp_rule_add(filter, 0x00050026, clone3, 0)); // ENOSYS, use clone instead
            Check(seccomp_load(filter));
        }
        finally { seccomp_release(filter); }
    }

    // Runtime memory, timers, threads and inherited pipes only. Unknown calls fail closed.
    private static readonly string[] Allowed = ("""
        read readv write writev close fstat lseek fcntl dup dup2 dup3 ioctl pipe pipe2
        brk mmap mmap2 mprotect munmap mremap madvise mincore membarrier memfd_create ftruncate
        futex futex_time64 futex_waitv set_robust_list get_robust_list set_tid_address rseq
        getpid getppid gettid getuid geteuid getgid getegid getcpu getrandom
        sched_yield sched_getaffinity sched_getparam sched_getscheduler
        rt_sigaction rt_sigprocmask rt_sigreturn sigaltstack rt_sigtimedwait
        clock_gettime clock_gettime64 clock_getres clock_nanosleep gettimeofday nanosleep times
        restart_syscall arch_prctl prctl getrlimit getrusage uname
        poll ppoll select pselect6 epoll_create epoll_create1 epoll_ctl epoll_wait epoll_pwait
        eventfd eventfd2 timerfd_create timerfd_settime timerfd_gettime exit exit_group
        """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static void Check(int result)
    {
        if (result != 0) throw new InvalidOperationException("Cannot restrict plugin worker.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Comparison { public uint Argument, Operation; public ulong Mask, Value; }

    [DllImport(Library)] private static extern int seccomp_rule_add_array(nint filter, uint action, int syscall, uint count, ref Comparison comparison);
    private const string Library = "libseccomp.so.2";
    [DllImport(Library)] private static extern nint seccomp_init(uint action);
    [DllImport(Library)] private static extern int seccomp_attr_set(nint filter, int key, uint value);
    [DllImport(Library, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int seccomp_syscall_resolve_name([MarshalAs(UnmanagedType.LPStr)] string name);
    [DllImport(Library)] private static extern int seccomp_rule_add(nint filter, uint action, int syscall, uint count);
    [DllImport(Library)] private static extern int seccomp_load(nint filter);
    [DllImport(Library)] private static extern void seccomp_release(nint filter);
}
