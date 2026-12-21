// Starts each Windows plugin worker in an AppContainer with restricted access.
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Daunloader.Hosting;

[SupportedOSPlatform("windows")]
internal static class WindowsSandbox
{
    private static readonly string[] EnvironmentKeys = ["LOCALAPPDATA", "SystemDrive", "SystemRoot", "TEMP", "TMP", "USERPROFILE", "windir"];
    private static readonly Lock Launch = new();
    private static readonly Dictionary<string, int> Profiles = [];
    // Only the worker runtime is readable. Packages and their settings travel over inherited pipes.
    internal static WorkerProcess Start(string directory, string executable, string id)
    {
        lock (Launch) return LaunchWorker(directory, executable, id);
    }

    private static WorkerProcess LaunchWorker(string directory, string executable, string id)
    {
        var name = "Daunloader." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
        var result = CreateAppContainerProfile(name, "Daunloader PluginHost", "Daunloader plugin", 0, 0, out var sid);
        if (result == unchecked((int)0x800700B7))
            result = DeriveAppContainerSidFromAppContainerName(name, out sid);
        Marshal.ThrowExceptionForHR(result);
        var allocations = new List<nint>();
        nint attributes = 0;
        AnonymousPipeServerStream? input = null, output = null;
        try
        {
            var folder = new DirectoryInfo(directory);
            if (folder.LinkTarget != null) throw new IOException("Invalid worker directory.");
            var acl = folder.GetAccessControl();
            var identity = new SecurityIdentifier(sid);
            var rule = new FileSystemAccessRule(identity, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit |
                InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
            if (!acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Any(r => r.IdentityReference.Equals(identity) && r.AccessControlType == AccessControlType.Allow))
            {
                acl.AddAccessRule(rule);
                folder.SetAccessControl(acl);
            }

            input = new(PipeDirection.In, HandleInheritability.Inheritable);
            output = new(PipeDirection.Out, HandleInheritability.Inheritable);
            var read = output.ClientSafePipeHandle.DangerousGetHandle();
            var write = input.ClientSafePipeHandle.DangerousGetHandle();
            nuint size = 0;
            _ = InitializeProcThreadAttributeList(0, 3, 0, ref size);
            var list = Allocate((int)size);
            Check(InitializeProcThreadAttributeList(list, 3, 0, ref size));
            attributes = list;
            var capabilities = Allocate(Marshal.SizeOf<Capabilities>());
            Marshal.StructureToPtr(new Capabilities { Sid = sid }, capabilities, false);
            Set(0x20009, capabilities, Marshal.SizeOf<Capabilities>());
            var handles = Allocate(2 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, read);
            Marshal.WriteIntPtr(handles, IntPtr.Size, write);
            Set(0x20002, handles, 2 * IntPtr.Size);
            var children = Allocate(4);
            Marshal.WriteInt32(children, 1);
            Set(0x2000e, children, 4);
            var startup = new Startup
            {
                Size = Marshal.SizeOf<Startup>(),
                Flags = 0x100,
                Input = read,
                Output = write,
                Error = write,
                Attributes = list
            };
            var environment = Marshal.StringToHGlobalUni("DOTNET_EnableDiagnostics=0\0" + string.Join('\0',
                EnvironmentKeys
                    .Select(key => $"{key}={Environment.GetEnvironmentVariable(key)}")) + "\0\0");
            allocations.Add(environment);
            // DETACHED_PROCESS avoids a console initialization failure in AppContainer.
            Check(CreateProcessW(executable, null, 0, 0, true, 0x00080408, environment, Environment.SystemDirectory, ref startup, out var info));
            try
            {
                input.DisposeLocalCopyOfClientHandle();
                output.DisposeLocalCopyOfClientHandle();
                var worker = new WorkerProcess(Process.GetProcessById(info.ProcessId), input, output, () => Release(name));
                Profiles[name] = Profiles.GetValueOrDefault(name) + 1;
                input = output = null;
                return worker;
            }
            finally
            {
                _ = CloseHandle(info.Thread);
                _ = CloseHandle(info.Process);
            }
        }
        finally
        {
            if (attributes != 0) DeleteProcThreadAttributeList(attributes);
            foreach (var pointer in allocations) Marshal.FreeHGlobal(pointer);
            _ = FreeSid(sid);
            input?.Dispose();
            output?.Dispose();
        }

        nint Allocate(int count)
        {
            var pointer = Marshal.AllocHGlobal(count);
            allocations.Add(pointer);
            return pointer;
        }
        void Set(nuint key, nint value, int length) =>
            Check(UpdateProcThreadAttribute(attributes, 0, key, value, (nuint)length, 0, 0));
    }

    private static void Release(string name)
    {
        lock (Launch)
        {
            if (--Profiles[name] > 0) return;
            Profiles.Remove(name);
            _ = DeleteAppContainerProfile(name);
        }
    }

    private static void Check(bool result)
    {
        if (!result) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public nint Sid, List; public int Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, Bytes;
        public nint Reserved2, Input, Output, Error, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Info { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, nint capabilities, int count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint key, nint value, nuint size, nint previous, nint returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string app, string? command, nint processAttributes, nint threadAttributes,
        bool inherit, int flags, nint environment, string directory, ref Startup startup, out Info process);
}
