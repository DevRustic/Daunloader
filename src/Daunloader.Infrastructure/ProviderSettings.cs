// Saves plugin settings and keeps credentials separate from the JSON file.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Daunloader.PluginContracts;

namespace Daunloader.Infrastructure;

public sealed class ProviderSettings(UserPaths paths)
{
    private readonly Dictionary<string, string> session = [];
    private readonly HashSet<string> sessionOnly = [];
    internal string SecretTool { get; init; } = "/usr/bin/secret-tool";
    // Underscores cannot occur in a catalog ID. Keep unsigned settings and credentials disjoint.
    internal bool Local { get; init; }
    private string StorageId(string id) => Local ? "_local." + id : id;
    private string Target(IProviderPlugin provider, PluginSetting field) => $"{paths.CredentialScope}/{StorageId(provider.Id)}/{field.Key}";
    private string FileName(IProviderPlugin provider) => Path.Combine(paths.Plugins, StorageId(provider.Id) + ".settings.json");
    private string FieldsFile(string id) => Path.Combine(paths.Plugins, StorageId(id) + ".fields.json");
    public bool CanPersist(string id) => OperatingSystem.IsWindows() ||
        OperatingSystem.IsLinux() && !sessionOnly.Contains(id) && File.Exists(SecretTool);

    public Dictionary<string, string> Load(IProviderPlugin provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var file = FileName(provider);
        var plain = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(file)) : null;
        Dictionary<string, string> ReadValues() => provider.Settings.ToDictionary(field => field.Key,
            field => field.Kind == SettingKind.Secret ? Secret(provider.Id, Target(provider, field))
                : plain?.GetValueOrDefault(field.Key) ?? field.Default);
        try { return ReadValues(); }
        catch (Exception ex) when (OperatingSystem.IsLinux() && ex is IOException or System.ComponentModel.Win32Exception)
        {
            // Discard partial lookups. Never mix saved and temporary credentials for one provider.
            sessionOnly.Add(provider.Id);
            return ReadValues();
        }
    }

    public void Save(IProviderPlugin provider, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(values);
        foreach (var field in provider.Settings)
            if (!values.TryGetValue(field.Key, out var value) || !field.Accepts(value))
                throw new ArgumentException("Invalid plugin setting.", nameof(values));
        if (provider.Validate(values) != null) throw new ArgumentException("Invalid configuration.", nameof(values));
        Directory.CreateDirectory(paths.Plugins);
        var plain = provider.Settings.Where(f => f.Kind != SettingKind.Secret).ToDictionary(f => f.Key, f => values[f.Key]);
        foreach (var field in provider.Settings.Where(f => f.Kind == SettingKind.Secret))
            Secret(provider.Id, Target(provider, field), values[field.Key]);
        var fields = provider.Settings.Where(f => f.Kind == SettingKind.Secret).Select(f => f.Key).ToArray();
        if (OperatingSystem.IsLinux() && CanPersist(provider.Id) && fields.Length != 0)
            File.WriteAllBytes(FieldsFile(provider.Id), JsonSerializer.SerializeToUtf8Bytes(fields));
        File.WriteAllBytes(FileName(provider), JsonSerializer.SerializeToUtf8Bytes(plain));
    }

    public void Forget(IProviderPlugin provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        EnsureCanForget(provider.Id);
        foreach (var field in provider.Settings.Where(f => f.Kind == SettingKind.Secret))
            Secret(provider.Id, Target(provider, field), "");
        File.Delete(FileName(provider));
        File.Delete(FieldsFile(provider.Id));
    }

    private void EnsureCanForget(string id)
    {
        if (OperatingSystem.IsLinux() && !CanPersist(id) && File.Exists(FieldsFile(id)))
            throw new IOException("Unlock the keyring and restart Daunloader to remove saved credentials.");
    }

    internal void Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            throw new InvalidDataException();
        EnsureCanForget(id);
        string prefix = $"{paths.CredentialScope}/{StorageId(id)}/";
        var path = FieldsFile(id);
        if (OperatingSystem.IsWindows()) ClearCredentials(prefix);
        else
        {
            var fields = File.Exists(path) ? JsonSerializer.Deserialize<string[]>(SignedChannel.ReadLimited(path, 65536)) : null;
            foreach (var key in fields ?? ["key", "clientId", "secret"])
                if (!string.IsNullOrEmpty(key) && !key.Contains('/')) Secret(id, prefix + key, "");
        }
        foreach (var target in session.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            session.Remove(target);
        File.Delete(path);
        File.Delete(Path.Combine(paths.Plugins, StorageId(id) + ".settings.json"));
    }

    private static void ClearCredentials(string prefix)
    {
        if (!CredEnumerateW(prefix + "*", 0, out var count, out var entries))
        {
            if (Marshal.GetLastWin32Error() == 1168) return;
            throw new IOException("Cannot list plugin credentials.");
        }
        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<NativeCredential>(Marshal.ReadIntPtr(entries, i * IntPtr.Size));
                if (item.Type == 1 && item.Target.StartsWith(prefix, StringComparison.Ordinal))
                    Credential(item.Target, "");
            }
        }
        finally { CredFree(entries); }
    }

    private string Secret(string id, string target, string? value = null)
    {
        if (!CanPersist(id))
        {
            sessionOnly.Add(id);
            if (value != null) session[target] = value;
            return session.GetValueOrDefault(target, "");
        }
        if (OperatingSystem.IsWindows()) return Credential(target, value);
        var operation = value switch { null => "lookup", "" => "clear", _ => "store" };
        var info = new ProcessStartInfo(SecretTool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(operation);
        if (operation == "store") info.ArgumentList.Add("--label=Daunloader");
        info.ArgumentList.Add("daunloader");
        info.ArgumentList.Add(target);
        using var process = Process.Start(info) ?? throw new IOException("Secret Service unavailable.");
        if (operation == "store") process.StandardInput.Write(value);
        process.StandardInput.Close();
        if (!process.WaitForExit(5000))
        {
            process.Kill();
            throw new IOException("Credential store timeout.");
        }
        if (process.ExitCode != 0 && (process.ExitCode != 1 || operation == "store" || process.StandardError.ReadToEnd().Length != 0))
            throw new IOException("Unlock your credential store.");
        return process.StandardOutput.ReadToEnd().TrimEnd('\r', '\n');
    }

    private static string Credential(string name, string? value)
    {
        if (value == null)
        {
            if (!CredReadW(name, 1, 0, out var pointer))
            {
                if (Marshal.GetLastWin32Error() == 1168) return "";
                throw new IOException("Cannot read credential.");
            }
            try
            {
                var entry = Marshal.PtrToStructure<NativeCredential>(pointer);
                return Marshal.PtrToStringUni(entry.Data, entry.Length / 2) ?? "";
            }
            finally { CredFree(pointer); }
        }
        if (value.Length == 0)
        {
            if (!CredDeleteW(name, 1, 0) && Marshal.GetLastWin32Error() != 1168)
                throw new IOException("Cannot remove credential.");
            return "";
        }
        var blob = Marshal.StringToCoTaskMemUni(value);
        try
        {
            var entry = new NativeCredential { Type = 1, Target = name, User = "Daunloader", Length = Encoding.Unicode.GetByteCount(value), Data = blob, Persist = 2 };
            if (!CredWriteW(ref entry, 0)) throw new IOException("Cannot save credential.");
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
        return "";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags, Type;
        public string Target;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME Written;
        public int Length;
        public IntPtr Data;
        public int Persist, Count;
        public IntPtr Attributes, Alias;
        public string User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredEnumerateW(string filter, int flags, out int count, out IntPtr entries);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredWriteW(ref NativeCredential credential, int flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredDeleteW(string target, int type, int flags);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CredFree(IntPtr credential);
}
